/**
 * DiscoJelly configuration page controller.
 *
 * Loaded as an ES module by the dashboard viewContainer via
 * data-controller="__plugin/DiscoJelly.js" on the page div. The default
 * export receives the page element; wire load/save against `view`, not
 * document, because the dashboard keeps views cached between navigations.
 *
 * Issue #21: token set/clear and gateway status talk to the admin-only
 * /DiscoJelly/api/bot endpoints; the token value is write-only and never
 * rendered back into the page.
 */
// validateAchievements.js is served as its own plugin page (only registered
// pages are exposed under /web/), so a plain relative import 404s and the
// whole module graph fails. Resolve the helper through the same route this
// controller was fetched from — derived from import.meta.url so it stays
// correct behind a reverse-proxy base path.
//
// Load it LAZILY, never with top-level await: the dashboard's viewContainer
// resolves its controllerFactory promise from window.$importModule$<rand> in
// the injected script's `load` handler, which fires BEFORE a module graph
// containing TLA finishes evaluating. With TLA the factory arrived as
// undefined and the dashboard silently skipped this controller — no save,
// no gateway test, no errors in the console.
let validatorPromise = null;
function loadValidator() {
    if (!validatorPromise) {
        const url = new URL(import.meta.url);
        url.search = 'name=DiscoJelly.validate.js';
        validatorPromise = import(url).then(function (m) {
            return m.validateCustomAchievements;
        });
    }
    return validatorPromise;
}

