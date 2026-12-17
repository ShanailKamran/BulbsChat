using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BulbsChat.Web.Services;
using Microsoft.AspNetCore.DataProtection;

namespace BulbsChat.Web.Endpoints;

// Private LLM pages at /llm (talks) and /llm/models (the PC's Ollama models), gated by Llm:Password.
// Everything is relayed server-side: Ollama (Llm:BaseUrl) and the PC's stats agent (Llm:AgentUrl) are only
// reachable on node2's loopback through the PC's reverse SSH tunnel (tools/pc-link).
public static class LlmEndpoints
{
    private const string CookieName = "llm_gate";
    private static readonly TimeSpan Session = TimeSpan.FromHours(12);

    public static IEndpointRouteBuilder MapLlm(this IEndpointRouteBuilder app)
    {
        var llm = app.MapGroup("/llm");

        llm.MapGet("/", (HttpContext http, IConfiguration cfg, IDataProtectionProvider dp) =>
            Html(IsUnlocked(http, dp) ? ChatPage(cfg["Llm:Model"] ?? "model") : LoginPage(null)));

        llm.MapPost("/", async (HttpContext http, IConfiguration cfg, IDataProtectionProvider dp) =>
        {
            var form = await http.Request.ReadFormAsync();
            var expected = cfg["Llm:Password"];
            var given = form["password"].ToString();
            if (string.IsNullOrEmpty(expected) || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected)))
                return Html(LoginPage("Wrong password."), StatusCodes.Status401Unauthorized);

            // "<expiry>.<id>": the id tells two people with the same password apart for the one-user lease
            var token = Protector(dp).Protect($"{DateTimeOffset.UtcNow.Add(Session).ToUnixTimeSeconds()}.{Guid.NewGuid():N}");
            http.Response.Cookies.Append(CookieName, token, new CookieOptions
            {
                HttpOnly = true,
                Secure = http.Request.IsHttps,
                SameSite = SameSiteMode.Strict,
                Path = "/llm",
                MaxAge = Session
            });
            return Results.Redirect("/llm/");
        }).RequireRateLimiting("llm-login").DisableAntiforgery();

        // Model-to-model talks: newest first. Started/ended with `sudo bulbschat llm -s` / `-e` on node1.
        llm.MapGet("/talks", (HttpContext http, IDataProtectionProvider dp, LlmTalkService talks) =>
        {
            if (!IsUnlocked(http, dp)) return Results.Unauthorized();
            var list = Directory.Exists(talks.Dir)
                ? Directory.GetFiles(talks.Dir, "*.jsonl").Select(Path.GetFileNameWithoutExtension).OfType<string>()
                    .Where(id => LlmTalkService.IdPattern().IsMatch(id)).OrderDescending()
                    .Select(id => new
                    {
                        id,
                        startedAt = DateTime.ParseExact(id, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture).ToString("dd MMM yyyy, HH:mm:ss"),
                        active = id == talks.ActiveId
                    }).ToList<object>()
                : [];
            return Results.Ok(list);
        });

        llm.MapGet("/talks/{id}", (string id, int? after, HttpContext http, IDataProtectionProvider dp, LlmTalkService talks) =>
        {
            if (!IsUnlocked(http, dp)) return Results.Unauthorized();
            if (!LlmTalkService.IdPattern().IsMatch(id)) return Results.NotFound();
            var from = Math.Max(0, after ?? 0);

            if (talks.ReadActive(id, from) is { } live)
                return Results.Ok(new { lines = live.Lines, next = live.Next, active = true });

            var path = Path.Combine(talks.Dir, id + ".jsonl");
            if (!File.Exists(path)) return Results.NotFound();
            // shortcut: finished talks are read whole and only the last 500 lines are sent; page further back if needed.
            var lines = File.ReadLines(path).Where(l => l.Length > 0 && !l.Contains("\"end\""))
                .Select(l => JsonSerializer.Deserialize<LlmTalkService.TalkLine>(l)!).ToList();
            var start = Math.Max(from, lines.Count - 500);
            return Results.Ok(new { lines = lines.Skip(start), next = lines.Count, active = false });
        });

        llm.MapPost("/chat", async (HttpContext http, LlmChatRequest req, IConfiguration cfg,
            IDataProtectionProvider dp, IHttpClientFactory clients, CancellationToken ct) =>
        {
            if (SessionId(http, dp) is not { } sid)
                return Results.Unauthorized();
            if (!TryClaim(sid, DateTime.UtcNow)) return Busy();
            if (req.Messages is not { Count: > 0 } || req.Messages.Count > 60)
                return Results.BadRequest(new { error = "Send 1 to 60 messages." });

            var body = new JsonObject { ["model"] = cfg["Llm:Model"], ["messages"] = ToOllama(req.Messages), ["stream"] = false };
            var client = clients.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(3);
            try
            {
                // shortcut: whole reply at once (no streaming); switch to stream=true + SSE if replies get long.
                using var res = await client.PostAsync($"{cfg["Llm:BaseUrl"]?.TrimEnd('/')}/api/chat",
                    new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
                var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
                if (!res.IsSuccessStatusCode)
                    return Results.Json(new { error = json?["error"]?.ToString() ?? $"LLM returned {(int)res.StatusCode}" }, statusCode: 502);
                return Results.Ok(new
                {
                    reply = json?["message"]?["content"]?.ToString() ?? "",
                    // Ollama's own timings (ns), so the page can show read/write tokens per second
                    prompt_eval_count = json?["prompt_eval_count"], prompt_eval_duration = json?["prompt_eval_duration"],
                    eval_count = json?["eval_count"], eval_duration = json?["eval_duration"]
                });
            }
            catch (HttpRequestException)
            {
                return Results.Json(new { error = "The LLM host is offline (is the PC on?)." }, statusCode: 503);
            }
        }).DisableAntiforgery();

        llm.MapGet("/models", (HttpContext http, IDataProtectionProvider dp) =>
            IsUnlocked(http, dp) ? Html(ModelsPage) : Results.Redirect("/llm/"));

        // PC on/off light, CPU/RAM/VRAM and the models Ollama has in memory; polled every 2 s by both pages.
        llm.MapGet("/api/status", async (bool? claim, HttpContext http, IDataProtectionProvider dp, IConfiguration cfg,
            IHttpClientFactory clients, CancellationToken ct) =>
        {
            if (SessionId(http, dp) is not { } sid) return Results.Unauthorized();
            var busy = claim == true ? !TryClaim(sid, DateTime.UtcNow) : HeldByOther(sid, DateTime.UtcNow);
            var client = clients.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(3);
            var stats = GetJson(client, $"{AgentUrl(cfg)}/stats", ct);
            var ps = GetJson(client, $"{OllamaUrl(cfg)}/api/ps", ct);
            await Task.WhenAll(stats, ps);
            return Results.Ok(new
            {
                busy,
                online = stats.Result is not null || ps.Result is not null,
                ollama = ps.Result is not null,
                stats = stats.Result,
                loaded = ps.Result?["models"]
            });
        });

        llm.MapGet("/api/models", async (HttpContext http, IDataProtectionProvider dp, IConfiguration cfg,
            IHttpClientFactory clients, CancellationToken ct) =>
        {
            if (!IsUnlocked(http, dp)) return Results.Unauthorized();
            var client = clients.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            var tags = await GetJson(client, $"{OllamaUrl(cfg)}/api/tags", ct);
            return tags is null
                ? Results.Json(new { error = "The PC is off or Ollama is not running." }, statusCode: 503)
                : Results.Ok(tags["models"]);
        });

        llm.MapPost("/api/release", (HttpContext http, IDataProtectionProvider dp) =>
        {
            if (SessionId(http, dp) is { } sid) Release(sid);
            return Results.NoContent();
        }).DisableAntiforgery();

        // Load = an empty generate with a keep-alive; unload = keep_alive 0 (Ollama's own API for both).
        llm.MapPost("/api/load", (HttpContext http, ModelRequest req, IDataProtectionProvider dp, IConfiguration cfg,
            IHttpClientFactory clients, CancellationToken ct) => SetLoaded(http, dp, cfg, clients, req.Model, "30m", ct)).DisableAntiforgery();
        llm.MapPost("/api/unload", (HttpContext http, ModelRequest req, IDataProtectionProvider dp, IConfiguration cfg,
            IHttpClientFactory clients, CancellationToken ct) => SetLoaded(http, dp, cfg, clients, req.Model, 0, ct)).DisableAntiforgery();

        // Streams Ollama's NDJSON reply straight to the browser. Nothing is stored: the page holds the conversation.
        llm.MapPost("/api/chat", async (HttpContext http, ModelChatRequest req, IDataProtectionProvider dp,
            IConfiguration cfg, IHttpClientFactory clients, CancellationToken ct) =>
        {
            if (SessionId(http, dp) is not { } sid) { await Results.Unauthorized().ExecuteAsync(http); return; }
            if (!TryClaim(sid, DateTime.UtcNow)) { await Busy().ExecuteAsync(http); return; }
            if (!ValidModel(req.Model) || req.Messages is not { Count: > 0 } || req.Messages.Count > 60)
            {
                await Results.BadRequest(new { error = "Pick a model and send 1 to 60 messages." }).ExecuteAsync(http);
                return;
            }

            var body = new JsonObject
            {
                ["model"] = req.Model, ["messages"] = ToOllama(req.Messages), ["stream"] = true, ["keep_alive"] = "30m"
            };
            var client = clients.CreateClient();
            client.Timeout = Timeout.InfiniteTimeSpan; // big models on CPU can take minutes; the browser can cancel
            using var msg = new HttpRequestMessage(HttpMethod.Post, $"{OllamaUrl(cfg)}/api/chat")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            HttpResponseMessage res;
            try { res = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (HttpRequestException)
            {
                await Results.Json(new { error = "The PC is off or Ollama is not running." }, statusCode: 503).ExecuteAsync(http);
                return;
            }
            using (res)
            {
                if (!res.IsSuccessStatusCode)
                {
                    var err = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?["error"]?.ToString();
                    await Results.Json(new { error = err ?? $"Ollama returned {(int)res.StatusCode}" }, statusCode: 502).ExecuteAsync(http);
                    return;
                }
                http.Response.ContentType = "application/x-ndjson";
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers["X-Accel-Buffering"] = "no";
                await using var stream = await res.Content.ReadAsStreamAsync(ct);
                var buf = new byte[4096];
                int n;
                while ((n = await stream.ReadAsync(buf, ct)) > 0)
                {
                    await http.Response.Body.WriteAsync(buf.AsMemory(0, n), ct);
                    await http.Response.Body.FlushAsync(ct);
                }
            }
        }).DisableAntiforgery();

        return app;
    }

    public sealed record ModelRequest(string? Model);
    public sealed record ModelChatRequest(string? Model, List<LlmMessage>? Messages);

    private static readonly Regex ModelName = new(@"^[A-Za-z0-9._:/-]{1,100}$", RegexOptions.CultureInvariant);
    private static bool ValidModel(string? m) => m is not null && ModelName.IsMatch(m);
    private static string OllamaUrl(IConfiguration cfg) => (cfg["Llm:BaseUrl"] ?? "http://127.0.0.1:11434").TrimEnd('/');
    private static string AgentUrl(IConfiguration cfg) => (cfg["Llm:AgentUrl"] ?? "http://127.0.0.1:11435").TrimEnd('/');

    private static JsonArray ToOllama(List<LlmMessage> msgs)
    {
        var messages = new JsonArray();
        foreach (var m in msgs)
        {
            var role = m.Role is "user" or "assistant" or "system" ? m.Role : "user";
            messages.Add(new JsonObject { ["role"] = role, ["content"] = (m.Content ?? "")[..Math.Min(m.Content?.Length ?? 0, 8000)] });
        }
        return messages;
    }

    private static async Task<JsonNode?> GetJson(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            using var res = await client.GetAsync(url, ct);
            return res.IsSuccessStatusCode ? JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    // A model needs its file size (+1 GB for context) in free RAM + VRAM; models Ollama already holds count as free,
    // since it unloads them to make room. Loading past that pages to disk and can freeze the PC (the 35 GB model).
    public static string? CheckMemory(long modelBytes, long freeRamMb, long freeVramMb, long loadedBytes)
    {
        var needGb = modelBytes / 1e9 + 1;
        var freeGb = (freeRamMb + freeVramMb) * 1048576 / 1e9 + loadedBytes / 1e9;
        return needGb <= freeGb ? null
            : $"Not enough free memory: this model needs about {needGb:0} GB of RAM + VRAM and {freeGb:0} GB is free. Close programs on the PC and try again.";
    }

    private static async Task<string?> MemoryShortfall(HttpClient client, IConfiguration cfg, string model, CancellationToken ct)
    {
        var tags = GetJson(client, $"{OllamaUrl(cfg)}/api/tags", ct);
        var ps = GetJson(client, $"{OllamaUrl(cfg)}/api/ps", ct);
        var stats = GetJson(client, $"{AgentUrl(cfg)}/stats", ct);
        await Task.WhenAll(tags, ps, stats);
        var loaded = ps.Result?["models"]?.AsArray() ?? [];
        if (loaded.Any(m => m?["name"]?.ToString() == model)) return null;
        var size = tags.Result?["models"]?.AsArray().FirstOrDefault(m => m?["name"]?.ToString() == model)?["size"]?.GetValue<long>();
        var st = stats.Result;
        if (size is null || st is null) return null; // can't measure (stats agent down): let Ollama decide
        var gpu = st["gpus"]?.AsArray().FirstOrDefault();
        return CheckMemory(size.Value,
            st["ramTotalMb"]!.GetValue<long>() - st["ramUsedMb"]!.GetValue<long>(),
            gpu is null ? 0 : gpu["vramTotalMb"]!.GetValue<long>() - gpu["vramUsedMb"]!.GetValue<long>(),
            loaded.Sum(m => m?["size"]?.GetValue<long>() ?? 0));
    }

    private static async Task<IResult> SetLoaded(HttpContext http, IDataProtectionProvider dp, IConfiguration cfg,
        IHttpClientFactory clients, string? model, JsonNode keepAlive, CancellationToken ct)
    {
        if (SessionId(http, dp) is not { } sid) return Results.Unauthorized();
        if (!TryClaim(sid, DateTime.UtcNow)) return Busy();
        if (!ValidModel(model)) return Results.BadRequest(new { error = "Unknown model." });
        var client = clients.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(10); // a 35 GB model spills into RAM and loads slowly
        try
        {
            if (keepAlive.GetValueKind() != JsonValueKind.Number && await MemoryShortfall(client, cfg, model!, ct) is { } why)
                return Results.Json(new { error = why }, statusCode: StatusCodes.Status409Conflict);
            var body = new JsonObject { ["model"] = model, ["keep_alive"] = keepAlive, ["stream"] = false };
            using var res = await client.PostAsync($"{OllamaUrl(cfg)}/api/generate",
                new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);
            if (res.IsSuccessStatusCode) return Results.Ok(new { ok = true });
            var err = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?["error"]?.ToString();
            return Results.Json(new { error = err ?? $"Ollama returned {(int)res.StatusCode}" }, statusCode: 502);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return Results.Json(new { error = "The PC is off, or loading took over 10 minutes." }, statusCode: 503);
        }
    }

    public sealed record LlmMessage(string Role, string? Content);
    public sealed record LlmChatRequest(List<LlmMessage>? Messages);

    private static IDataProtector Protector(IDataProtectionProvider dp) => dp.CreateProtector("BulbsChat.LlmGate");

    private static bool IsUnlocked(HttpContext http, IDataProtectionProvider dp) => SessionId(http, dp) is not null;

    private static string? SessionId(HttpContext http, IDataProtectionProvider dp)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName, out var token)) return null;
        try
        {
            var parts = Protector(dp).Unprotect(token).Split('.');
            return parts.Length == 2 && long.TryParse(parts[0], out var exp)
                && DateTimeOffset.FromUnixTimeSeconds(exp) > DateTimeOffset.UtcNow ? parts[1] : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    // One person uses the PC's LLM at a time, first come first served. The holder's open Models page renews the
    // lease every 2 s; it frees when they leave (beacon) or 20 s after their tab goes away.
    // shortcut: in-memory, so it assumes one app instance; move to the DB if the app is ever scaled out.
    private static readonly Lock LeaseGate = new();
    private static string? _leaseHolder;
    private static DateTime _leaseUntil;

    internal static bool TryClaim(string sid, DateTime now)
    {
        lock (LeaseGate)
        {
            if (_leaseHolder is not null && _leaseHolder != sid && _leaseUntil > now) return false;
            _leaseHolder = sid;
            _leaseUntil = now.AddSeconds(20);
            return true;
        }
    }

    internal static bool HeldByOther(string sid, DateTime now)
    {
        lock (LeaseGate) return _leaseHolder is not null && _leaseHolder != sid && _leaseUntil > now;
    }

    internal static void Release(string sid)
    {
        lock (LeaseGate) if (_leaseHolder == sid) _leaseHolder = null;
    }

    private static IResult Busy() =>
        Results.Json(new { error = "Someone else is using the LLM right now. Try again when they leave." }, statusCode: StatusCodes.Status423Locked);

    private static IResult Html(string html, int status = 200) =>
        Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);

    private const string Head = """
        <!DOCTYPE html><html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex, nofollow"><title>LLM</title>
        <link rel="stylesheet" href="/css/site.css">
        <style>
          body{height:100svh;display:flex;flex-direction:column;margin:0}
          .llm-top{display:flex;justify-content:space-between;align-items:center;padding:.75rem 1rem;background:var(--surface);border-bottom:1px solid var(--border)}
          .llm-log{flex:1;overflow-y:auto;padding:1rem;display:flex;flex-direction:column;gap:.6rem}
          .llm-msg{max-width:820px;padding:.65rem .85rem;border-radius:10px;border:1px solid var(--border);background:var(--surface);white-space:pre-wrap;word-break:break-word}
          .llm-msg.user{background:var(--surface-2);border-color:var(--border-hi);align-self:flex-end}
          .llm-msg .who{font-size:.78rem;font-weight:700;color:var(--cyan-hi);margin-bottom:.2rem}
          .llm-msg.user .who{color:var(--accent)}
          .llm-msg.err{border-color:var(--danger);color:var(--hot)}
          .composer textarea{flex:1;min-width:0;padding:.65rem .9rem;min-height:44px;max-height:30svh;border-radius:10px;border:1px solid var(--border);background:var(--surface-2);color:var(--text);font:inherit;resize:vertical}
          .llm-top nav{display:flex;align-items:center;gap:.75rem;flex-wrap:wrap}
          .llm-top a:not(.btn){color:var(--muted);text-decoration:none;font-size:.9rem}
          .llm-top a.btn{text-decoration:none;font-weight:700}
          .speed{color:var(--muted);font-size:.75rem;margin-top:.3rem;font-variant-numeric:tabular-nums}.llm-top a:hover,.llm-top a.here{color:var(--text)}
          .pc-bar{display:flex;align-items:center;gap:.75rem;flex-wrap:wrap;justify-content:flex-end;font-size:.8rem;color:var(--muted)}
          .pc-light{display:inline-block;width:10px;height:10px;border-radius:50%;background:var(--no-data);margin-right:.35rem;vertical-align:middle}
          .pc-light.on{background:var(--success);box-shadow:0 0 6px var(--success)}.pc-light.warn{background:var(--accent)}
          .pc-stats{font-variant-numeric:tabular-nums}
          .side-btn{background:none;border:1px solid var(--border);color:var(--text);border-radius:8px;min-width:36px;min-height:32px;cursor:pointer;font-size:1rem}
          body.side-off .llm-tabs,body.side-off .mdl-list{display:none}
          body.side-off .llm-shell,body.side-off .mdl-shell{grid-template-columns:1fr;grid-template-rows:1fr}
          .busy-note{margin:.75rem 1rem 0;padding:.6rem .8rem;border-radius:8px;border:1px solid var(--accent);background:rgba(228,184,27,.1)}
        </style></head><body>
        """;

    private static string LoginPage(string? error) => Head + $"""
        <main class="auth-card">
          <h1>Private LLM</h1>
          <form method="post" action="/llm/" class="auth-form">
            {(error is null ? "" : $"<div class=\"validation-error\" role=\"alert\">{WebUtility.HtmlEncode(error)}</div>")}
            <label class="field"><span>Password</span>
              <input type="password" name="password" required autofocus autocomplete="current-password" placeholder="Password"></label>
            <button type="submit" class="btn btn-primary">Unlock</button>
          </form>
        </main></body></html>
        """;

    private static string ChatPage(string model) => Head + $$"""
        <style>
          .llm-shell{flex:1;display:grid;grid-template-columns:260px 1fr;min-height:0}
          .llm-tabs{background:var(--surface);border-right:1px solid var(--border);overflow-y:auto;padding:.5rem;display:flex;flex-direction:column;gap:.3rem}
          .llm-tab{display:flex;justify-content:space-between;align-items:center;gap:.5rem;width:100%;padding:.55rem .65rem;border-radius:8px;border:none;background:transparent;color:var(--text);font:inherit;font-size:.88rem;text-align:left;cursor:pointer;min-height:40px}
          .llm-tab:hover{background:var(--surface-2)}
          .llm-tab.active{background:rgba(228,184,27,.14);font-weight:600}
          .llm-tab .when{color:var(--muted);font-size:.75rem;white-space:nowrap;margin-left:auto}
          .live-dot{width:8px;height:8px;border-radius:50%;background:var(--success);flex-shrink:0}
          .llm-pane{display:flex;flex-direction:column;min-height:0}
          .llm-msg.B .who{color:var(--accent)}
          @media (max-width:768px){
            .llm-shell{grid-template-columns:1fr;grid-template-rows:auto 1fr}
            .llm-tabs{flex-direction:row;overflow-x:auto;border-right:none;border-bottom:1px solid var(--border)}
            .llm-tab{width:auto;flex-shrink:0}
          }
        </style>
        <header class="llm-top"><nav>{{SideBtn}}<strong>{{WebUtility.HtmlEncode(model)}}</strong><a href="/llm/models" class="btn btn-sm btn-primary">Models →</a></nav>
          <div class="pc-bar">{{PcBar}}<button type="button" class="btn btn-sm btn-ghost" id="clearBtn">New chat</button></div></header>
        <div class="llm-shell">
          <nav class="llm-tabs" id="tabs" aria-label="Chats"></nav>
          <section class="llm-pane">
            <div class="llm-log" id="log" role="log" aria-live="polite"></div>
            <form class="composer" id="form">
              <textarea id="input" rows="1" placeholder="Message" aria-label="Message" required></textarea>
              <button type="submit" class="btn btn-primary" id="send">Send</button>
            </form>
          </section>
        </div>
        <script>
        (() => {
          const $ = id => document.getElementById(id);
          const log = $('log'), form = $('form'), input = $('input'), send = $('send'), tabsEl = $('tabs');
          let history = [], myLog = [], current = 'mine', talks = [], next = 0, pollTimer = null, knownIds = new Set();

          const add = (who, text, cls) => {
            const d = document.createElement('div');
            d.className = 'llm-msg ' + (cls || '');
            const w = document.createElement('div'); w.className = 'who'; w.textContent = who;
            const t = document.createElement('div'); t.textContent = text;
            d.append(w, t);
            const atBottom = log.scrollHeight - log.scrollTop - log.clientHeight < 80;
            log.append(d);
            if (atBottom) log.scrollTop = log.scrollHeight;
            return t;
          };

          function renderTabs() {
            tabsEl.innerHTML = '';
            const mk = (id, label, when, live) => {
              const b = document.createElement('button');
              b.type = 'button'; b.className = 'llm-tab' + (current === id ? ' active' : '');
              if (live) { const dot = document.createElement('span'); dot.className = 'live-dot'; dot.title = 'Running'; b.append(dot); }
              const l = document.createElement('span'); l.textContent = label; b.append(l);
              if (when) { const w = document.createElement('span'); w.className = 'when'; w.textContent = when; b.append(w); }
              b.onclick = () => select(id);
              tabsEl.append(b);
            };
            mk('mine', 'My chat', '', false);
            for (const t of talks) mk(t.id, 'LLM talk', t.startedAt, t.active);
          }

          async function refreshTalks() {
            const res = await fetch('/llm/talks');
            if (res.status === 401) { location.reload(); return; }
            talks = await res.json();
            const fresh = talks.find(t => t.active && !knownIds.has(t.id));
            const first = knownIds.size === 0;
            talks.forEach(t => knownIds.add(t.id));
            if (fresh && !first) { select(fresh.id); return; }  // a new talk just started: open its tab
            renderTabs();
          }

          async function pollTalk() {
            if (current === 'mine') return;
            const id = current;
            const res = await fetch(`/llm/talks/${id}?after=${next}`);
            if (!res.ok || id !== current) return;
            const body = await res.json();
            for (const l of body.lines) add(l.speaker === 'A' ? 'Model A' : 'Model B', l.content, l.speaker);
            next = body.next;
            clearTimeout(pollTimer);
            if (body.active) pollTimer = setTimeout(pollTalk, 2000);
          }

          function select(id) {
            current = id; next = 0; clearTimeout(pollTimer);
            log.innerHTML = '';
            form.hidden = id !== 'mine';
            $('clearBtn').hidden = id !== 'mine';
            if (id === 'mine') myLog.forEach(m => add(m.who, m.text, m.cls));
            else pollTalk().then(() => { log.scrollTop = log.scrollHeight; });
            renderTabs();
          }

          $('clearBtn').onclick = () => { history = []; myLog = []; log.innerHTML = ''; };
          input.addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); form.requestSubmit(); } });
          form.addEventListener('submit', async e => {
            e.preventDefault();
            const text = input.value.trim(); if (!text) return;
            input.value = ''; send.disabled = true;
            add('You', text, 'user'); myLog.push({ who: 'You', text, cls: 'user' });
            history.push({ role: 'user', content: text });
            const out = add('Model', '…');
            try {
              const res = await fetch('/llm/chat', { method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ messages: history.slice(-40) }) });
              if (res.status === 401) { location.reload(); return; }
              const body = await res.json().catch(() => ({}));
              if (!res.ok) throw new Error(body.error || ('Error ' + res.status));
              out.textContent = body.reply; history.push({ role: 'assistant', content: body.reply });
              window.showSpeed?.(body, out.parentElement);
              myLog.push({ who: 'Model', text: body.reply });
            } catch (err) { out.textContent = err.message; out.parentElement.classList.add('err'); history.pop(); myLog.pop(); }
            finally { send.disabled = false; input.focus(); }
          });

          renderTabs();
          refreshTalks();
          setInterval(() => refreshTalks().catch(() => {}), 5000);
        })();
        </script>{{PcBarScript}}</body></html>
        """;

    // Top-right light + usage, shared by both pages. window.onPcStatus lets a page react to each poll.
    private const string PcBar = """<span><span class="pc-light" id="pcLight"></span><span id="pcLabel">Checking…</span></span><span class="pc-stats" id="pcStats"></span><span class="pc-stats" id="pcSpeed" title="Last reply: read = prompt processing, write = generation"></span>""";

    private const string SideBtn = """<button type="button" class="side-btn" id="sideBtn" aria-label="Show or hide the side panel" aria-pressed="true">☰</button>""";

    private const string PcBarScript = """
        <script>
        (() => {
          const side = document.getElementById('sideBtn');
          const setSide = off => { document.body.classList.toggle('side-off', off); side.setAttribute('aria-pressed', String(!off)); localStorage.setItem('llmSideOff', off ? '1' : ''); };
          setSide(!!localStorage.getItem('llmSideOff'));
          side.onclick = () => setSide(!document.body.classList.contains('side-off'));
        })();
        (() => {
          const light = document.getElementById('pcLight'), label = document.getElementById('pcLabel'), out = document.getElementById('pcStats');
          const gb = mb => (mb / 1024).toFixed(1);
          // Ollama reports counts and nanoseconds; tokens/s = count / (ns / 1e9). Shown under the reply and in the bar.
          const tps = (n, ns) => n > 0 && ns > 0 ? n / (ns / 1e9) : null;
          window.showSpeed = (r, bubble) => {
            const read = tps(r.prompt_eval_count, r.prompt_eval_duration), write = tps(r.eval_count, r.eval_duration);
            if (write == null) return;
            const text = (read != null ? `Read ${Math.round(read)} tok/s  ·  ` : '') + `Write ${write.toFixed(1)} tok/s  ·  ${r.eval_count} tokens`;
            document.getElementById('pcSpeed').textContent = (read != null ? `Read ${Math.round(read)} · ` : '') + `Write ${write.toFixed(1)} tok/s`;
            if (bubble) { const d = document.createElement('div'); d.className = 'speed'; d.textContent = text; bubble.append(d); }
          };
          async function tick() {
            let s = null;
            try {
              const r = await fetch('/llm/api/status' + (window.claimLlm ? '?claim=true' : ''));
              if (r.status === 401) { location.href = '/llm/'; return; }
              if (r.ok) s = await r.json();
            } catch { }
            light.className = 'pc-light' + (s?.online ? (s.ollama ? ' on' : ' warn') : '');
            label.textContent = !s ? 'No connection' : !s.online ? 'PC off' : s.ollama ? 'PC on' : 'PC on, Ollama off';
            const st = s?.stats, g = st?.gpus?.[0];
            out.textContent = !st ? '' : `CPU ${Math.round(st.cpuPct)}%  ·  RAM ${gb(st.ramUsedMb)}/${gb(st.ramTotalMb)} GB`
              + (g ? `  ·  VRAM ${gb(g.vramUsedMb)}/${gb(g.vramTotalMb)} GB  ·  GPU ${g.utilPct}%` : '');
            window.onPcStatus?.(s);
            setTimeout(tick, 2000);
          }
          tick();
        })();
        </script>
        """;

    private static readonly string ModelsPage = (Head + """
        <style>
          .mdl-shell{flex:1;display:grid;grid-template-columns:340px 1fr;min-height:0}
          .mdl-list{background:var(--surface);border-right:1px solid var(--border);overflow-y:auto;padding:.75rem;display:flex;flex-direction:column;gap:.6rem}
          .model{border:1px solid var(--border);border-radius:10px;padding:.7rem .8rem;display:flex;flex-direction:column;gap:.35rem}
          .model.active{border-color:var(--accent);background:rgba(228,184,27,.08)}
          .model-top{display:flex;justify-content:space-between;align-items:center;gap:.5rem;word-break:break-all}
          .model .meta{color:var(--muted);font-size:.8rem}
          .model .bench{font-size:.8rem;font-variant-numeric:tabular-nums}
          .model .warn{font-size:.78rem;color:var(--accent);border-left:3px solid var(--accent);padding-left:.5rem}
          .badge{font-size:.72rem;white-space:nowrap;padding:.1rem .45rem;border-radius:999px;background:rgba(61,214,140,.15);color:var(--success)}
          .model-actions{display:flex;gap:.4rem;align-items:center}
          .llm-pane{display:flex;flex-direction:column;min-height:0}
          .chat-head{display:flex;justify-content:space-between;align-items:center;padding:.6rem 1rem;border-bottom:1px solid var(--border)}
          @media (max-width:768px){.mdl-shell{grid-template-columns:1fr;grid-template-rows:minmax(0,40svh) 1fr}.mdl-list{border-right:none;border-bottom:1px solid var(--border)}}
        </style>
        <header class="llm-top"><nav>__SIDEBTN__<strong>Models</strong><a href="/llm/" class="btn btn-sm btn-ghost">Talks</a></nav>
          <div class="pc-bar">__PCBAR__</div></header>
        <div class="mdl-shell">
          <section class="mdl-list" id="models" aria-label="Models on the PC"><p class="muted">Loading models…</p></section>
          <section class="llm-pane">
            <div class="chat-head"><strong id="chatTitle">Load a model, then chat with it</strong>
              <button type="button" class="btn btn-sm btn-ghost" id="newBtn" hidden>New chat</button></div>
            <div class="busy-note" id="busyNote" role="status" hidden>Someone else is using the LLM right now. It frees up when they leave this page; you'll get it automatically.</div>
            <div class="llm-log" id="log" role="log" aria-live="polite"></div>
            <form class="composer" id="form">
              <textarea id="input" rows="1" placeholder="Message" aria-label="Message" required disabled></textarea>
              <button type="submit" class="btn btn-primary" id="send" disabled>Send</button>
            </form>
          </section>
        </div>
        <script>
        (() => {
          const $ = id => document.getElementById(id);
          const list = $('models'), log = $('log'), form = $('form'), input = $('input'), send = $('send');
          // The conversation lives only in this tab: nothing is saved, a reload or "New chat" forgets it.
          let models = [], loaded = new Map(), loadedKey = '', current = null, history = [], wasOnline = false, busy = false;
          window.claimLlm = true; // this page asks for the one-user lease on every status poll
          addEventListener('pagehide', () => navigator.sendBeacon('/llm/api/release'));
          const pending = new Set();
          // Measured on the PC (RTX 4060 Ti 8 GB, 32 GB RAM): read = prompt tokens/s, write = generated tokens/s.
          const BENCH = {
            'deepseek-coder-v2-lite-8k:latest': ['1662', '24–30'],
            'deepseek-coder-v2:16b-lite-instruct-q4_0': ['853', '23–31'],
            'gemma2-2b-abliterated:latest': ['3877', '91–97'],
            'qwen3-4b-local:latest': ['9672', '67–76'],
            'qwen3-8b-local:latest': ['1311', '48.7'],
          };
          const HEAVY = new Set(['qwen4-35b-a3b-local:latest']);
          const size = b => b >= 2 ** 30 ? (b / 2 ** 30).toFixed(1) + ' GB' : Math.round(b / 2 ** 20) + ' MB';
          const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };

          async function call(path, body) {
            const r = await fetch('/llm/api/' + path, body === undefined ? {} :
              { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
            if (r.status === 401) { location.href = '/llm/'; throw new Error('Locked'); }
            return r;
          }

          async function loadModels() {
            try {
              const r = await call('models');
              const b = await r.json();
              models = r.ok ? b.sort((a, c) => a.name.localeCompare(c.name)) : [];
            } catch { models = []; }
            render();
          }

          function render() {
            list.innerHTML = '';
            if (!models.length) { list.append(el('p', 'muted', 'No models to show. The PC is off or Ollama is not running.')); return; }
            for (const m of models) {
              const ld = loaded.get(m.name), d = m.details || {};
              const card = el('div', 'model' + (current === m.name ? ' active' : ''));
              const top = el('div', 'model-top');
              top.append(el('strong', null, m.name));
              if (ld) top.append(el('span', 'badge', 'Loaded · ' + size(ld.size_vram || 0) + ' VRAM'));
              card.append(top, el('div', 'meta', [d.parameter_size, d.quantization_level, d.family, size(m.size)].filter(Boolean).join(' · ')));
              const b = BENCH[m.name];
              card.append(el('div', b ? 'bench' : 'meta', b ? `Read ${b[0]} tok/s  ·  Write ${b[1]} tok/s` : 'Speed not measured yet'));
              if (HEAVY.has(m.name)) card.append(el('div', 'warn',
                `Heavy: ${size(m.size)} is far bigger than the 8 GB GPU, so it runs mostly on the CPU and is slow. `
                + `It only loads when about ${Math.round(m.size / 1e9 + 1)} GB of RAM + VRAM is free.`));
              const row = el('div', 'model-actions');
              if (busy) row.append(el('span', 'meta', 'In use by someone else'));
              else if (pending.has(m.name)) row.append(el('span', 'meta', ld ? 'Unloading…' : 'Loading… (big models take a while)'));
              else if (ld) {
                const chat = el('button', 'btn btn-sm btn-primary', current === m.name ? 'Chatting' : 'Chat');
                chat.type = 'button'; chat.disabled = current === m.name; chat.onclick = () => select(m.name);
                const un = el('button', 'btn btn-sm btn-ghost', 'Unload'); un.type = 'button'; un.onclick = () => act('unload', m.name);
                row.append(chat, un);
              } else {
                const ldb = el('button', 'btn btn-sm', 'Load'); ldb.type = 'button'; ldb.onclick = () => act('load', m.name);
                row.append(ldb);
              }
              card.append(row);
              list.append(card);
            }
          }

          async function act(kind, name) {
            pending.add(name); render();
            try {
              const r = await call(kind, { model: name });
              const b = await r.json().catch(() => ({}));
              if (!r.ok) alert(b.error || ('Could not ' + kind + ' ' + name));
              else if (kind === 'load') { loaded.set(name, loaded.get(name) || {}); select(name); }
              else { loaded.delete(name); if (current === name) select(null); }
            } catch { }
            pending.delete(name); render();
          }

          function select(name) {
            current = name; history = []; log.innerHTML = '';
            $('chatTitle').textContent = name || 'Load a model, then chat with it';
            $('newBtn').hidden = !name; input.disabled = send.disabled = !name || busy;
            if (name) input.focus();
            render();
          }

          const add = (who, text, cls) => {
            const d = el('div', 'llm-msg ' + (cls || '')); const t = el('div', null, text);
            d.append(el('div', 'who', who), t); log.append(d); log.scrollTop = log.scrollHeight; return t;
          };

          window.onPcStatus = s => {
            const nowBusy = !!s?.busy;
            if (nowBusy !== busy) {
              busy = nowBusy; $('busyNote').hidden = !busy;
              if (busy) select(null); else render();
            }
            const now = new Map((s?.loaded || []).map(m => [m.name, m]));
            const key = [...now.keys()].sort().join('|');
            if (s?.online && !wasOnline) loadModels();
            wasOnline = !!s?.online;
            if (key === loadedKey) return;
            loadedKey = key; loaded = now;
            if (current && !loaded.has(current) && !pending.has(current)) select(null); // unloaded elsewhere or timed out
            render();
          };

          $('newBtn').onclick = () => select(current);
          input.addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); form.requestSubmit(); } });
          form.addEventListener('submit', async e => {
            e.preventDefault();
            const text = input.value.trim(); if (!text || !current) return;
            const model = current;
            input.value = ''; send.disabled = true;
            add('You', text, 'user'); history.push({ role: 'user', content: text });
            const out = add(model, '…');
            let reply = '';
            try {
              const r = await call('chat', { model, messages: history.slice(-40) });
              if (!r.ok) { const b = await r.json().catch(() => ({})); throw new Error(b.error || ('Error ' + r.status)); }
              const reader = r.body.getReader(), dec = new TextDecoder(); let buf = '';
              for (;;) {
                const { done, value } = await reader.read(); if (done) break;
                buf += dec.decode(value, { stream: true });
                let i;
                while ((i = buf.indexOf('\n')) >= 0) {
                  const line = buf.slice(0, i).trim(); buf = buf.slice(i + 1);
                  if (!line) continue;
                  const j = JSON.parse(line);
                  if (j.error) throw new Error(j.error);
                  if (j.message?.content) { reply += j.message.content; out.textContent = reply; log.scrollTop = log.scrollHeight; }
                  if (j.done) window.showSpeed?.(j, out.parentElement);
                }
              }
              if (model === current) history.push({ role: 'assistant', content: reply });
            } catch (err) {
              out.textContent = err.message; out.parentElement.classList.add('err');
              if (model === current) history.pop();
            } finally { send.disabled = !current; input.focus(); }
          });

          loadModels();
        })();
        </script>__PCSCRIPT__</body></html>
        """).Replace("__PCBAR__", PcBar).Replace("__SIDEBTN__", SideBtn).Replace("__PCSCRIPT__", PcBarScript);
}
