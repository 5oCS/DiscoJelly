# SSO Behavior Contract (research)

**Purpose:** the behavior DiscoJelly implements for Discord SSO, written *before*
any code (clean-room discipline, issue #23). Sources: Discord's public OAuth2
documentation and observed *behavior* of a reference plugin (README-level only —
no source files opened, no code copied; that project is unlicensed).

**Status:** spec for milestone M2 (#23–#30). Deviations from the reference are
marked ⚖.

## Flow

```mermaid
sequenceDiagram
    participant U as User
    participant J as Jellyfin (DiscoJelly)
    participant D as Discord
    U->>J: Click "Sign in with Discord" (/DiscordAuth/Authorize)
    J->>J: state = CSPRNG(16B), PKCE verifier/challenge, store (10-min, single-use)
    J->>J: set HttpOnly Secure temp cookie (state binding)
    J->>U: 302 → discord.com/oauth2/authorize?client_id&redirect_uri&scope=identify email guilds&state&code_challenge=S256
    U->>D: Consent screen
    D->>U: 302 → https://<jellyfin>/DiscordAuth/Callback?code&state&iss
    U->>J: GET /DiscordAuth/Callback
    J->>J: cookie matches state? → consume state (once) → clear cookie
    J->>D: POST /api/oauth2/token (form: grant_type, code, redirect_uri, client_id, client_secret, code_verifier)
    D-->>J: access_token, expires_in, scope
    J->>D: GET /api/v10/users/@me (Bearer)
    D-->>J: id, username, global_name, avatar, email, verified
    J->>J: resolve/create Jellyfin user per policy → establish Jellyfin session
    Note over J,D: role sync (M2.6): GET /guilds/{g}/members/{u} with BOT token
```

## Wire facts used (Discord OAuth2 docs)

- Authorize URL: `https://discord.com/oauth2/authorize`
- Token URL: `https://discord.com/api/oauth2/token` — **form-urlencoded only**
  (JSON is rejected by Discord). Client auth: HTTP Basic or `client_id` +
  `client_secret` in the body; DiscoJelly uses the form-body method together
  with PKCE `code_verifier` (S256).
- Token response fields consumed: `access_token`, `expires_in`, `scope`
  (`token_type`/`refresh_token` ignored — sessions are short-lived; we do not
  run long-lived Discord sessions).
- Redirect back carries `code`, `state`, and `iss` (issuer id, RFC 9207).
  `iss` is validated as informational only; `state` is the CSRF control.
- Scopes requested: `identify email guilds`.
  - `identify` → `/users/@me` basic fields
  - `email` → `email`, `verified`
  - `guilds` → user-side guild list (availability check; role *reads* use the
    bot token instead)
- Role fetch: `GET /guilds/{guild.id}/members/{user.id}` with
  `Authorization: Bot <bot token>` → `roles[]` (role IDs). 404 = user not in
  guild → treated as "no roles" (left the server).
- PKCE: RFC 7636, `code_challenge_method=S256`; verifier = 64 CSPRNG bytes →
  base64url (43–128 chars); challenge = base64url(SHA256(verifier)).

## Session & user-resolution policy

| Policy | Behavior |
|---|---|
| `LinkOnly` (default ⚖) | Only users already linked to a Discord identity may sign in via SSO; everyone else gets a friendly "ask an admin to link your account" page. Reference auto-creates by default — we default to the safer option. |
| `AutoCreate` | Unknown Discord user → create Jellyfin user from `global_name` (sanitized, collision-suffixed `name`, `name-2`, …), random initial password, `mustChangePassword` set (password ticket completes at M6). |

Linking at M2 is done by the temporary admin command `/admin-link
<discordId> <jellyfinUser>`; M6's AccountLinkService replaces it.

## Role mapping semantics

Config: `RoleMappings = [{ RoleId, IsAdmin, LibraryIds[] }]`,
`DefaultLibraryIds[]`, `RevokeOnRoleLoss` (bool).

For a linked user with Discord roles `R`:

```text
matched   = mappings where RoleId ∈ R
desired libraries = ⋃ matched.LibraryIds  ∪  DefaultLibraryIds
desired admin     = any matched.IsAdmin == true
```

| Event | Effect |
|---|---|
| Role granted | Recomputed on next sync → grants appear |
| Role revoked | Recomputed → grants removed (subject to `DefaultLibraryIds` remaining) |
| User leaves guild (member fetch 404) | `R = ∅` → mapped grants revoked; defaults remain |
| User leaves guild (reference behavior) | ⚖ reference **disables the account entirely**; DiscoJelly only revokes *mapped* grants unless an operator maps everything through role mappings. Documented difference — disabling accounts on guild exit is too destructive as a default. |
| Rejoin + roles restored | Next sync restores grants (idempotent) |

Sync triggers: interval (default 900 s), `GUILD_MEMBER_UPDATE` gateway event
(needs Server Members Intent), manual `/resync` (admin).

## Edge cases

| Case | Handling |
|---|---|
| **Email unverified** | Login proceeds; `verified` is recorded but not a gate (Discord marks most accounts verified; gating would lock out legitimate users). Flag available for future policy tightening. |
| **MFA on Discord** | Not an issue for us: MFA is satisfied inside Discord's own consent screen; our token exchange never sees credentials. |
| **Username collision on auto-create** | Suffix with `-2`, `-3`, …; never overwrite an existing user. Linking is by Discord ID (snowflake, globally unique), so collisions never merge accounts. |
| **Redirect mismatch** | Exact string comparison, no normalization. Mismatch → clear `redirect_mismatch` failure page naming the fix (register the URI shown in plugin config). |
| **State replay / reuse** | Single-use `TryConsume` within 10-min TTL; replay → `state_expired` failure page. |
| **State cookie missing/mismatch** (CSRF, third-party callback forge) | Cookie is `HttpOnly; Secure; SameSite=None` (set on `/DiscordAuth/Authorize`, checked + cleared on callback). Mismatch → `state_mismatch` failure page. |
| **Discord outage / non-2xx API** | Typed failure page (`api_error`), no stack traces, no token material anywhere in the page or logs. |
| **Authorization code reuse** | Discord returns `invalid_grant` → typed `OAuthExchangeException` → failure page. |
| **SSO disabled** | Button not injected, `/DiscordAuth/Authorize` returns a plain "SSO is disabled" page, password auth untouched. |

## Password-login interaction (M2.5)

| Config | Linked user password attempt | Unlinked user |
|---|---|---|
| `SsoEnabled=false` or `SsoOnlyForLinked=false` | Normal Jellyfin behavior (pass-through, bit-for-bit) | Normal |
| `SsoEnabled && SsoOnlyForLinked` | Rejected: "This account signs in with Discord." | Normal pass-through |

The plugin's `IAuthenticationProvider` **delegates** to the default provider
for every non-rejected path — it must never swallow Jellyfin's own provider
chain, and must never log password material.

## Non-goals for M2

- Refresh-token lifecycle (we discard refresh tokens)
- Account deletion / unlink UI (M6)
- Presence data of any kind
- Implicit grant (Discord itself marks it prototype-only)
