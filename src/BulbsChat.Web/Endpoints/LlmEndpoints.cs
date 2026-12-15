using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Globalization;
using System.Text.Json;
using BulbsChat.Web.Services;
using Microsoft.AspNetCore.DataProtection;

namespace BulbsChat.Web.Endpoints;

// Private LLM chat at http://<ip>:6969/llm. Hidden from the public domain, gated by Llm:Password,
// and relayed server-side to Ollama (Llm:BaseUrl) so the browser never talks to Ollama directly.
public static class LlmEndpoints
{
    private const string CookieName = "llm_gate";
    private static readonly TimeSpan Session = TimeSpan.FromHours(12);

    public static IEndpointRouteBuilder MapLlm(this IEndpointRouteBuilder app)
    {
        var llm = app.MapGroup("/llm").AddEndpointFilter(async (ctx, next) =>
            // Only reachable by IP (LAN link), never through a hostname such as the public domain.
            IPAddress.TryParse(ctx.HttpContext.Request.Host.Host, out _) ? await next(ctx) : Results.NotFound());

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

            var token = Protector(dp).Protect(DateTimeOffset.UtcNow.Add(Session).ToUnixTimeSeconds().ToString());
            http.Response.Cookies.Append(CookieName, token, new CookieOptions
            {
                HttpOnly = true,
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
            if (!IsUnlocked(http, dp))
                return Results.Unauthorized();
            if (req.Messages is not { Count: > 0 } || req.Messages.Count > 60)
                return Results.BadRequest(new { error = "Send 1 to 60 messages." });

            var messages = new JsonArray();
            foreach (var m in req.Messages)
            {
                var role = m.Role is "user" or "assistant" or "system" ? m.Role : "user";
                messages.Add(new JsonObject { ["role"] = role, ["content"] = (m.Content ?? "")[..Math.Min(m.Content?.Length ?? 0, 8000)] });
            }

            var body = new JsonObject { ["model"] = cfg["Llm:Model"], ["messages"] = messages, ["stream"] = false };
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
                return Results.Ok(new { reply = json?["message"]?["content"]?.ToString() ?? "" });
            }
            catch (HttpRequestException)
            {
                return Results.Json(new { error = "The LLM host is offline (is the PC on?)." }, statusCode: 503);
            }
        }).DisableAntiforgery();

        return app;
    }

    public sealed record LlmMessage(string Role, string? Content);
    public sealed record LlmChatRequest(List<LlmMessage>? Messages);

    private static IDataProtector Protector(IDataProtectionProvider dp) => dp.CreateProtector("BulbsChat.LlmGate");

    private static bool IsUnlocked(HttpContext http, IDataProtectionProvider dp)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName, out var token)) return false;
        try
        {
            return long.TryParse(Protector(dp).Unprotect(token), out var exp)
                && DateTimeOffset.FromUnixTimeSeconds(exp) > DateTimeOffset.UtcNow;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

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
        <header class="llm-top"><strong>{{WebUtility.HtmlEncode(model)}}</strong>
          <button type="button" class="btn btn-sm btn-ghost" id="clearBtn">New chat</button></header>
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
              myLog.push({ who: 'Model', text: body.reply });
            } catch (err) { out.textContent = err.message; out.parentElement.classList.add('err'); history.pop(); myLog.pop(); }
            finally { send.disabled = false; input.focus(); }
          });

          renderTabs();
          refreshTalks();
          setInterval(() => refreshTalks().catch(() => {}), 5000);
        })();
        </script></body></html>
        """;
}
