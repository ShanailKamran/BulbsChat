using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BulbsChat.Web.Services;

// OpenAI-style chat call to llama-server on aurora (Llm:AuroraUrl), used by LLM talks and /chat.
public static partial class AuroraLlm
{
    // Gemma's chat template has no system role and rejects anything but user/assistant/user/...
    // starting with user, so: merge same-role neighbours, then put the system text into the first user turn.
    public static List<(string Role, string Content)> Normalize(string? system, IEnumerable<(string Role, string Content)> messages)
    {
        var list = new List<(string Role, string Content)>();
        foreach (var m in messages)
        {
            if (list.Count > 0 && list[^1].Role == m.Role) list[^1] = (m.Role, list[^1].Content + "\n\n" + m.Content);
            else list.Add(m);
        }
        if (list.Count == 0 || list[0].Role != "user") list.Insert(0, ("user", system ?? "Hi"));
        else if (system is not null) list[0] = ("user", system + "\n\n" + list[0].Content);
        return list;
    }

    // Returns null when aurora's model is unreachable or errors, so callers can retry or report it.
    public static async Task<string?> CompleteAsync(IHttpClientFactory clients, IConfiguration cfg, string? system,
        IEnumerable<(string Role, string Content)> messages, int maxTokens, double temperature, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["messages"] = new JsonArray(Normalize(system, messages)
                .Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
            ["max_tokens"] = maxTokens,
            ["temperature"] = temperature,
            ["repeat_penalty"] = 1.15
        };
        var client = clients.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(5); // first call after idle loads the model (~15 s), queued calls wait their turn
        try
        {
            using var res = await client.PostAsync($"{cfg["Llm:AuroraUrl"]?.TrimEnd('/')}/v1/chat/completions",
                new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
            if (!res.IsSuccessStatusCode) return null;
            var text = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?["choices"]?[0]?["message"]?["content"]?.ToString()?.Trim();
            return string.IsNullOrEmpty(text) ? "…" : ExtraBlankLines().Replace(text, "\n\n");
        }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return null; } // request timeout
    }

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExtraBlankLines();
}
