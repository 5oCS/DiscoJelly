# Discord Application Setup (DiscoJelly SSO)

Operator guide for configuring the Discord side of DiscoJelly single sign-on.
Run through this once per Jellyfin deployment.

> **Clean-room note:** this guide and the SSO behavior contract were written
> from Discord's public OAuth2 documentation and observed *behavior* only —
> no code was taken from any reference implementation (see
> `docs/research/sso-behavior.md`).

## What you will create

| Discord asset | Used for | Stored where |
|---|---|---|
| Application **Client ID** | OAuth2 `client_id` | Plugin configuration (not secret) |
| Application **Client Secret** | Token exchange | DiscoJelly **SecretStore** (never config JSON, never logged) |
| **Bot token** | Role fetch (`GET /guilds/{id}/members/{id}`), gateway role events | DiscoJelly **SecretStore** |
| Redirect URI | Browser callback target | Registered on the application; displayed in plugin config |

## 1. Create the application

1. Open <https://discord.com/developers/applications> → **New Application**.
2. Note the **Client ID** (OAuth2 → General).

## 2. OAuth2 settings

1. **OAuth2 → General**: copy the **Client Secret** (you will paste it into the
   plugin config; treat it as a secret — rotate it if it ever leaks).
2. **OAuth2 → Redirects**: add exactly one URI:

   ```text
   https://<your-jellyfin-host>/DiscordAuth/Callback
   ```

   Example: `https://media.example.com/DiscordAuth/Callback`

   **The match is exact, string-for-string.** Protocol, host, port and path must
   equal the redirect URI DiscoJelly computes. There is no normalization —
   a mismatch is surfaced as a clear `redirect_mismatch` failure rather than a
   generic error. If users reach Jellyfin through more than one hostname,
   register each `https://<host>/DiscordAuth/Callback` as an additional redirect.

   **Rich Presence (M3)** uses a second redirect from the same application:
   register `https://<host>/DiscoJelly/api/presence/callback` exactly as shown
   on the config page → Rich Presence → *Presence redirect URI*. Its scope set
   is **`openid sdk.social_layer_presence`** (verified live by the M3.1 spike;
   see `docs/research/headless-sessions.md`).

3. Scopes requested by DiscoJelly: **`identify`**, **`email`**, **`guilds`**.
   No extra scopes need to be pre-approved for these three.

## 3. Bot

1. **Bot → Reset Token** → copy the **Bot Token** (stored in the SecretStore).
2. **Bot → Privileged Gateway Intents**:
   - ✅ **Server Members Intent** — required by role sync (M2.6) to receive
     `GUILD_MEMBER_UPDATE` events.
   - ❌ **Presence Intent** — deliberately **not** used. DiscoJelly never reads
     presence data; enabling it would request data the plugin does not need
     (and would fail Discord's privileged-intent verification for no reason).
3. Invite the bot to your server:
   - **OAuth2 → URL Generator** → scopes `bot` (+ `applications.commands` if
     you want slash commands discoverable in the server UI).
   - Bot permissions (minimum): **View Channels**. (`Manage Roles` is only
     needed if you later use Discord-side role assignment — DiscoJelly itself
     only *reads* roles.)
   - Open the generated URL and pick your server.
4. Keep the bot's role **above** every role it must read (Discord truncates
   member data below the bot's highest role in some cases).

## 4. Collect IDs

Enable Developer Mode (User Settings → Advanced → Developer Mode), then:

- **Server (guild) ID**: right-click the server → Copy Server ID.
- **Role IDs**: right-click each role → Copy Role ID.

These go into the plugin config (guild ID, role mappings).

## 5. Configure the plugin

Admin Dashboard → Plugins → DiscoJelly → Settings:

| Field | Source |
|---|---|
| **Enable SSO** (`SsoEnabled`) | **Toggle ON first** — the "Sign in with Discord" login button only appears while this is enabled |
| Discord Client ID | Application → OAuth2 |
| Discord Client Secret | Application → OAuth2 (SecretStore-backed; never echoed) |
| Bot Token | Bot tab (SecretStore-backed; never echoed) |
| SSO Guild ID | Server ID from step 4 |
| Role mappings | Role IDs from step 4 → admin flag / library selection |
| Sign-in policy | `LinkOnly` (default, safest) or `AutoCreate` |
| SSO-only for linked users | On = linked accounts cannot password-login |

The config page displays the **exact redirect URI** DiscoJelly will use, with a
copy button — paste that into the Discord application's Redirects list.

## 6. Verification checklist

- [ ] Enable SSO toggle on → "Sign in with Discord" appears on the login page
- [ ] Redirect URI registered and identical to the value shown in plugin config
- [ ] Bot token stored (status page shows the bot reachable when online)
- [ ] Server Members Intent enabled; Presence Intent left off
- [ ] Bot present in the target guild, above the mapped roles
- [ ] `identify`/`email`/`guilds` consent screen appears on first sign-in
- [ ] A linked account reaches the dashboard after consent (see `#26`)
- [ ] An unlinked account under `LinkOnly` sees the friendly "ask an admin"
      page, not a stack trace

## Troubleshooting

| Symptom | Likely cause |
|---|---|
| `redirect_mismatch` failure page | Redirect URI string differs (scheme/host/port/path, trailing slash, proxy prefix) |
| `state_mismatch` / `state_expired` failure page | Stale bookmarked callback link, or clock/cleanup between two tabs — retry from the login page |
| Token exchange fails (`invalid_grant`) | Authorization code reused, or `redirect_uri` in the exchange differs from the authorize request |
| Role sync shows no roles | Bot not in guild, wrong guild ID, or Server Members Intent off |
| Sign-in button missing | SSO disabled in plugin config, or response was compressed (see `docs/architecture.md` injection notes) |

## Security notes

- Client Secret and Bot Token live **only** in the AES-256-GCM SecretStore;
  neither ever appears in config JSON, API responses, or logs.
- Use HTTPS for Jellyfin in production — the state cookie is `Secure`.
- Rotate either secret from the Discord application page at any time; re-enter
  it in the plugin config afterwards.
