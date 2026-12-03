using System.Text;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Server-rendered pages for the SSO browser handoff (M2, issue #26).
///
/// The callback page never receives the access token: it holds only a
/// one-time nonce and completes the sign-in via
/// <c>POST /DiscordAuth/Handoff</c> after the Jellyfin web client has
/// initialized its own localStorage (hidden-iframe bootstrap — the
/// observed behavior of the reference flow, re-implemented here).
/// </summary>
public static class SsoCallbackPage
{
    /// <summary>Renders the handoff page.</summary>
    /// <param name="nonce">One-time handoff nonce.</param>
    /// <returns>HTML.</returns>
    public static string Render(string nonce)
    {
        ArgumentException.ThrowIfNullOrEmpty(nonce);

        var nonceJson = ToJson(nonce);

        return $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="robots" content="noindex">
<title>Completing sign-in…</title>
</head>
<body>
<p id="sso-status">Completing Discord sign-in…</p>
<script>
(function () {
  var NONCE = {{nonceJson}};
  var statusEl = document.getElementById('sso-status');
  function fail(message) {
    statusEl.textContent = message;
    statusEl.style.color = '#b00020';
  }
  // Resolve every URL against the origin this page was actually served
  // from. A server-computed base URL breaks behind reverse proxies that
  // rewrite scheme or host: the browser then refuses the iframe and the
  // handoff call as mixed content / cross-origin ("Failed to fetch") even
  // though this page itself loaded fine (issue #106).
  var prefix = location.pathname.replace(/\/DiscordAuth\/Callback\/?$/, '');
  var handoffUrl = prefix + '/DiscordAuth/Handoff';
  var webUrl = prefix + '/web/index.html';
  var iframe = document.createElement('iframe');
  iframe.style.display = 'none';
  iframe.src = webUrl;
  document.body.appendChild(iframe);
  var tries = 0;
  var timer = setInterval(function () {
    var creds = null;
    var deviceId = null;
    try {
      creds = JSON.parse(localStorage.getItem('jellyfin_credentials') || 'null');
      deviceId = localStorage.getItem('_deviceId2');
    } catch (e) { /* storage blocked or malformed */ }
    if (creds && creds.Servers && creds.Servers.length && deviceId) {
      clearInterval(timer);
      handOff(creds, deviceId);
    } else if (++tries > 60) {
      clearInterval(timer);
      fail('Timed out initializing the Jellyfin client. Close this tab and sign in again.');
    }
  }, 500);
  function postHandoff(attempt, payload) {
    return fetch(handoffUrl, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify(payload)
    }).then(function (r) {
      if (r.ok) return r.json();
      // HTTP-level failure: surface the server's own message so the
      // next report is actionable instead of a bare status number.
      return r.text().then(function (body) {
        throw new Error('handoff status ' + r.status + (body ? ' — ' + body.slice(0, 300) : ''));
      }, function () {
        throw new Error('handoff status ' + r.status);
      });
    }).catch(function (err) {
      // fetch() rejects with TypeError on connection-level failures
      // ("Failed to fetch"): reset connections, HTTP/2 blips, proxy
      // restarts. Retry those; HTTP errors surface immediately above.
      var network = err instanceof TypeError;
      if (network && attempt < 2) {
        return new Promise(function (resolve) {
          setTimeout(resolve, 400 * (attempt + 1));
        }).then(function () { return postHandoff(attempt + 1, payload); });
      }
      if (network) {
        throw new Error('could not reach ' + location.host + ' (network error) — if a reverse proxy sits in front of Jellyfin, confirm it forwards POST ' + handoffUrl);
      }
      throw err;
    });
  }
  function handOff(creds, deviceId) {
    var appName = 'Jellyfin Web';
    var appVersion = '12.0.0.0';
    var deviceName = 'Web Browser';
    try {
      if (typeof ApiClient !== 'undefined') {
        appVersion = ApiClient.appVersion() || appVersion;
        deviceName = ApiClient.deviceName() || deviceName;
      }
    } catch (e) { /* fall back to defaults */ }
    var payload = {
      Nonce: NONCE,
      AppName: appName,
      AppVersion: appVersion,
      DeviceId: deviceId,
      DeviceName: deviceName
    };
    postHandoff(0, payload).then(function (result) {
      var server = creds.Servers[0];
      server.AccessToken = result.AccessToken;
      server.UserId = result.UserId;
      localStorage.setItem('jellyfin_credentials', JSON.stringify(creds));
      localStorage.setItem('enableAutoLogin', 'true');
      statusEl.textContent = 'Signed in. Redirecting…';
      window.location.replace(webUrl);
    }).catch(function (err) {
      fail('Could not complete sign-in (' + err.message + '). Close this tab and sign in again.');
    });
  }
})();
</script>
</body>
</html>
""";
    }

    /// <summary>
    /// Renders a plain error page for a denied callback. The message is
    /// HTML-encoded — no reflection of attacker-controlled markup.
    /// </summary>
    /// <param name="message">Operator-safe denial reason.</param>
    /// <returns>HTML.</returns>
    public static string RenderError(string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(message);
        var safe = System.Net.WebUtility.HtmlEncode(message);

        return $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="robots" content="noindex">
<title>Sign-in failed</title>
</head>
<body>
<p>{{safe}}</p>
<p><a href="/web/index.html">Back to Jellyfin</a></p>
</body>
</html>
""";
    }

    private static string ToJson(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '<':
                    sb.Append("\\u003c");
                    break;
                case '>':
                    sb.Append("\\u003e");
                    break;
                case '&':
                    sb.Append("\\u0026");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\u2028':
                    sb.Append("\\u2028");
                    break;
                case '\u2029':
                    sb.Append("\\u2029");
                    break;
                default:
                    if (char.IsControl(ch))
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }
}
