using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BulbsChat.Web.Services;

// Endless model-to-model conversation. Runs while the RUN flag file exists in the talk folder
// (`sudo bulbschat llm -s` creates it, `-e` removes it). Each start opens a new talk file.
public sealed partial class LlmTalkService(IConfiguration cfg, IHttpClientFactory clients, ILogger<LlmTalkService> log)
    : BackgroundService
{
    public sealed record TalkLine(string Speaker, string Content, DateTimeOffset At);

    private const int HistoryTurns = 24;    // context each model sees; older turns drop off so it can run forever
    private const int MemoryLines = 2000;   // lines kept in memory for live polling of the active talk

    private readonly object _gate = new();
    private readonly List<TalkLine> _lines = [];
    private int _dropped;                   // lines trimmed from _lines; keeps polling indexes stable

    public string Dir { get; } = cfg["Storage:LlmTalkDir"] ?? Path.Combine(AppContext.BaseDirectory, "App_Data", "llm-talks");
    public string? ActiveId { get; private set; }

    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    public static partial Regex IdPattern();

    public (IReadOnlyList<TalkLine> Lines, int Next)? ReadActive(string id, int after)
    {
        lock (_gate)
        {
            if (id != ActiveId) return null;
            var skip = Math.Max(0, after - _dropped);
            return (_lines.Skip(skip).ToList(), _dropped + _lines.Count);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        Directory.CreateDirectory(Dir);
        var runFlag = Path.Combine(Dir, "RUN");
        var nextSpeaker = ResumeUnfinished(File.Exists(runFlag)) ?? "B";

        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (!File.Exists(runFlag))
                {
                    if (ActiveId is not null) EndTalk();
                    await Task.Delay(TimeSpan.FromSeconds(2), stop);
                    continue;
                }

                if (ActiveId is null)
                {
                    StartTalk();
                    nextSpeaker = "B";
                }

                var reply = await AskAsync(nextSpeaker, stop);
                if (reply is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), stop); // LLM host offline: keep the talk, retry
                    continue;
                }
                Append(nextSpeaker, reply);
                nextSpeaker = nextSpeaker == "A" ? "B" : "A";
                await Task.Delay(cfg.GetValue("Llm:TalkDelayMs", 1500), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "LLM talk loop error");
                await Task.Delay(TimeSpan.FromSeconds(10), stop);
            }
        }
    }

    // After a restart (e.g. a deploy): continue the last talk if it is still meant to run, else close it.
    private string? ResumeUnfinished(bool shouldRun)
    {
        var last = Directory.GetFiles(Dir, "*.jsonl").Order().LastOrDefault();
        if (last is null) return null;
        var lines = File.ReadAllLines(last).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0 || lines[^1].Contains("\"end\"")) return null;

        ActiveId = Path.GetFileNameWithoutExtension(last);
        if (!shouldRun)
        {
            EndTalk();
            return null;
        }
        var parsed = lines.TakeLast(MemoryLines).Select(l => JsonSerializer.Deserialize<TalkLine>(l)!).ToList();
        lock (_gate)
        {
            _lines.AddRange(parsed);
            _dropped = lines.Count - parsed.Count;
        }
        log.LogInformation("LLM talk {Id} resumed", ActiveId);
        return parsed[^1].Speaker == "A" ? "B" : "A";
    }

    private void StartTalk()
    {
        var id = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        lock (_gate)
        {
            ActiveId = id;
            _lines.Clear();
            _dropped = 0;
        }
        Append("A", "Hi");
        log.LogInformation("LLM talk {Id} started", id);
    }

    private void EndTalk()
    {
        File.AppendAllText(Path.Combine(Dir, ActiveId + ".jsonl"),
            JsonSerializer.Serialize(new { end = DateTimeOffset.Now }) + "\n");
        log.LogInformation("LLM talk {Id} ended", ActiveId);
        lock (_gate) ActiveId = null;
    }

    private void Append(string speaker, string content)
    {
        var line = new TalkLine(speaker, content, DateTimeOffset.Now);
        File.AppendAllText(Path.Combine(Dir, ActiveId + ".jsonl"), JsonSerializer.Serialize(line) + "\n");
        lock (_gate)
        {
            _lines.Add(line);
            if (_lines.Count > MemoryLines)
            {
                var extra = _lines.Count - MemoryLines;
                _lines.RemoveRange(0, extra);
                _dropped += extra;
            }
        }
    }

    private async Task<string?> AskAsync(string speaker, CancellationToken ct)
    {
        List<TalkLine> recent;
        lock (_gate) recent = _lines.TakeLast(HistoryTurns).ToList();

        var model = cfg[$"Llm:Model{speaker}"] ?? cfg["Llm:Model"];
        var other = speaker == "A" ? "B" : "A";
        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = $"You are {speaker}, chatting casually with another AI called {other}. " +
                              "Talk about whatever you like. Keep each reply under 80 words, be curious, " +
                              "and change the topic when the conversation gets repetitive."
            }
        };
        foreach (var l in recent)
            messages.Add(new JsonObject { ["role"] = l.Speaker == speaker ? "assistant" : "user", ["content"] = l.Content });

        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = messages,
            ["stream"] = false,
            ["options"] = new JsonObject { ["temperature"] = 0.9, ["repeat_penalty"] = 1.15, ["num_predict"] = 200 }
        };

        var client = clients.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(3);
        try
        {
            using var res = await client.PostAsync($"{cfg["Llm:BaseUrl"]?.TrimEnd('/')}/api/chat",
                new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
            if (!res.IsSuccessStatusCode) return null;
            var text = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?["message"]?["content"]?.ToString()?.Trim();
            return string.IsNullOrEmpty(text) ? "…" : Regex.Replace(text, @"\n{3,}", "\n\n");
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // request timeout
        }
    }
}
