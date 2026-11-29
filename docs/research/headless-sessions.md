# Headless-sessions spike (M3.1) — endpoint, scope, and payload research

**Decision: GO** — the Social SDK headless-sessions endpoint exists and is reachable
today; `sdk.social_layer_presence` is a live, accepted OAuth scope. `HeadlessSessionSink`
is the primary M3 sink. The full lifecycle test (activity visible on a real profile) is
**blocked only on Discord application credentials** — see "Blocked on credentials".

Probed 2026-11-29 against `discord.com/api/v10` with no credentials (unauthenticated
failure-taxonomy pass). References: hecker-01/jellycord `docs/research.md` (GPL-3.0 — cited,
not copied) and mrzeappleGit/jellyfin-plugin-discord-presence (MIT — shapes reused with
attribution).

## Endpoint inventory (live probes)

| Request | Response | Verdict |
|---|---|---|
| `POST /api/v10/users/@me/headless-sessions` `{}` (no auth) | **401** `{"message":"401: Unauthorized","code":0}` | route **exists**, auth-gated |
| `GET  /api/v10/users/@me/headless-sessions` | **405** `{"message":"405: Method Not Allowed","code":0}` | path registered for POST only |
| `POST /api/v10/users/@me/headless-sessions/delete` `{"token":"x"}` | **401** | route **exists** |
| `POST /api/v10/users/@me/definitely-not-a-route` (control) | **404** | unknown paths 404 → the 401s above are meaningful |
| `POST /api/v10/users/@me/headless-sessions/activities` (control) | **404** | no separate activities path |
| `POST /api/v10/oauth2/device/authorize` `scope=…` (no client id) | **401** `{"message":"Invalid client id","code":5023}` | device-flow route **exists**, validates client first |

Raw responses are byte-for-byte as shown; no tokens exist in any probe (nothing to redact).

## Scope validity (live probe)

Browser authorize endpoint, bogus `client_id` held constant:

- `scope=openid sdk.social_layer_presence` → **HTTP 302** (passes validation, redirects)
- `scope=openid totally.bogus.scope` (control) → **HTTP 400** (rejected)

The presence scope is accepted by Discord's OAuth validation today. It is also publicly
documented by Discord as `Client::GetDefaultPresenceScopes`
(<https://discord.com/developers/docs/discord-social-sdk/core-concepts/oauth2-scopes>).

## API surface (from prior art, MIT — mrzeappleGit DiscordApi.cs, cited)

Base `https://discord.com/api/v10`:

- **Create/update session**: `POST /users/@me/headless-sessions`
  body `{"activities":[<activity>], "token": <sessionToken>?}` with `Bearer <user access token>`.
  There is **no separate PATCH** — posting again with the returned `token` updates the session.
  The session token **rotates on every response**.
- **Delete**: `POST /users/@me/headless-sessions/delete` body `{"token": <sessionToken>}`.
- **Device link** (LAN-safe, no redirect URL needed): `POST /oauth2/device/authorize`
  form `client_id&scope=sdk.social_layer_presence` → `device_code` + `user_code`;
  user opens `discord.com/activate`; token at `POST /oauth2/token`
  grant `urn:ietf:params:oauth:grant-type:device_code`.
- **Refresh**: `POST /oauth2/token` form `grant_type=refresh_token` — refresh token rotates;
  `invalid_grant` ⇒ link dead, user must re-link. Prior art refreshes 6 h before expiry.
- **Revoke**: `POST /oauth2/token/revoke` (best-effort on unlink).
- **Identity**: `GET /users/@me`.

Operational facts from prior art's README (unverifiable without a live token, carried as
assumptions): sessions **expire at 20 minutes** and are refreshed every **14**.

## Failure taxonomy (as probed)

- **401** — route reachable, no/invalid token (both create and delete). Expected pre-link.
- **404** — only for paths that do not exist; the headless paths are NOT in this class
  (the "endpoint moved" hypothesis is **disproven** as of 2026-11-29).
- **403** — app-not-eligible / insufficient scope: **not testable without a real token**;
  treated at runtime as a hard failure that flips `IsAvailable` to false so the selector
  falls back (design in M3.6).
- **Rate limits** — `x-ratelimit-*` headers present on all probes; unknown buckets until a
  real token exists. M3.6 honors `Retry-After` on 429 regardless.

## Blocked on credentials (the remaining GO condition for live presence)

Everything up to Discord's auth boundary is verified. To run the full lifecycle
(link → create session → activity visible on a profile → clear):

1. A Discord application with the **Social SDK enabled** in the Developer Portal
   (`docs/discord-app-setup.md` already covers app creation for M2 — same application).
2. Its **client id** in plugin config (+ client secret for the code/refresh grants).
3. One human linking via the device code (`discord.com/activate`) — the plugin's link page
   (M3.7) will drive this; the agent can present the code.

With those, the acceptance check is: profile shows "Watching <title>" with poster and
progress bar **while no Discord desktop client runs**.

## Fallback chain (documented per issue #31)

1. **HeadlessSessionSink** (primary, this spike: GO) — per-user OAuth, server-side.
2. **IPC companion** (documented fallback) — local `SET_ACTIVITY` to the user's desktop
   Discord; needs Application ID only; requires Discord running on the viewer's PC.
   Documented in README; no code in M3.
3. **Bot-embed now-playing** (degraded) — bot status is name/state only, no poster/progress;
   implemented in M3 as `BotPresenceSink` so the pipeline is live-verifiable end to end.
4. If all fail: presence marked blocked on epic #5 with the failure reason surfaced in the
   admin status line.
