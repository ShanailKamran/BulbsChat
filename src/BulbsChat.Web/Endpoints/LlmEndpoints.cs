using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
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
        <header class="llm-top"><strong>{{WebUtility.HtmlEncode(model)}}</strong>
          <button type="button" class="btn btn-sm btn-ghost" id="clearBtn">New chat</button></header>
        <div class="llm-log" id="log" role="log" aria-live="polite"></div>
        <form class="composer" id="form">
          <textarea id="input" rows="1" placeholder="Message" aria-label="Message" required></textarea>
          <button type="submit" class="btn btn-primary" id="send">Send</button>
        </form>
        <script>
        (() => {
          const log = document.getElementById('log'), form = document.getElementById('form'),
                input = document.getElementById('input'), send = document.getElementById('send');
          let history = [];
          const add = (who, text, cls) => {
            const d = document.createElement('div');
            d.className = 'llm-msg ' + (cls || '');
            const w = document.createElement('div'); w.className = 'who'; w.textContent = who;
            const t = document.createElement('div'); t.textContent = text;
            d.append(w, t); log.append(d); log.scrollTop = log.scrollHeight; return t;
          };
          document.getElementById('clearBtn').onclick = () => { history = []; log.innerHTML = ''; };
          input.addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); form.requestSubmit(); } });
          form.addEventListener('submit', async e => {
            e.preventDefault();
            const text = input.value.trim(); if (!text) return;
            input.value = ''; send.disabled = true;
            add('You', text, 'user'); history.push({ role: 'user', content: text });
            const out = add('Model', '…');
            try {
              const res = await fetch('/llm/chat', { method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ messages: history.slice(-40) }) });
              if (res.status === 401) { location.reload(); return; }
              const body = await res.json().catch(() => ({}));
              if (!res.ok) throw new Error(body.error || ('Error ' + res.status));
              out.textContent = body.reply; history.push({ role: 'assistant', content: body.reply });
            } catch (err) { out.textContent = err.message; out.parentElement.classList.add('err'); history.pop(); }
            finally { send.disabled = false; input.focus(); }
          });
        })();
        </script></body></html>
        """;
}