export default function (view) {
    // Must match Plugin.Id in Plugin.cs.
    const pluginId = '08c29809-f890-463d-8f6b-bcfc6a8216b3';

    // Feature toggles rendered on this page. Keep in sync with
    // Configuration/PluginConfiguration.cs.
    const toggles = [
        'SsoEnabled',
        'PresenceEnabled',
        'MusicEnabled',
        'MusicAutoPlay',
        'MusicAttributeToUser',
        'MusicScrobbleEnabled',
        'GamificationEnabled',
        'AccountsEnabled',
        'GrantAllLibraries'
    ];

    // ---- Issue #101: library pickers (checkboxes, not GUID textareas) ----
    // libraryList: [{id, name}] once loaded; null = not loaded yet.
    // libraryLoadFailed: fall back to raw GUID inputs when the library
    // listing endpoint is unavailable.
    var libraryList = null;
    var libraryLoadFailed = false;
    var defaultLibraryState = [];   // library ids selected for defaults
    var roleLibraryRows = [];       // [{RoleId: string, LibraryIds: string[]}]

    // ------------------------------------------------------------------
    // Admin bot API (issue #21). Auth uses the same MediaBrowser scheme the
    // dashboard itself sends; the endpoints require administrator rights.
    // ------------------------------------------------------------------
    function botApi(path, options = {}) {
        const headers = {
            'Accept': 'application/json',
            'Authorization': 'MediaBrowser Token="' + ApiClient.accessToken() +
                '", Client="DiscoJelly", Device="DiscoJellyConfigPage", ' +
                'DeviceId="discojelly-config", Version="1.0.0"'
        };
        if (options.body !== undefined) {
            headers['Content-Type'] = 'application/json';
        }
        return fetch(ApiClient.getUrl('DiscoJelly/api/bot' + path), {
            method: options.method || 'GET',
            headers: headers,
            body: options.body !== undefined ? JSON.stringify(options.body) : undefined
        }).then(function (response) {
            if (!response.ok) {
                throw new Error('HTTP ' + response.status);
            }
            return response.json();
        });
    }

    // ------------------------------------------------------------------
    // Library picker (issue #101): checkboxes sourced from
    // GET /Library/VirtualFolders instead of hand-typed GUIDs, plus the
    // admin linked-accounts table.
    // ------------------------------------------------------------------
    function loadLibraryList() {
        if (libraryList) {
            return Promise.resolve(libraryList);
        }
        return ssoApi('Library/VirtualFolders').then(function (folders) {
            libraryList = [];
            (folders || []).forEach(function (folder) {
                const id = String(folder.ItemId || folder.Id || '');
                if (id) {
                    libraryList.push({ id: id, name: folder.Name || '(unnamed)' });
                }
            });
            libraryLoadFailed = false;
            return libraryList;
        }).catch(function (err) {
            // The page must stay usable without the listing endpoint:
            // fall back to raw GUID inputs (the pre-#101 behaviour).
            libraryLoadFailed = true;
            console.error('[DiscoJelly] library listing failed', err);
            setLibraryFeedback(
                'Could not list libraries — enter GUIDs manually (' + err.message + ').',
                true);
            return null;
        });
    }

    function setLibraryFeedback(message, isError) {
        const el = view.querySelector('#LibraryMapFeedback');
        if (!el) {
            return;
        }
        el.textContent = message || '';
        el.style.color = isError ? '#c62828' : '';
        el.style.display = message ? '' : 'none';
    }

    // Config may reference libraries that no longer exist; show them as
    // "Unknown library …last4" instead of silently dropping the grant.
    function withUnknownLibs(ids) {
        const list = (libraryList || []).slice();
        (ids || []).forEach(function (id) {
            if (!list.some(function (l) { return l.id === id; })) {
                list.push({ id: id, name: 'Unknown library …' + String(id).slice(-4) });
            }
        });
        return list;
    }

    function setMembership(list, id, present) {
        const idx = list.indexOf(id);
        if (present && idx === -1) {
            list.push(id);
        } else if (!present && idx !== -1) {
            list.splice(idx, 1);
        }
    }

    function makeLibraryCheckbox(lib, checked, onChange) {
        const label = document.createElement('label');
        label.className = 'emby-checkbox-label';
        label.style.display = 'block';
        const input = document.createElement('input');
        input.type = 'checkbox';
        input.id = 'dj-lib-' + String(lib.id);
        input.dataset.libId = String(lib.id);
        input.setAttribute('is', 'emby-checkbox');
        input.checked = !!checked;
        const span = document.createElement('span');
        span.textContent = lib.name;
        input.addEventListener('change', function (e) {
            onChange(e.target.checked);
        });
        label.appendChild(input);
        label.appendChild(span);
        return label;
    }

    function makeRawLibraryInput(ids, commit) {
        const input = document.createElement('input');
        input.type = 'text';
        input.className = 'emby-input';
        input.style.width = '100%';
        input.placeholder = 'libraryGuid, libraryGuid';
        input.value = (ids || []).join(', ');
        input.addEventListener('change', function (e) {
            commit(parseAllowlist(e.target.value));
        });
        return input;
    }

    function renderDefaultLibraries() {
        const host = view.querySelector('#DefaultLibraryLibraries');
        if (!host) {
            return;
        }
        host.innerHTML = '';
        if (libraryLoadFailed) {
            host.appendChild(makeRawLibraryInput(defaultLibraryState, function (ids) {
                defaultLibraryState = ids;
            }));
            return;
        }
        withUnknownLibs(defaultLibraryState).forEach(function (lib) {
            host.appendChild(makeLibraryCheckbox(
                lib, defaultLibraryState.indexOf(lib.id) !== -1, function (checked) {
                    setMembership(defaultLibraryState, lib.id, checked);
                }));
        });
    }

    function renderRoleLibraryBoxes(host, row) {
        host.innerHTML = '';
        if (libraryLoadFailed) {
            host.appendChild(makeRawLibraryInput(row.LibraryIds, function (ids) {
                row.LibraryIds = ids;
            }));
            return;
        }
        withUnknownLibs(row.LibraryIds).forEach(function (lib) {
            host.appendChild(makeLibraryCheckbox(
                lib, row.LibraryIds.indexOf(lib.id) !== -1, function (checked) {
                    setMembership(row.LibraryIds, lib.id, checked);
                }));
        });
    }

    function renderRoleRows() {
        const host = view.querySelector('#RoleLibraryMapRows');
        if (!host) {
            return;
        }
        host.innerHTML = '';
        roleLibraryRows.forEach(function (row, idx) {
            const box = document.createElement('div');
            box.style.border = '1px solid rgba(128,128,128,0.4)';
            box.style.borderRadius = '4px';
            box.style.padding = '0.5em';
            box.style.marginBottom = '0.5em';

            const head = document.createElement('div');
            head.style.display = 'flex';
            head.style.gap = '0.6em';
            head.style.alignItems = 'center';

            const roleInput = document.createElement('input');
            roleInput.type = 'text';
            roleInput.className = 'emby-input';
            roleInput.placeholder = 'Discord role ID (snowflake)';
            roleInput.value = row.RoleId || '';
            roleInput.style.flex = '1';
            roleInput.addEventListener('input', function (e) {
                row.RoleId = e.target.value;
            });

            const removeBtn = document.createElement('button');
            removeBtn.type = 'button';
            removeBtn.setAttribute('is', 'emby-button');
            removeBtn.className = 'raised emby-button';
            removeBtn.innerHTML = '<span>Remove</span>';
            removeBtn.addEventListener('click', function () {
                roleLibraryRows.splice(idx, 1);
                renderRoleRows();
            });

            head.appendChild(roleInput);
            head.appendChild(removeBtn);
            box.appendChild(head);

            const libs = document.createElement('div');
            libs.style.marginTop = '0.4em';
            renderRoleLibraryBoxes(libs, row);
            box.appendChild(libs);

            host.appendChild(box);
        });
    }

    function onAddRoleRow() {
        roleLibraryRows.push({ RoleId: '', LibraryIds: [] });
        renderRoleRows();
    }

    function collectDefaultLibraries() {
        if (libraryLoadFailed) {
            // Read the rendered raw input directly so a change committed by
            // clicking Save (no blur yet) is not lost.
            const input = view.querySelector('#DefaultLibraryLibraries input');
            return parseAllowlist(input ? input.value : '');
        }
        return defaultLibraryState.slice();
    }

    function collectRoleLibraryMap() {
        if (libraryLoadFailed) {
            const map = [];
            view.querySelectorAll('#RoleLibraryMapRows > div').forEach(function (box) {
                const inputs = box.querySelectorAll('input');
                if (inputs.length >= 2) {
                    map.push({
                        RoleId: inputs[0].value.trim(),
                        LibraryIds: parseAllowlist(inputs[1].value)
                    });
                }
            });
            return map.filter(function (e) { return e.RoleId || e.LibraryIds.length; });
        }
        const map = [];
        roleLibraryRows.forEach(function (row) {
            const roleId = String(row.RoleId || '').trim();
            if (!roleId && !row.LibraryIds.length) {
                return;
            }
            if (!roleId) {
                throw new Error('Every role mapping needs a Discord role ID.');
            }
            if (!/^[0-9]+$/.test(roleId)) {
                throw new Error(
                    'Discord role IDs are numeric (snowflake digits only): ' + roleId);
            }
            map.push({ RoleId: roleId, LibraryIds: row.LibraryIds.slice() });
        });
        return map;
    }

    // ---- Linked accounts (issue #101 #2) ------------------------------

    function setLinkAdminFeedback(message, isError) {
        const el = view.querySelector('#SsoLinkAdminFeedback');
        if (el) {
            el.textContent = message || '';
            el.style.color = isError ? '#c62828' : '#2e7d32';
        }
    }

    function loadLinkedAccounts() {
        const host = view.querySelector('#SsoLinksList');
        if (!host) {
            return Promise.resolve();
        }
        host.innerHTML = '<div class="fieldDescription">Loading…</div>';
        return ssoApi('DiscoJelly/api/sso/Links').then(function (rows) {
            host.innerHTML = '';
            if (!rows || !rows.length) {
                host.innerHTML = '<div class="fieldDescription">No accounts linked yet.</div>';
            }
            (rows || []).forEach(function (row) {
                const line = document.createElement('div');
                line.style.display = 'flex';
                line.style.gap = '0.6em';
                line.style.alignItems = 'center';
                line.style.padding = '0.35em 0';
                line.style.borderBottom = '1px solid rgba(128,128,128,0.3)';

                const name = document.createElement('span');
                name.style.flex = '1';
                name.textContent = row.JellyfinUsername || row.JellyfinUserId;

                const did = document.createElement('span');
                did.style.flex = '1';
                did.style.opacity = '0.75';
                did.textContent = row.DiscordId +
                    (row.DiscordUsername ? ' (' + row.DiscordUsername + ')' : '');

                const when = document.createElement('span');
                when.style.opacity = '0.6';
                when.style.fontSize = '0.9em';
                when.textContent = String(row.LinkedAt || '').substring(0, 10);

                const unlink = document.createElement('button');
                unlink.type = 'button';
                unlink.setAttribute('is', 'emby-button');
                unlink.className = 'raised emby-button';
                unlink.innerHTML = '<span>Unlink</span>';
                unlink.addEventListener('click', function () {
                    if (!window.confirm('Unlink ' +
                            (row.JellyfinUsername || 'this user') + ' from Discord?')) {
                        return;
                    }
                    ssoApi('DiscoJelly/api/sso/Links/' + row.JellyfinUserId,
                        { method: 'DELETE' })
                        .then(function () {
                            setLinkAdminFeedback('Unlinked.');
                            loadLinkedAccounts();
                        })
                        .catch(function (err) {
                            setLinkAdminFeedback('Unlink failed: ' + err.message, true);
                        });
                });

                line.appendChild(name);
                line.appendChild(did);
                line.appendChild(when);
                line.appendChild(unlink);
                host.appendChild(line);
            });

            // Refresh the user dropdown: only users not already linked.
            return ssoApi('Users').then(function (users) {
                const sel = view.querySelector('#SsoLinkUserSelect');
                if (!sel) {
                    return;
                }
                const linked = {};
                (rows || []).forEach(function (row) {
                    linked[String(row.JellyfinUserId).toLowerCase()] = true;
                });
                sel.innerHTML = '';
                (users || []).forEach(function (user) {
                    if (linked[String(user.Id).toLowerCase()]) {
                        return;
                    }
                    const opt = document.createElement('option');
                    opt.value = user.Id;
                    opt.textContent = user.Name || user.Id;
                    sel.appendChild(opt);
                });
                if (!sel.options.length) {
                    const none = document.createElement('option');
                    none.value = '';
                    none.textContent = '(every user is linked)';
                    sel.appendChild(none);
                }
            });
        }).catch(function (err) {
            host.innerHTML = '<div class="fieldDescription" style="color:#c62828;">' +
                'Failed to load links: ' + err.message + '</div>';
        });
    }

    function onAdminLinkAccount() {
        const sel = view.querySelector('#SsoLinkUserSelect');
        const idInput = view.querySelector('#SsoLinkDiscordId');
        const discordId = (idInput.value || '').trim();
        if (!sel || !sel.value) {
            setLinkAdminFeedback('No unlinked Jellyfin user to bind.', true);
            return;
        }
        if (!/^[0-9]{17,20}$/.test(discordId)) {
            setLinkAdminFeedback('Enter a Discord user ID (17–20 digits).', true);
            return;
        }
        ssoApi('DiscoJelly/api/sso/Links', {
            method: 'POST',
            body: {
                JellyfinUserId: sel.value,
                DiscordId: discordId,
                DiscordUsername: null
            }
        }).then(function () {
            idInput.value = '';
            setLinkAdminFeedback('Linked ✓');
            loadLinkedAccounts();
        }).catch(function (err) {
            setLinkAdminFeedback('Link failed: ' + err.message, true);
        });
    }

    // ------------------------------------------------------------------
    // Config load/save
    // ------------------------------------------------------------------
    function applyConfig(config) {
        view.querySelector('#ApplicationId').value = config.ApplicationId || '';
        view.querySelector('#BotTokenConfigured').checked = !!config.BotTokenConfigured;

        const allowlist = Array.isArray(config.GuildAllowlist) ? config.GuildAllowlist : [];
        view.querySelector('#GuildAllowlist').value = allowlist.join('\n');

        // Enum may arrive as number (default STJ) or string (if a string
        // enum converter is registered) — accept both.
        const scope = config.CommandScope;
        view.querySelector('#CommandScope').value =
            (scope === 'Global' || scope === 1) ? '1' : '0';

        for (const key of toggles) {
            const el = view.querySelector('#' + key);
            if (el) {
                el.checked = !!config[key];
            }
        }

        // --- SSO (issue #30) ---
        view.querySelector('#SsoOnlyForLinked').checked = !!config.SsoOnlyForLinked;
        view.querySelector('#SsoUserPolicy').value =
            (config.SsoUserPolicy === 'AutoCreate' || config.SsoUserPolicy === 1) ? '1' : '0';
        view.querySelector('#SsoGuildId').value = config.SsoGuildId || '';
        view.querySelector('#RoleAdminIds').value =
            (config.RoleAdminIds || []).join('\n');
        defaultLibraryState = (config.DefaultLibraryIds || []).slice();
        roleLibraryRows = (Array.isArray(config.RoleLibraryMap) ? config.RoleLibraryMap : [])
            .map(function (entry) {
                return {
                    RoleId: String(entry.RoleId || ''),
                    LibraryIds: (entry.LibraryIds || []).slice()
                };
            });
        loadLibraryList().then(function () {
            setLibraryFeedback('');
            renderDefaultLibraries();
            renderRoleRows();
        });
        view.querySelector('#RevokeOnRoleLoss').checked = !!config.RevokeOnRoleLoss;
        view.querySelector('#RoleSyncIntervalMinutes').value =
            config.RoleSyncIntervalMinutes || 15;
        view.querySelector('#SsoClientSecretConfigured').checked =
            !!config.SsoClientSecretConfigured;

        // --- Presence (issue #38) ---
        view.querySelector('#PresencePublicUrl').value = config.PresencePublicUrl || '';
        view.querySelector('#PresenceFallbackImage').value = config.PresenceFallbackImage || '';
        view.querySelector('#PresenceRedirectUri').value = config.PresenceRedirectUri || '';
        view.querySelector('#HideWhilePaused').value =
            config.HideWhilePaused === false ? '0' : '1';
        const delay = config.PresenceClearDelaySeconds;
        view.querySelector('#PresenceClearDelaySeconds').value =
            (typeof delay === 'number' && delay >= 0 && delay <= 3600) ? delay : 30;
        view.querySelector('#PresencePrivateTags').value =
            (config.PresencePrivateTags || []).join(', ');
        const kinds = Array.isArray(config.PresenceKinds)
            ? config.PresenceKinds : ['Movie', 'Episode', 'Song'];
        view.querySelector('#PresenceKindMovie').checked = kinds.indexOf('Movie') >= 0;
        view.querySelector('#PresenceKindEpisode').checked = kinds.indexOf('Episode') >= 0;
        view.querySelector('#PresenceKindSong').checked = kinds.indexOf('Song') >= 0;
        view.querySelector('#PresenceOptOutUserIds').value =
            (config.PresenceOptOutUserIds || []).join('\n');

        // --- Music ---
        view.querySelector('#MusicDjRole').value = config.MusicDjRole || '';
        view.querySelector('#MusicDefaultVolume').value =
            (typeof config.MusicDefaultVolume === 'number') ? config.MusicDefaultVolume : 100;
        view.querySelector('#VoiceIdleSeconds').value =
            (typeof config.VoiceIdleSeconds === 'number') ? config.VoiceIdleSeconds : 300;
        view.querySelector('#FfmpegOverridePath').value = config.FfmpegOverridePath || '';
        view.querySelector('#MusicScrobbleUnlinked').value =
            config.MusicScrobbleUnlinked === 'service' ? 'service' : 'skip';
        view.querySelector('#MusicScrobbleServiceUser').value =
            config.MusicScrobbleServiceUser || '';
        view.querySelector('#MusicBridgeGuildId').value =
            config.MusicBridgeGuildId ? String(config.MusicBridgeGuildId) : '';

        // --- Gamification (issue #53) ---
        view.querySelector('#GamificationRetentionMonths').value =
            (typeof config.GamificationRetentionMonths === 'number')
                ? config.GamificationRetentionMonths : 12;
        view.querySelector('#AnnouncementMode').value = config.AnnouncementMode || 'dm';
        view.querySelector('#AnnouncementChannelId').value = config.AnnouncementChannelId || '';
        view.querySelector('#DefaultLeaderboardMetric').value = config.DefaultLeaderboardMetric || 'watch';
        view.querySelector('#LeaderboardEphemeral').checked = !!config.LeaderboardEphemeral;
        view.querySelector('#CustomAchievementsJson').value = config.CustomAchievementsJson || '';
        view.querySelector('#CustomAchievementsError').style.display = 'none';
    }

    function parseAllowlist(text) {
        return String(text || '')
            .split(/[\r\n,]+/)
            .map(function (line) { return line.trim(); })
            .filter(function (line) { return line.length > 0; });
    }

    // Mirror of PluginConfiguration.Validate for the public URL gate: the
    // server rejects loopback values too, but the page must fail fast with a
    // readable message instead of a generic save error.
    function isValidPublicHttpUrl(value) {
        let url;
        try {
            url = new URL(value);
        } catch (e) {
            return false;
        }
        if (url.protocol !== 'http:' && url.protocol !== 'https:') {
            return false;
        }
        const host = url.hostname.toLowerCase();
        return host !== 'localhost' &&
            host !== '127.0.0.1' &&
            host !== '::1' &&
            host !== '[::1]' &&
            host !== '0.0.0.0';
    }

    async function collectConfig(config) {
        const validateCustomAchievements = await loadValidator();
        config.ApplicationId = view.querySelector('#ApplicationId').value.trim();
        config.GuildAllowlist = parseAllowlist(view.querySelector('#GuildAllowlist').value);
        // Send as a number; strings are also accepted server-side.
        config.CommandScope = view.querySelector('#CommandScope').value === '1' ? 1 : 0;
        for (const key of toggles) {
            const el = view.querySelector('#' + key);
            if (el) {
                config[key] = el.checked;
            }
        }

        // --- SSO (issue #30) ---
        config.SsoOnlyForLinked = view.querySelector('#SsoOnlyForLinked').checked;
        config.SsoUserPolicy = view.querySelector('#SsoUserPolicy').value === '1' ? 1 : 0;
        config.SsoGuildId = view.querySelector('#SsoGuildId').value.trim();
        config.RoleAdminIds = parseAllowlist(view.querySelector('#RoleAdminIds').value);
        config.RoleLibraryMap = collectRoleLibraryMap();
        config.DefaultLibraryIds = collectDefaultLibraries();
        config.RevokeOnRoleLoss = view.querySelector('#RevokeOnRoleLoss').checked;
        const interval = parseInt(view.querySelector('#RoleSyncIntervalMinutes').value, 10);
        config.RoleSyncIntervalMinutes = (isNaN(interval) || interval < 1) ? 15 : interval;

        // --- Presence (issue #38) ---
        const publicUrl = view.querySelector('#PresencePublicUrl').value.trim();
        if (publicUrl && !isValidPublicHttpUrl(publicUrl)) {
            throw new Error(
                'Public server URL must be an absolute non-loopback http(s) address — ' +
                'Discord cannot fetch artwork from localhost.');
        }
        const presenceRedirect = view.querySelector('#PresenceRedirectUri').value.trim();
        if (presenceRedirect && !isValidPublicHttpUrl(presenceRedirect)) {
            throw new Error('Presence redirect URI must be an absolute non-loopback http(s) URL.');
        }
        const fallbackImage = view.querySelector('#PresenceFallbackImage').value.trim();
        if (fallbackImage && !isValidPublicHttpUrl(fallbackImage)) {
            throw new Error('Fallback image must be an absolute http(s) URL.');
        }
        config.PresencePublicUrl = publicUrl;
        config.PresenceRedirectUri = presenceRedirect;
        config.PresenceFallbackImage = fallbackImage;
        config.HideWhilePaused = view.querySelector('#HideWhilePaused').value === '1';
        const clearDelay = parseInt(
            view.querySelector('#PresenceClearDelaySeconds').value, 10);
        config.PresenceClearDelaySeconds =
            (isNaN(clearDelay) || clearDelay < 0 || clearDelay > 3600) ? 30 : clearDelay;
        const presenceKinds = [];
        if (view.querySelector('#PresenceKindMovie').checked) { presenceKinds.push('Movie'); }
        if (view.querySelector('#PresenceKindEpisode').checked) { presenceKinds.push('Episode'); }
        if (view.querySelector('#PresenceKindSong').checked) { presenceKinds.push('Song'); }
        config.PresenceKinds = presenceKinds;
        config.PresencePrivateTags = String(
            view.querySelector('#PresencePrivateTags').value || '')
            .split(/[\s,]+/)
            .map(function (t) { return t.trim(); })
            .filter(function (t) { return t.length > 0; });
        config.PresenceOptOutUserIds = parseAllowlist(
            view.querySelector('#PresenceOptOutUserIds').value)
            .filter(function (id) {
                return /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(id);
            });

        // --- Music ---
        config.MusicDjRole = String(view.querySelector('#MusicDjRole').value || '').trim();
        const musicVolume = parseInt(view.querySelector('#MusicDefaultVolume').value, 10);
        config.MusicDefaultVolume =
            (isNaN(musicVolume) || musicVolume < 0 || musicVolume > 100) ? 100 : musicVolume;
        const idleSeconds = parseInt(view.querySelector('#VoiceIdleSeconds').value, 10);
        config.VoiceIdleSeconds =
            (isNaN(idleSeconds) || idleSeconds < 30 || idleSeconds > 86400) ? 300 : idleSeconds;
        config.FfmpegOverridePath =
            String(view.querySelector('#FfmpegOverridePath').value || '').trim();
        config.MusicScrobbleUnlinked =
            view.querySelector('#MusicScrobbleUnlinked').value === 'service' ? 'service' : 'skip';
        config.MusicScrobbleServiceUser =
            String(view.querySelector('#MusicScrobbleServiceUser').value || '').trim();
        const bridgeGuild = String(
            view.querySelector('#MusicBridgeGuildId').value || '').trim();
        if (bridgeGuild && !/^[0-9]+$/.test(bridgeGuild)) {
            throw new Error('Bridge guild id must be numeric (Discord snowflake digits only).');
        }
        // Keep as STRING: 19-digit snowflakes exceed Number.MAX_SAFE_INTEGER
        // (the server accepts numeric strings for ulong).
        config.MusicBridgeGuildId = bridgeGuild || 0;

        // --- Gamification (issue #53) ---
        const retentionMonths = parseInt(
            view.querySelector('#GamificationRetentionMonths').value, 10);
        config.GamificationRetentionMonths =
            (isNaN(retentionMonths) || retentionMonths < 1 || retentionMonths > 120)
                ? 12 : retentionMonths;
        const announceMode = view.querySelector('#AnnouncementMode').value;
        config.AnnouncementMode =
            ['dm', 'channel', 'log', 'disabled'].includes(announceMode) ? announceMode : 'dm';
        const announceChannel = String(
            view.querySelector('#AnnouncementChannelId').value || '').trim();
        if (announceChannel && !/^[0-9]+$/.test(announceChannel)) {
            throw new Error('Announcement channel id must be numeric (Discord snowflake digits only).');
        }
        config.AnnouncementChannelId = announceChannel; // STRING — never a number
        const defaultMetric = view.querySelector('#DefaultLeaderboardMetric').value;
        config.DefaultLeaderboardMetric =
            ['watch', 'movies', 'episodes', 'series'].includes(defaultMetric)
                ? defaultMetric : 'watch';
        config.LeaderboardEphemeral = !!view.querySelector('#LeaderboardEphemeral').checked;
        const customAchievements = String(
            view.querySelector('#CustomAchievementsJson').value || '').trim();
        // Validation writes the inline error AND throws, so an invalid
        // payload is never posted (issue #53).
        const achievementsError = validateCustomAchievements(customAchievements);
        view.querySelector('#CustomAchievementsError').textContent = achievementsError || '';
        view.querySelector('#CustomAchievementsError').style.display =
            achievementsError ? 'block' : 'none';
        if (achievementsError) {
            throw new Error(achievementsError);
        }
        config.CustomAchievementsJson = customAchievements;

        // BotTokenConfigured / SsoClientSecretConfigured are owned by the
        // SecretStore — never written from this page.
        return config;
    }

    // ------------------------------------------------------------------
    // Gateway status + token controls (issue #21)
    // ------------------------------------------------------------------
    function setBadge(state) {
        const badge = view.querySelector('#BotStatusBadge');
        const colors = {
            'Connected': '#2e7d32',
            'Connecting': '#ef6c00',
            'Reconnecting': '#ef6c00',
            'Stopped': '#c62828'
        };
        badge.textContent = String(state || 'unknown').toLowerCase();
        badge.style.background = colors[state] || '#555';
    }

    function renderStatus(status) {
        setBadge(status.State);
        view.querySelector('#BotStatusDetail').textContent =
            'state: ' + status.State +
            ' · latency: ' + status.LatencyMs + ' ms' +
            ' · guilds: ' + status.GuildCount +
            ' · commands: ' + status.RegisteredCommands;
    }

    function renderStatusError(message) {
        setBadge('Stopped');
        view.querySelector('#BotStatusDetail').textContent = message;
    }

    function loadStatus() {
        return botApi('/status').then(renderStatus).catch(function (err) {
            renderStatusError('Status unavailable (' + err.message + ')');
        });
    }

    function loadTokenFlag() {
        return botApi('/token').then(function (result) {
            view.querySelector('#BotTokenConfigured').checked = !!result.Configured;
        }).catch(function () {
            // Flag stays as loaded from plugin configuration.
        });
    }

    function setTokenFeedback(text, ok) {
        const el = view.querySelector('#BotTokenFeedback');
        el.textContent = text;
        el.style.color = ok ? '#2e7d32' : '#c62828';
    }

    function onSetToken() {
        const input = view.querySelector('#BotTokenInput');
        const value = input.value.trim();
        if (!value) {
            setTokenFeedback('Enter a token first.', false);
            return;
        }
        setTokenFeedback('Storing…', true);
        botApi('/token', { method: 'POST', body: { Value: value } }).then(function (result) {
            input.value = '';
            view.querySelector('#BotTokenConfigured').checked = !!result.Configured;
            setTokenFeedback('Token stored (encrypted). Gateway restarting…', true);
            return loadStatus();
        }).catch(function (err) {
            setTokenFeedback('Failed to store token (' + err.message + ')', false);
        });
    }

    function onClearToken() {
        setTokenFeedback('Clearing…', true);
        botApi('/token', { method: 'DELETE' }).then(function (result) {
            view.querySelector('#BotTokenInput').value = '';
            view.querySelector('#BotTokenConfigured').checked = !!result.Configured;
            setTokenFeedback('Token cleared; gateway stopped.', true);
            return loadStatus();
        }).catch(function (err) {
            setTokenFeedback('Failed to clear token (' + err.message + ')', false);
        });
    }

    function onTestConnection() {
        const button = view.querySelector('#BotTestConnection');
        const label = view.querySelector('#BotTestConnectionLabel');
        button.disabled = true;
        label.textContent = 'Testing…';
        // Color-coded result: green = connected, amber = connecting/
        // reconnecting, red = stopped (with detail in the status line).
        botApi('/status').then(function (status) {
            renderStatus(status);
            if (status.State === 'Connected') {
                setTokenFeedback('✓ Gateway reachable — bot is online.', true);
            } else if (status.State === 'Stopped') {
                setTokenFeedback('✗ Gateway not connected — check the bot token.', false);
            } else {
                setTokenFeedback('… Gateway is ' + status.State.toLowerCase() + '.', true);
            }
        }).catch(function (err) {
            renderStatusError('Status unavailable (' + err.message + ')');
            setTokenFeedback('✗ Could not reach the bot API.', false);
        }).finally(function () {
            button.disabled = false;
            label.textContent = 'Test Connection';
        });
    }

    // ------------------------------------------------------------------
    // SSO admin API + controls (issue #30)
    // ------------------------------------------------------------------
    function ssoApi(path, options = {}) {
        const headers = {
            'Accept': 'application/json',
            'Authorization': 'MediaBrowser Token="' + ApiClient.accessToken() +
                '", Client="DiscoJelly", Device="DiscoJellyConfigPage", ' +
                'DeviceId="discojelly-config", Version="1.0.0"'
        };
        if (options.body !== undefined) {
            headers['Content-Type'] = 'application/json';
        }
        return fetch(ApiClient.getUrl(path), {
            method: options.method || 'GET',
            headers: headers,
            body: options.body !== undefined ? JSON.stringify(options.body) : undefined
        }).then(function (response) {
            if (!response.ok) {
                // Surface the server's error text (e.g. link conflicts)
                // instead of a bare status code.
                return response.text().then(function (text) {
                    let detail = '';
                    try {
                        const body = JSON.parse(text);
                        const message = body && (body.error || body.Error);
                        if (message) {
                            detail = ': ' + message;
                        }
                    } catch (e) {
                        // Non-JSON error body — status only.
                    }
                    throw new Error('HTTP ' + response.status + detail);
                });
            }
            const type = response.headers.get('content-type') || '';
            return type.indexOf('json') >= 0 ? response.json() : response.text();
        });
    }

    function setSecretFeedback(text, ok) {
        const el = view.querySelector('#SsoSecretFeedback');
        el.textContent = text;
        el.style.color = ok ? '#2e7d32' : '#c62828';
    }

    function loadSsoStatus() {
        return ssoApi('DiscoJelly/api/sso/Status').then(function (status) {
            view.querySelector('#SsoRedirectUri').value = status.RedirectUri || '';
            view.querySelector('#SsoClientSecretConfigured').checked = !!status.ClientSecretConfigured;
        }).catch(function () {
            view.querySelector('#SsoRedirectUri').value =
                ApiClient.getUrl('DiscordAuth/Callback').replace(/\/web\/?$/, '/DiscordAuth/Callback');
        });
    }

    function onSetSsoSecret() {
        const input = view.querySelector('#SsoClientSecretInput');
        const value = input.value.trim();
        if (!value) {
            setSecretFeedback('Enter the client secret first.', false);
            return;
        }
        setSecretFeedback('Storing…', true);
        ssoApi('DiscoJelly/api/sso/Secret', { method: 'POST', body: { Value: value } })
            .then(function () {
                input.value = '';
                view.querySelector('#SsoClientSecretConfigured').checked = true;
                setSecretFeedback('Secret stored (encrypted).', true);
            })
            .catch(function (err) {
                setSecretFeedback('Failed to store secret (' + err.message + ')', false);
            });
    }

    function onClearSsoSecret() {
        setSecretFeedback('Clearing…', true);
        ssoApi('DiscoJelly/api/sso/Secret', { method: 'DELETE' })
            .then(function () {
                view.querySelector('#SsoClientSecretInput').value = '';
                view.querySelector('#SsoClientSecretConfigured').checked = false;
                setSecretFeedback('Secret cleared.', true);
            })
            .catch(function (err) {
                setSecretFeedback('Failed to clear secret (' + err.message + ')', false);
            });
    }

    function onCopyRedirect() {
        const input = view.querySelector('#SsoRedirectUri');
        input.select();
        input.setSelectionRange(0, 99999);
        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(input.value).catch(function () {
                document.execCommand('copy');
            });
        } else {
            document.execCommand('copy');
        }
        setSecretFeedback('Redirect URI copied.', true);
    }

    function onSsoHealth() {
        const button = view.querySelector('#SsoHealthCheck');
        const label = view.querySelector('#SsoHealthLabel');
        const result = view.querySelector('#SsoHealthResult');
        button.disabled = true;
        label.textContent = 'Checking…';
        ssoApi('DiscoJelly/api/sso/Health').then(function (health) {
            const parts = [];
            parts.push(health.Configured ? '✓ configured' : '✗ ' + (health.Error || 'not configured'));
            if (health.BotPingOk === true) {
                parts.push('✓ bot token live');
            } else if (health.BotPingOk === false) {
                parts.push('✗ bot: ' + (health.BotPingError || 'rejected'));
            }
            if (health.BotInGuild === true) {
                parts.push('✓ bot in guild');
            } else if (health.BotInGuild === false) {
                parts.push('✗ bot not in guild');
            }
            result.textContent = parts.join(' · ');
            result.style.color = health.Configured && health.BotPingOk !== false ? '#2e7d32' : '#c62828';
        }).catch(function (err) {
            result.textContent = 'Health check failed (' + err.message + ')';
            result.style.color = '#c62828';
        }).finally(function () {
            button.disabled = false;
            label.textContent = 'Check SSO Health';
        });
    }

    function onSsoLink() {
        const input = view.querySelector('#SsoLinkCode');
        const feedback = view.querySelector('#SsoLinkFeedback');
        const code = input.value.trim();
        if (!/^\d{6}$/.test(code)) {
            feedback.textContent = 'Enter the 6-digit code from Discord.';
            feedback.style.color = '#c62828';
            return;
        }
        feedback.textContent = 'Linking…';
        feedback.style.color = '#2e7d32';
        ssoApi('DiscordAuth/Link', { method: 'POST', body: { Code: code } })
            .then(function (result) {
                input.value = '';
                feedback.textContent = '✓ Linked to Discord account "' + result.DiscordUsername + '".';
                feedback.style.color = '#2e7d32';
            })
            .catch(function (err) {
                feedback.textContent = 'Link failed (' + err.message + '). Codes expire after 5 minutes.';
                feedback.style.color = '#c62828';
            });
    }

    // ------------------------------------------------------------------
    // Presence status + controls (issue #38)
    // ------------------------------------------------------------------
    function loadPresenceStatus() {
        const line = view.querySelector('#PresenceStatusLine');
        ssoApi('DiscoJelly/api/presence/Status').then(function (status) {
            const parts = [];
            parts.push(status.Enabled ? 'presence enabled' : 'presence disabled');
            parts.push(status.Linked
                ? 'linked' + (status.DiscordTag ? ' as ' + status.DiscordTag : '')
                : 'not linked');
            parts.push(status.HeadlessAvailable
                ? 'headless endpoint: GO'
                : 'headless endpoint: unavailable');
            parts.push(status.PublicUrlValid
                ? '✓ public URL'
                : '✗ public URL missing/invalid');
            parts.push(status.RedirectConfigured
                ? '✓ redirect configured'
                : '✗ redirect missing');
            parts.push(status.HasSecret ? '✓ client secret' : '✗ client secret');
            line.textContent = parts.join(' · ');
            const ok = status.Enabled && status.PublicUrlValid &&
                status.RedirectConfigured && status.HasSecret;
            line.style.color = ok ? '#2e7d32' : '#c62828';

            // Admin-only extras: linked user count.
            ssoApi('DiscoJelly/api/presence/Links').then(function (count) {
                line.textContent += ' · ' + count.Count + ' linked user(s)';
            }).catch(function () {
                // Non-admin caller — count is intentionally hidden.
            });
        }).catch(function (err) {
            line.textContent = 'Presence status unavailable (' + err.message + ')';
            line.style.color = '#c62828';
        });
    }

    function onCopyPresenceRedirect() {
        const input = view.querySelector('#PresenceRedirectUri');
        input.select();
        input.setSelectionRange(0, 99999);
        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(input.value).catch(function () {
                document.execCommand('copy');
            });
        } else {
            document.execCommand('copy');
        }
        view.querySelector('#PresenceStatusLine').textContent = 'Redirect URI copied.';
    }

    function onOpenPresenceLinkPage() {
        window.open(ApiClient.getUrl(
            'web/ConfigurationPage?name=DiscoJellyPresenceLink'), '_blank');
    }

    // ------------------------------------------------------------------
    // Wiring
    // ------------------------------------------------------------------
    view.addEventListener('viewshow', function () {
        Dashboard.showLoadingMsg();
        ApiClient.getPluginConfiguration(pluginId).then(function (config) {
            applyConfig(config);
            Dashboard.hideLoadingMsg();
        }).catch(function (err) {
            Dashboard.hideLoadingMsg();
            console.error('[DiscoJelly] failed to load configuration', err);
        });
        loadStatus();
        loadTokenFlag();
        loadSsoStatus();
        loadPresenceStatus();
        loadLinkedAccounts();
    });

    view.querySelector('#DiscoJellyConfigForm').addEventListener('submit', function (e) {
        e.preventDefault();
        Dashboard.showLoadingMsg();
        ApiClient.getPluginConfiguration(pluginId).then(async function (config) {
            return ApiClient.updatePluginConfiguration(
                pluginId, await collectConfig(config));
        }).then(function (result) {
            // Shows the dashboard success/error toast.
            Dashboard.processPluginConfigurationUpdateResult(result);
        }).catch(function (err) {
            Dashboard.hideLoadingMsg();
            console.error('[DiscoJelly] failed to save configuration', err);
            Dashboard.processPluginConfigurationUpdateResult({
                success: false,
                errorMessage: err && err.message ? err.message : undefined
            });
        });
        return false;
    });

    view.querySelector('#BotTokenSet').addEventListener('click', onSetToken);
    view.querySelector('#BotTokenClear').addEventListener('click', onClearToken);
    view.querySelector('#BotStatusRefresh').addEventListener('click', loadStatus);
    view.querySelector('#BotTestConnection').addEventListener('click', onTestConnection);
    view.querySelector('#SsoSecretSet').addEventListener('click', onSetSsoSecret);
    view.querySelector('#SsoSecretClear').addEventListener('click', onClearSsoSecret);
    view.querySelector('#SsoRedirectCopy').addEventListener('click', onCopyRedirect);
    view.querySelector('#SsoHealthCheck').addEventListener('click', onSsoHealth);
    view.querySelector('#SsoLinkSubmit').addEventListener('click', onSsoLink);
    view.querySelector('#RoleLibraryMapAdd').addEventListener('click', onAddRoleRow);
    view.querySelector('#SsoLinkAdd').addEventListener('click', onAdminLinkAccount);
    view.querySelector('#PresenceStatusRefresh').addEventListener('click', loadPresenceStatus);
    view.querySelector('#PresenceRedirectCopy').addEventListener('click', onCopyPresenceRedirect);
    view.querySelector('#PresenceOpenLinkPage').addEventListener('click', onOpenPresenceLinkPage);
}
