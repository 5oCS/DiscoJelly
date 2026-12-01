#!/usr/bin/env python3
"""M3 + M0/M1/M2 regression suite against a fresh jellyfin/jellyfin:12 container.

Covers issues #31-#38 exit criteria: everything from container_sso_test.py
(54 checks) plus the M3 surface — presence config-page controls, the user
link page route, presence Status/Links auth matrix, the link-flow authorize
URL (openid sdk.social_layer_presence + PKCE), callback state rejection,
presence config round-trip with restart persistence, and log health.
"""
from __future__ import annotations

import json
import re
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

BASE = "http://localhost:18099"
CONTAINER = "dj-m3"
STATE = Path.home() / ".hermes/cache/scratch/dj-m3"
# Repo-relative: resolve the packaged zip next to this script (dist/),
# matching scripts/container_smoke_test.py.
REPO_ROOT = Path(__file__).resolve().parent.parent
ZIP = next((REPO_ROOT / "dist").glob("DiscoJelly-*.zip"), None)
FAKE_BOT_TOKEN = "FAKE-BOT-LEAK-CHECK-987654321"
FAKE_OAUTH_SECRET = "FAKE-OAUTH-SECRET-LEAK-CHECK-1234567890"
CLIENT_ID = "111222333444555666"

ADMIN_USER = "admin"
ADMIN_PASS = "M3-Container-Test-Pw!"  # throwaway, generated for this test
GUEST_PASS = "M3-Guest-Pw123!"

results: list[tuple[str, bool, str]] = []


def check(name: str, ok: bool, detail: str = "") -> None:
    results.append((name, ok, detail))
    print(f"  [{'PASS' if ok else 'FAIL'}] {name}" + (f" — {detail}" if detail else ""))


def sh(cmd: str, check_rc: bool = True) -> subprocess.CompletedProcess:
    r = subprocess.run(cmd, shell=True, capture_output=True, text=True)
    if check_rc and r.returncode != 0:
        raise RuntimeError(f"command failed ({r.returncode}): {cmd}\n{r.stdout}\n{r.stderr}")
    return r


LAST_HEADERS: dict[str, str] = {}


def http(method: str, path: str, token: str | None = None, body: dict | None = None,
         media_browser: bool = True) -> tuple[int, str, str]:
    """Returns (status, content_type, body_text); headers land in LAST_HEADERS."""
    global LAST_HEADERS
    LAST_HEADERS = {}
    url = BASE + path
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, method=method)
    if data is not None:
        req.add_header("Content-Type", "application/json")
    if media_browser:
        parts = ['Client="M3Test"', 'Device="curl"', 'DeviceId="m3test"', 'Version="1.0.0"']
        if token:
            parts.insert(0, f'Token="{token}"')
        req.add_header("Authorization", "MediaBrowser " + ", ".join(parts))
    elif token:
        req.add_header("X-Emby-Token", token)
    try:
        with urllib.request.urlopen(req, timeout=20) as resp:
            LAST_HEADERS = dict(resp.headers)
            return resp.status, resp.headers.get("Content-Type", ""), resp.read().decode(errors="replace")
    except urllib.error.HTTPError as e:
        LAST_HEADERS = dict(e.headers)
        return e.code, e.headers.get("Content-Type", ""), e.read().decode(errors="replace")
    except OSError as e:
        return 0, "", str(e)


def wait_ready(timeout: int = 120) -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            status, _, _ = http("GET", "/System/Info/Public")
            if status == 200:
                return True
        except OSError:
            pass
        time.sleep(1.5)
    return False


def wait_for(pred, timeout: int = 30, interval: float = 0.5):
    deadline = time.time() + timeout
    while time.time() < deadline:
        value = pred()
        if value:
            return value
        time.sleep(interval)
    return None


def docker_logs() -> str:
    return sh(f"docker logs {CONTAINER} 2>&1", check_rc=False).stdout


def get_config(token: str) -> dict:
    status, _, text = http("GET", "/Plugins", token=token)
    plugins = json.loads(text)
    plugin = next((p for p in plugins
                   if p.get("Name") == "DiscoJelly" or p.get("name") == "DiscoJelly"), None)
    pid = plugin.get("Id") or plugin.get("id")
    status, _, text = http("GET", f"/Plugins/{pid}/Configuration", token=token)
    return json.loads(text) if status == 200 else {}


