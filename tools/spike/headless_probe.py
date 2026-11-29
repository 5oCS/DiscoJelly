#!/usr/bin/env python3
"""M3.1 spike probe: Discord Social SDK headless-sessions endpoint existence + scope.

Re-runnable failure-taxonomy check (unauthenticated, credential-free):

  1. POST  /api/v10/users/@me/headless-sessions          -> expect 401 (exists)
  2. GET   same path                                     -> expect 405 (POST-only)
  3. POST  /api/v10/users/@me/headless-sessions/delete   -> expect 401 (exists)
  4. POST  /api/v10/oauth2/device/authorize              -> expect 401 invalid client id (exists)
  5. controls (bogus paths)                              -> expect 404
  6. scope validation: authorize with sdk.social_layer_presence
     vs a bogus scope, bogus client held constant        -> 302 vs 400 = scope live

Exit code 0 when every expectation holds (GO signal), 1 otherwise.
Evidence recorded in docs/research/headless-sessions.md.
"""
from __future__ import annotations

import sys
import urllib.error
import urllib.parse
import urllib.request

API = "https://discord.com/api/v10"
EXPECT = []


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    """Observe the raw status: a valid-scope authorize answers 302, and
    urllib's default redirect-following would mask it as the final 200."""

    def redirect_request(self, *args, **kwargs):  # noqa: D102
        return None


_OPENER = urllib.request.build_opener(_NoRedirect)


def req(method: str, url: str, data: bytes | None = None, ctype: str | None = None,
        follow: bool = True):
    request = urllib.request.Request(url, data=data, method=method)
    if ctype:
        request.add_header("Content-Type", ctype)
    request.add_header("User-Agent", "DiscoJelly-spike/1.0")
    opener = urllib.request.urlopen if follow else _OPENER.open
    try:
        with opener(request, timeout=20) as resp:
            return resp.status, resp.read().decode(errors="replace")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode(errors="replace")
    except Exception as e:  # noqa: BLE001 - probe must report any network failure
        return 0, str(e)


def check(label: str, got: int, want: int, body: str = "") -> bool:
    ok = got == want
    EXPECT.append(ok)
    print(f"  [{'ok' if ok else 'FAIL'}] {label}: got {got}, want {want}"
          + (f"  body: {body[:90]}" if body else ""))
    return ok


def main() -> int:
    print("== endpoint existence (no credentials) ==")
    status, body = req("POST", f"{API}/users/@me/headless-sessions", b"{}",
                       "application/json")
    check("POST headless-sessions is auth-gated (exists)", status, 401, body)

    status, body = req("GET", f"{API}/users/@me/headless-sessions")
    check("GET headless-sessions -> 405 (POST-only route)", status, 405, body)

    status, body = req("POST", f"{API}/users/@me/headless-sessions/delete",
                       b'{"token":"probe"}', "application/json")
    check("POST headless-sessions/delete is auth-gated (exists)", status, 401, body)

    status, body = req("POST", f"{API}/oauth2/device/authorize",
                       b"scope=sdk.social_layer_presence",
                       "application/x-www-form-urlencoded")
    check("POST oauth2/device/authorize exists (invalid client id)",
          status, 401, body)

    print("== controls (must 404) ==")
    status, body = req("POST", f"{API}/users/@me/definitely-not-a-route", b"{}",
                       "application/json")
    check("bogus path -> 404", status, 404, body)

    status, body = req("POST", f"{API}/users/@me/headless-sessions/activities",
                       b"{}", "application/json")
    check("activities sub-path does not exist -> 404", status, 404, body)

    print("== scope validation (bogus client held constant) ==")
    base = ("https://discord.com/api/oauth2/authorize?client_id=000000000000000000"
            "&response_type=code&redirect_uri=https%3A%2F%2Fexample.com%2Fcb&scope=")
    status, _ = req("GET", base + urllib.parse.quote("openid sdk.social_layer_presence"),
                    follow=False)
    check("presence scope accepted (302 past validation)", status, 302)
    status, _ = req("GET", base + urllib.parse.quote("openid totally.bogus.scope"))
    check("bogus scope rejected (400)", status, 400)

    passed = sum(EXPECT)
    print(f"\n{passed}/{len(EXPECT)} expectations met -> "
          + ("GO (endpoint + scope live; full lifecycle needs app credentials)"
             if passed == len(EXPECT) else "NO-GO / re-check Discord changes"))
    return 0 if passed == len(EXPECT) else 1


if __name__ == "__main__":
    sys.exit(main())
