using System.Net;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Embedded set-password page (M6.2, issue #55). Server-rendered with no
/// external assets; the token travels as a hidden field and the form posts
/// JSON back to <c>/DiscordAuth/Password</c>.
///
/// Anti-enumeration: every ticket failure renders the SAME generic error
/// (unknown, expired, locked and consumed are indistinguishable).
/// </summary>
public static class PasswordPage
{
    // Double-dollar raw strings: braces are literal, {{expr}} interpolates.
    // The page's own JavaScript needs no interpolation at all.

    private const string FormScript = """
        document.getElementById('pwform').addEventListener('submit', async function (e) {
          e.preventDefault();
          var pw = document.getElementById('password').value;
          var msg = document.getElementById('msg');
          if (pw !== document.getElementById('confirm').value) {
            if (msg) msg.remove();
            var p = document.createElement('p');
            p.className = 'err'; p.id = 'msg';
            p.textContent = 'Passwords do not match.';
            e.target.insertBefore(p, e.target.firstChild);
            return;
          }
          var res = await fetch('/DiscordAuth/Password', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
              token: document.getElementById('token').value,
              password: pw,
              confirmPassword: document.getElementById('confirm').value
            })
          });
          var body = await res.json().catch(function () { return {}; });
          if (res.ok && body.ok) {
            document.body.innerHTML =
              '<h1>All set</h1><p>Your password was changed. ' +
              'Sign in again on your other devices.</p>';
          } else {
            if (msg) msg.remove();
            var q = document.createElement('p');
            q.className = 'err'; q.id = 'msg';
            q.textContent = body.error ||
              'The password could not be set. Request a new link.';
            e.target.insertBefore(q, e.target.firstChild);
          }
        });
        """;

    /// <summary>Renders the form, or an error view when <paramref name="token"/> is null.</summary>
    public static string Render(string? token, string? error)
    {
        var errorHtml = error is null
            ? string.Empty
            : $"<p class=\"err\">{WebUtility.HtmlEncode(error)}</p>";

        if (token is null)
        {
            return Wrap(
                "<h1>Set your Jellyfin password</h1>" +
                errorHtml +
                "<p class=\"muted\">This password link is invalid or expired. " +
                "Ask for a new one with <code>/discojelly-password</code>.</p>");
        }

        return Wrap(
            "<h1>Set your Jellyfin password</h1>" +
            errorHtml +
            $$"""
            <form method="post" action="javascript:void(0)" id="pwform">
              <input type="hidden" id="token" value="{{WebUtility.HtmlEncode(token)}}" />
              <label for="password">New password</label>
              <input type="password" id="password" autocomplete="new-password" required minlength="8" />
              <label for="confirm">Confirm password</label>
              <input type="password" id="confirm" autocomplete="new-password" required minlength="8" />
              <button type="submit">Set password</button>
              <p class="muted">Links expire 30 minutes after issue.</p>
            </form>
            <script>
            {{FormScript}}
            </script>
            """);
    }

    private static string Wrap(string body) =>
        $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8" />
        <meta name="viewport" content="width=device-width, initial-scale=1" />
        <title>DiscoJelly — set password</title>
        <style>
          body { font-family: system-ui, sans-serif; background:#101014; color:#e8e8ee;
                 display:flex; justify-content:center; padding-top:8vh; margin:0; }
          .card { background:#181822; border:1px solid #2a2a3a; border-radius:10px;
                  padding:2rem; width:min(24rem, 92vw); }
          h1 { font-size:1.2rem; margin-top:0; }
          label { display:block; font-size:.85rem; margin:.9rem 0 .25rem; color:#a8a8b8; }
          input { width:100%; padding:.55rem .7rem; border-radius:6px;
                  border:1px solid #33334a; background:#101014; color:#e8e8ee;
                  box-sizing:border-box; }
          button { margin-top:1.1rem; width:100%; padding:.6rem; border:0; border-radius:6px;
                   background:#5865F2; color:#fff; font-weight:600; cursor:pointer; }
          .err { color:#ff6b6b; font-size:.9rem; }
          .muted { color:#8a8a9a; font-size:.8rem; }
          code { background:#101014; padding:.1rem .35rem; border-radius:4px; }
        </style>
        </head>
        <body><div class="card">{{body}}</div></body>
        </html>
        """;
}