def post_config(token: str, payload: dict) -> int:
    status, _, text = http("GET", "/Plugins", token=token)
    plugins = json.loads(text)
    plugin = next((p for p in plugins
                   if p.get("Name") == "DiscoJelly" or p.get("name") == "DiscoJelly"), None)
    pid = plugin.get("Id") or plugin.get("id")
    status, _, _ = http("POST", f"/Plugins/{pid}/Configuration", token=token, body=payload)
    return status


def main() -> int:
    # ---------------------------------------------------------------- setup
    print("== setup ==")
    if ZIP is None or not ZIP.exists():
        check("release zip present", False, "run scripts/package.py first")
        return finish()
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true")
    if STATE.exists():
        sh(f"docker run --rm -v {STATE}:/statedir --entrypoint /bin/sh "
           f"jellyfin/jellyfin:12 -c 'rm -rf /statedir/config /statedir/cache' || true",
           check_rc=False)
    (STATE / "config" / "plugins" / "DiscoJelly").mkdir(parents=True)
    with zipfile.ZipFile(ZIP) as zf:
        zf.extractall(STATE / "config" / "plugins" / "DiscoJelly")
    print(f"  extracted {ZIP.name}")

    sh(f"docker run -d --name {CONTAINER} -p 18099:8096 "
       f"-v {STATE}/config:/config -v {STATE}/cache:/cache jellyfin/jellyfin:12")
    if not wait_ready():
        check("server ready", False, "timeout waiting for /System/Info/Public")
        return finish()

    # ---------------------------------------------------------------- wizard + auth
    print("== wizard + auth ==")
    wizard_ready = wait_for(lambda: http("GET", "/Startup/User")[0] == 200, timeout=90)
    if not wizard_ready:
        check("startup API ready", False, "GET /Startup/User never reached 200")
        return finish()
    http("GET", "/Startup/User")

    status = None
    for _ in range(10):
        status, _, _ = http("POST", "/Startup/User",
                            body={"Name": ADMIN_USER, "Password": ADMIN_PASS})
        if status not in (503,):
            break
        time.sleep(2)
    check("wizard POST", status in (204, 200), f"HTTP {status}")

    status, _, text = http("POST", "/Users/AuthenticateByName",
                           body={"Username": ADMIN_USER, "Pw": ADMIN_PASS})
    token = json.loads(text).get("AccessToken") if status == 200 else None
    check("admin authenticate", status == 200 and bool(token),
          f"HTTP {status}" + (" token acquired" if token else f" {text[:120]}"))
    if not token:
        return finish()

    # ---------------------------------------------------------------- plugin load (M0/M1 regression)
    print("== plugin load (regression) ==")
    loaded = wait_for(lambda: "Loaded plugin: DiscoJelly" in docker_logs(), timeout=30)
    check("plugin loads from release zip", bool(loaded))
    logs0 = docker_logs()
    check("hosted bot service started (no crash)",
          "Bot token not configured; gateway idle" in logs0
          and not re.search(r"Unhandled exception|FileNotFoundException|TypeLoadException",
                            logs0))

    # ---------------------------------------------------------------- M2: middleware injection (#29)
    print("== login-button middleware (#29) ==")
    status, ctype, body = http("GET", "/web/index.html")
    check("GET /web/index.html 200 text/html",
          status == 200 and "text/html" in ctype, f"HTTP {status} {ctype}")
    check("NO injection while SSO disabled (feature gate)",
          "/DiscordAuth/login.js" not in body)
    check("page structure intact",
          body.rstrip().endswith("</html>"), body.rstrip()[-40:])

    status, ctype, js = http("GET", "/DiscordAuth/login.js")
    check("GET /DiscordAuth/login.js 200 javascript",
          status == 200 and "javascript" in ctype and "/DiscordAuth/Start" in js,
          f"HTTP {status} {ctype}")

    # Non-web paths must NOT be injected.
    status, _, cfg_body = http("GET", "/web/ConfigurationPage?name=DiscoJelly")
    check("config page loads (M0 regression)",
          status == 200 and "DiscoJelly" in cfg_body, f"HTTP {status}")
    check("config page has full SSO section (#30)",
          all(field in cfg_body for field in
              ("SsoClientSecretInput", "SsoOnlyForLinked", "SsoUserPolicy",
               "SsoGuildId", "RoleLibraryMap", "DefaultLibraryIds",
               "RevokeOnRoleLoss", "RoleSyncIntervalMinutes", "SsoLinkCode",
               "SsoHealthCheck")),
          "all SSO fields present")

    js_url = None
    for candidate in ("/web/ConfigurationPage?name=DiscoJelly.js",
                      "/web/ConfigurationPage?name=DiscoJelly&file=config.js"):
        status, ctype, _ = http("GET", candidate)
        if status == 200 and "javascript" in ctype:
            js_url = candidate
            break
    check("config.js 200 application/javascript", bool(js_url), js_url or "no URL form worked")

    # ---------------------------------------------------------------- M2: anonymous flow endpoints (#26)
    print("== anonymous SSO flow endpoints (#26) ==")
    status, ctype, text = http("GET", "/DiscordAuth/Health")
    check("GET /DiscordAuth/Health -> {ok:true}",
          status == 200 and '"ok"' in text and "true" in text, f"HTTP {status} {text[:80]}")

    status, _, text = http("POST", "/DiscordAuth/Start",
                           body={"App": "Jellyfin Web", "AppVersion": "12.0.0.0",
                                 "DeviceId": "dev-1", "DeviceName": "Browser"})
    check("Start while SSO disabled -> 403", status == 403, f"HTTP {status} {text[:80]}")

    # Enable SSO with a client id (no secret yet — Start only needs the id).
    cfg = get_config(token)
    cfg.update({
        "SsoEnabled": True,
        "ApplicationId": CLIENT_ID,
        "SsoOnlyForLinked": False,
        "SsoUserPolicy": 1,
        "SsoGuildId": "",
        "RoleAdminIds": [],
        "RoleLibraryMap": [],
        "DefaultLibraryIds": [],
        "RevokeOnRoleLoss": True,
        "RoleSyncIntervalMinutes": 15,
    })
    check("config POST (SSO enabled)", post_config(token, cfg) in (200, 204))

    # Now that SSO is enabled, the middleware must inject.
    status, _, body = http("GET", "/web/index.html")
    check("login.js script tag injected once SSO enabled",
          status == 200 and "/DiscordAuth/login.js" in body,
          f"HTTP {status} " + ("tag present" if "/DiscordAuth/login.js" in body else body[:120]))
    check("page structure intact after injection",
          body.rstrip().endswith("</html>"), body.rstrip()[-40:])

    status, _, text = http("POST", "/DiscordAuth/Start",
                           body={"App": "Jellyfin Web", "AppVersion": "12.0.0.0",
                                 "DeviceId": "dev-1", "DeviceName": "Browser"})
    try:
        authorize_url = json.loads(text).get("AuthorizeUrl", "")
    except json.JSONDecodeError:
        authorize_url = ""
    check("Start -> authorize URL (Discord + PKCE S256)",
          status == 200
          and authorize_url.startswith("https://discord.com/oauth2/authorize")
          and "code_challenge_method=S256" in authorize_url
          and f"client_id={CLIENT_ID}" in authorize_url
          and "DiscordAuth%2FCallback" in authorize_url,
          f"HTTP {status} {authorize_url[:150]}")

    status, _, text = http("POST", "/DiscordAuth/Start",
                           body={"App": "a", "AppVersion": "1", "DeviceId": "d", "DeviceName": "n"})
    try:
        authorize_url2 = json.loads(text).get("AuthorizeUrl", "")
    except json.JSONDecodeError:
        authorize_url2 = ""
    state1 = re.search(r"state=([^&]+)", authorize_url or "")
    state2 = re.search(r"state=([^&]+)", authorize_url2 or "")
    check("each Start mints a fresh state",
          bool(state1 and state2 and state1.group(1) != state2.group(1)))

    status, _, text = http("GET", "/DiscordAuth/Callback?code=abc&state=unknown-state")
    check("Callback with unknown state -> 400 html (no code exchange)",
          status == 400 and "invalid or has expired" in text,
          f"HTTP {status} {text[:100]}")
    check("Callback error page does not echo state",
          "unknown-state" not in text)

    status, _, text = http("GET",
                           "/DiscordAuth/Callback?code=abc&state=x&iss=https://evil.example")
    check("Callback with wrong iss -> validation error",
          status == 200 and "validation" in text, f"HTTP {status} {text[:80]}")

    status, _, text = http("POST", "/DiscordAuth/Handoff",
                           body={"Nonce": "nope", "AppName": "a",
                                 "AppVersion": "1", "DeviceId": "d", "DeviceName": "n"})
    check("Handoff with unknown nonce -> 410", status == 410, f"HTTP {status} {text[:80]}")

    # ---------------------------------------------------------------- M2: link endpoint (#26/#30)
    print("== link endpoint auth (#26) ==")
    status, _, _ = http("POST", "/DiscordAuth/Link", body={"Code": "123456"})
    # M6.1 retired the /admin-link stopgap chain: endpoint is gone.
    check("Link endpoint retired by M6.1 -> 404", status == 404, f"HTTP {status}")

    status, _, text = http("POST", "/Users/New", token=token,
                           body={"Name": "guest", "Password": GUEST_PASS})
    check("create guest user", status in (200, 204), f"HTTP {status} {text[:120]}")
    status, _, text = http("POST", "/Users/AuthenticateByName",
                           body={"Username": "guest", "Pw": GUEST_PASS})
    guest_token = json.loads(text).get("AccessToken") if status == 200 else None
    check("guest authenticate", bool(guest_token), f"HTTP {status}")

    if guest_token:
        status, _, text = http("POST", "/DiscordAuth/Link",
                               token=guest_token, body={"Code": "000000"})
        check("Link endpoint retired (authenticated too) -> 404",
              status == 404, f"HTTP {status} {text[:80]}")

    # ---------------------------------------------------------------- M2: SSO admin API (#30)
    print("== SSO admin API auth matrix (#30) ==")
    status, _, _ = http("GET", "/DiscoJelly/api/sso/Status")
    check("sso Status unauthenticated -> 401", status == 401, f"HTTP {status}")
    if guest_token:
        status, _, _ = http("GET", "/DiscoJelly/api/sso/Status", token=guest_token)
        check("sso Status non-admin -> 403", status == 403, f"HTTP {status}")

    status, _, text = http("GET", "/DiscoJelly/api/sso/Status", token=token)
    try:
        sso_status = json.loads(text)
    except json.JSONDecodeError:
        sso_status = {}
    check("sso Status admin -> 200 with shape",
          status == 200 and set(sso_status) >= {
              "SsoEnabled", "ClientIdConfigured", "ClientSecretConfigured",
              "BotTokenConfigured", "GuildConfigured", "RoleGatingConfigured",
              "RedirectUri"},
          f"HTTP {status} {text[:200]}")
    check("Status shows client id configured + redirect URI",
          sso_status.get("ClientIdConfigured") is True
          and str(sso_status.get("RedirectUri", "")).endswith("/DiscordAuth/Callback"),
          str(sso_status.get("RedirectUri")))

    # Secret lifecycle (write-only value).
    status, _, _ = http("POST", "/DiscoJelly/api/sso/Secret",
                        token=token, body={"Value": FAKE_OAUTH_SECRET})
    check("POST sso Secret -> 204", status in (204, 200), f"HTTP {status}")

    status, _, text = http("GET", "/DiscoJelly/api/sso/Status", token=token)
    check("Status -> ClientSecretConfigured true, value never echoed",
          status == 200 and json.loads(text).get("ClientSecretConfigured") is True
          and FAKE_OAUTH_SECRET not in text,
          f"HTTP {status}")

    status, _, text = http("GET", "/DiscoJelly/api/sso/Health", token=token)
    try:
        health = json.loads(text)
    except json.JSONDecodeError:
        health = {}
    check("Health: configured (id+secret) but bot ping fails without token",
          status == 200 and health.get("Configured") is True
          and health.get("BotPingOk") is False
          and "bot token" in str(health.get("BotPingError", "")).lower(),
          f"HTTP {status} {text[:180]}")

    # Set a fake bot token -> Health bot ping fails with a Discord rejection,
    # proving a live outbound call.
    status, _, _ = http("POST", "/DiscoJelly/api/bot/token",
                        token=token, body={"value": FAKE_BOT_TOKEN})
    check("POST bot token", status == 200, f"HTTP {status}")
    time.sleep(2)
    status, _, text = http("GET", "/DiscoJelly/api/sso/Health", token=token)
    try:
        health = json.loads(text)
    except json.JSONDecodeError:
        health = {}
    check("Health: live Discord bot ping attempted (401 rejection)",
          status == 200 and health.get("BotPingOk") is False
          and "401" in str(health.get("BotPingError", "")),
          f"HTTP {status} {text[:180]}")

    status, _, _ = http("DELETE", "/DiscoJelly/api/bot/token", token=token)
    check("DELETE bot token", status == 200, f"HTTP {status}")

    status, _, _ = http("DELETE", "/DiscoJelly/api/sso/Secret", token=token)
    check("DELETE sso Secret -> 204", status in (204, 200), f"HTTP {status}")
    status, _, text = http("GET", "/DiscoJelly/api/sso/Status", token=token)
    check("Status -> ClientSecretConfigured false after clear",
          status == 200 and json.loads(text).get("ClientSecretConfigured") is False)
    status, _, text = http("GET", "/DiscoJelly/api/sso/Health", token=token)
    check("Health -> Configured false after clear (names the problem)",
          status == 200 and json.loads(text).get("Configured") is False
          and "secret" in str(json.loads(text).get("Error", "")).lower(),
          text[:160])

    # ---------------------------------------------------------------- M2: command surface (#23/#30)
    print("== command surface (#23/#30) ==")
    status, _, text = http("GET", "/DiscoJelly/api/bot/status", token=token)
    registered = json.loads(text).get("RegisteredCommands") if status == 200 else None
    # M2 shipped 7 (6 placeholders + /admin-link); M6.1 retired
    # /admin-link and the real command set grew.
    check("command surface grew past M2's 7 (admin-link retired)",
          (registered or 0) > 7, f"RegisteredCommands={registered}")

    # ---------------------------------------------------------------- M2: config round-trip (#30)
    print("== SSO config round-trip (#30) ==")
    cfg = get_config(token)
    cfg.update({
        "SsoEnabled": True,
        "SsoOnlyForLinked": True,
        "SsoUserPolicy": 1,
        "SsoGuildId": "999888777666555444",
        "RoleAdminIds": ["111222333444555"],
        "RoleLibraryMap": [{"RoleId": "222333444555666",
                            "LibraryIds": ["aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"]}],
        "DefaultLibraryIds": ["bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"],
        "RevokeOnRoleLoss": False,
        "RoleSyncIntervalMinutes": 7,
        "ApplicationId": CLIENT_ID,
    })
    check("SSO config POST", post_config(token, cfg) in (200, 204))
    cfg2 = get_config(token)
    check("SSO config GET reflects save (all fields)",
          cfg2.get("SsoEnabled") is True
          and cfg2.get("SsoOnlyForLinked") is True
          and cfg2.get("SsoGuildId") == "999888777666555444"
          and cfg2.get("RoleAdminIds") == ["111222333444555"]
          and (cfg2.get("RoleLibraryMap") or [{}])[0].get("RoleId") == "222333444555666"
          and (cfg2.get("RoleLibraryMap") or [{}])[0].get("LibraryIds")
          == ["aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"]
          and cfg2.get("DefaultLibraryIds") == ["bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"]
          and cfg2.get("RevokeOnRoleLoss") is False
          and cfg2.get("RoleSyncIntervalMinutes") == 7,
          json.dumps({k: cfg2.get(k) for k in
                      ("SsoOnlyForLinked", "SsoGuildId", "RoleSyncIntervalMinutes")})[:180])

    # ---------------------------------------------------------------- M2: gates behave when configured
    print("== configured gates (#26/#28) ==")
    # SsoOnlyForLinked is now true + role gating configured + guild set but no
    # bot token: Callback must fail closed with the misconfiguration page.
    # Mint a real state first. Re-store the secret (cleared above) so the
    # callback actually reaches the Discord token exchange.
    http("POST", "/DiscoJelly/api/sso/Secret", token=token,
         body={"Value": FAKE_OAUTH_SECRET})
    status, _, text = http("POST", "/DiscordAuth/Start",
                           body={"App": "a", "AppVersion": "1", "DeviceId": "d", "DeviceName": "n"})
    try:
        gate_state = re.search(r"state=([^&]+)", json.loads(text).get("AuthorizeUrl", "")).group(1)
    except Exception:
        gate_state = ""
    status, _, text = http("GET", f"/DiscordAuth/Callback?code=abc&state={gate_state}")
    # Without real Discord credentials the exchange itself is rejected —
    # the guild-gate misconfiguration branch is unit-covered
    # (Callback_GuildGate_NoBotToken_Misconfiguration_Denied); live we can
    # prove state validation + the safe exchange-failure page.
    check("Callback with real state reaches Discord exchange (safe failure page)",
          status == 200 and "Discord rejected the sign-in attempt" in text,
          f"HTTP {status} {text[:140]}")
    check("exchange failure page leaks no internals",
          "exception" not in text.lower() and "stack" not in text.lower(),
          text[:100])


    # ---------------------------------------------------------------- M3: Rich Presence (#31-#38)
    print("== Rich Presence (#31-#38) ==")
    status, _, cfg_body = http("GET", "/web/ConfigurationPage?name=DiscoJelly")
    check("config page has full presence section (#38)",
          status == 200 and all(field in cfg_body for field in
              ("PresencePublicUrl", "PresenceRedirectUri", "PresenceFallbackImage",
               "PresenceKindMovie", "PresenceKindEpisode", "PresenceKindSong",
               "HideWhilePaused", "PresenceClearDelaySeconds",
               "PresencePrivateTags", "PresenceOptOutUserIds",
               "PresenceStatusLine", "PresenceOpenLinkPage")),
          f"HTTP {status}")

    # User-facing link page (#37).
    status, ctype, body = http("GET", "/web/ConfigurationPage?name=DiscoJellyPresenceLink")
    check("presence link page serves (#37)",
          status == 200 and "text/html" in ctype
          and "Discord Rich Presence" in body and "Link Discord account" in body,
          f"HTTP {status} {ctype}")
    check("link page leaks no secrets",
          FAKE_OAUTH_SECRET not in body and FAKE_BOT_TOKEN not in body
          and ADMIN_PASS not in body and "client_secret" not in body)

    # Presence API auth matrix (#38).
    status, _, _ = http("GET", "/DiscoJelly/api/presence/Status")
    check("presence Status requires auth", status == 401, f"HTTP {status}")
    status, _, text = http("POST", "/DiscoJelly/api/presence/Link")
    check("presence Link requires auth", status == 401, f"HTTP {status}")
    status, _, text = http("POST", "/DiscoJelly/api/presence/Unlink")
    check("presence Unlink requires auth", status == 401, f"HTTP {status}")

    status, _, text = http("GET", "/DiscoJelly/api/presence/Status", token=token)
    check("presence Status 200 for admin",
          status == 200 and '"SpikeGo"' in text and '"HeadlessAvailable"' in text
          and '"Linked"' in text,
          f"HTTP {status} {text[:160]}")
    status, _, text = http("GET", "/DiscoJelly/api/presence/Links", token=token)
    check("presence Links admin count starts at 0",
          status == 200 and json.loads(text).get("Count") == 0,
          f"HTTP {status} {text[:80]}")

    # Link flow start (#37): without redirect configured -> 400.
    status, _, text = http("POST", "/DiscoJelly/api/presence/Link", token=token)
    check("Link without redirect URI -> 400", status == 400, f"HTTP {status} {text[:100]}")

    # Configure presence and re-try.
    cfg = get_config(token)
    cfg.update({
        "PresenceEnabled": True,
        "PresencePublicUrl": "https://jellyfin.test.example",
        "PresenceRedirectUri": "https://jellyfin.test.example/DiscoJelly/api/presence/callback",
        "PresenceFallbackImage": "https://cdn.test.example/fallback.png",
        "PresenceKinds": ["Movie", "Episode"],
        "HideWhilePaused": False,
        "PresenceClearDelaySeconds": 45,
        "PresencePrivateTags": ["hidden", "internal"],
        "PresenceOptOutUserIds": ["cccccccc-cccc-cccc-cccc-cccccccccccc"],
    })
    check("config POST (presence enabled)", post_config(token, cfg) in (200, 204))

    status, _, text = http("POST", "/DiscoJelly/api/presence/Link", token=token)
    try:
        purl = json.loads(text).get("Url", "")
    except json.JSONDecodeError:
        purl = ""
    check("Link -> Discord authorize URL (presence scope + PKCE)",
          status == 200 and purl.startswith("https://discord.com/oauth2/authorize")
          and "sdk.social_layer_presence" in purl and "openid" in purl
          and "code_challenge_method=S256" in purl
          and f"client_id={CLIENT_ID}" in purl
          and "presence%2Fcallback" in purl,
          f"HTTP {status} {purl[:200]}")

    # Callback state validation (#37): bogus state -> error redirect. Use a
    # no-follow fetch so the 302 itself (and its Location) is observable.
    class _NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, req, fp, code, msg, headers, newurl):
            return None

    nofollow = urllib.request.build_opener(_NoRedirect)
    try:
        with nofollow.open(BASE + "/DiscoJelly/api/presence/callback?code=x&state=bogus",
                           timeout=20) as resp:
            cb_status, cb_loc = resp.status, resp.headers.get("Location", "")
    except urllib.error.HTTPError as e:
        cb_status, cb_loc = e.code, e.headers.get("Location", "")
    check("presence Callback rejects bogus state",
          cb_status in (302, 303) and "error=invalid_state" in (cb_loc or ""),
          f"HTTP {cb_status} Location={(cb_loc or '')[:160]}")

    # Status flags reflect configuration (defense-in-depth validation).
    status, _, text = http("GET", "/DiscoJelly/api/presence/Status", token=token)
    st = json.loads(text) if status == 200 else {}
    check("Status reflects config (enabled/url/redirect/secret)",
          st.get("Enabled") is True and st.get("PublicUrlValid") is True
          and st.get("RedirectConfigured") is True and st.get("HasSecret") is True,
          json.dumps(st)[:220])

    # Loopback public URL -> flagged invalid (PluginConfiguration.Validate
    # mirrors this client-side; the resolver rejects it at runtime too).
    cfg = get_config(token)
    cfg["PresencePublicUrl"] = "http://localhost:8096"
    post_config(token, cfg)
    status, _, text = http("GET", "/DiscoJelly/api/presence/Status", token=token)
    check("loopback public URL flagged invalid",
          json.loads(text).get("PublicUrlValid") is False, text[:140])
    cfg = get_config(token)
    cfg["PresencePublicUrl"] = "https://jellyfin.test.example"
    post_config(token, cfg)

    # Presence config round-trip (#38).
    cfg2 = get_config(token)
    check("presence config round-trip",
          cfg2.get("PresenceEnabled") is True
          and cfg2.get("PresencePublicUrl") == "https://jellyfin.test.example"
          and cfg2.get("PresenceRedirectUri")
          == "https://jellyfin.test.example/DiscoJelly/api/presence/callback"
          and cfg2.get("PresenceFallbackImage") == "https://cdn.test.example/fallback.png"
          and cfg2.get("PresenceKinds") == ["Movie", "Episode"]
          and cfg2.get("HideWhilePaused") is False
          and cfg2.get("PresenceClearDelaySeconds") == 45
          and cfg2.get("PresencePrivateTags") == ["hidden", "internal"]
          and [str(__import__("uuid").UUID(x)) for x in
               cfg2.get("PresenceOptOutUserIds", [])]
          == ["cccccccc-cccc-cccc-cccc-cccccccccccc"],
          json.dumps({k: cfg2.get(k) for k in
                      ("PresenceEnabled", "PresenceKinds", "PresenceClearDelaySeconds")})[:200])

    # Unlink when never linked: clean no-op, 200.
    status, _, text = http("POST", "/DiscoJelly/api/presence/Unlink", token=token)
    check("Unlink without a link is a clean no-op",
          status == 200, f"HTTP {status} {text[:80]}")

    # ---------------------------------------------------------------- restart persistence
    print("== restart persistence ==")
    sh(f"docker restart {CONTAINER}")
    if not wait_ready(timeout=90):
        check("server ready after restart", False)
        return finish()
    wait_for(lambda: http("GET", "/Startup/User")[0] == 200, timeout=90)
    wait_for(lambda: docker_logs().count("Loaded plugin: DiscoJelly") >= 2, timeout=30)
    token2 = None
    for attempt in range(15):
        status, _, text = http("POST", "/Users/AuthenticateByName",
                               body={"Username": ADMIN_USER, "Pw": ADMIN_PASS})
        if status == 200:
            token2 = json.loads(text).get("AccessToken")
            break
        print(f"  (re-auth attempt {attempt + 1}: HTTP {status} {text[:100]})")
        time.sleep(3)
    check("re-auth after restart", bool(token2))
    if token2:
        cfg3 = get_config(token2)
        check("SSO config survives restart (XML round-trip)",
              cfg3.get("SsoEnabled") is True
              and cfg3.get("SsoOnlyForLinked") is True
              and cfg3.get("SsoGuildId") == "999888777666555444"
              and cfg3.get("RoleSyncIntervalMinutes") == 7,
              json.dumps({k: cfg3.get(k) for k in ("SsoGuildId", "RoleSyncIntervalMinutes")}))
        check("presence config survives restart",
              cfg3.get("PresenceEnabled") is True
              and cfg3.get("PresenceKinds") == ["Movie", "Episode"]
              and cfg3.get("PresenceClearDelaySeconds") == 45
              and cfg3.get("HideWhilePaused") is False,
              json.dumps({k: cfg3.get(k) for k in
                          ("PresenceEnabled", "PresenceKinds", "PresenceClearDelaySeconds")}))
        status, _, body = http("GET", "/web/index.html")
        check("middleware still injecting after restart",
              status == 200 and "/DiscordAuth/login.js" in body, f"HTTP {status}")
        status, _, text = http("GET", "/DiscoJelly/api/sso/Status", token=token2)
        check("sso Status alive after restart",
              status == 200 and json.loads(text).get("ClientIdConfigured") is True,
              f"HTTP {status} {text[:120]}")
        status, _, text = http("GET", "/DiscoJelly/api/presence/Status", token=token2)
        check("presence Status alive after restart",
              status == 200 and json.loads(text).get("SpikeGo") is True
              and json.loads(text).get("Enabled") is True,
              f"HTTP {status} {text[:160]}")
        status, _, body = http("GET", "/web/ConfigurationPage?name=DiscoJellyPresenceLink")
        check("link page still serves after restart",
              status == 200 and "Discord Rich Presence" in body, f"HTTP {status}")

    # ---------------------------------------------------------------- log health
    print("== log health ==")
    logs = docker_logs()
    check("fake bot token NEVER appears in logs", FAKE_BOT_TOKEN not in logs)
    check("fake oauth secret NEVER appears in logs", FAKE_OAUTH_SECRET not in logs)
    check("admin password never logged", ADMIN_PASS not in logs)
    check("plugin loaded twice (restart)", logs.count("Loaded plugin: DiscoJelly") >= 2)
    error_lines = [ln for ln in logs.splitlines()
                   if re.search(r"\b(error|exception|fatal)\b", ln, re.I)
                   and "Gateway attempt failed" not in ln
                   and FAKE_BOT_TOKEN not in ln
                   and FAKE_OAUTH_SECRET not in ln]
    expected = [ln for ln in error_lines
                if "401" in ln or "unauthorized" in ln.lower()
                or "Invalid" in ln or "login" in ln.lower()
                or "sign-in" in ln.lower() or "SSO" in ln
                or "token exchange failed" in ln]
    unexpected = [ln for ln in error_lines if ln not in expected]
    check("no unexpected error lines in logs", not unexpected,
          f"{len(unexpected)} unexpected" + (f"; first: {unexpected[0][:180]}" if unexpected else ""))
    check("no DI/startup failures (TypeLoad/FileNotFound/InvalidOperation)",
          not re.search(r"TypeLoadException|FileNotFoundException|Unable to resolve service",
                        logs))

    return finish()


def finish() -> int:
    print("\n== summary ==")
    failed = [name for name, ok, _ in results if not ok]
    print(f"  {len(results) - len(failed)}/{len(results)} passed")
    if failed:
        print("  FAILED:")
        for name in failed:
            print(f"    - {name}")
    logs = docker_logs()
    interesting = [ln for ln in logs.splitlines()
                   if re.search(r"DiscoJelly|SSO|error|exception", ln, re.I)]
    if failed and interesting:
        print("  interesting log lines:")
        for ln in interesting[-30:]:
            print(f"    | {ln[:200]}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
