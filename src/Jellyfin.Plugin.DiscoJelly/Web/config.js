/**
 * DiscoJelly configuration page controller.
 *
 * Loaded as an ES module by the dashboard viewContainer via
 * data-controller="__plugin/DiscoJelly.js" on the page div. The default
 * export receives the page element; wire load/save against `view`, not
 * document, because the dashboard keeps views cached between navigations.
 *
 * M1 (issue #21): token set/clear and gateway status talk to the admin-only
 * /DiscoJelly/api/bot endpoints; the token value is write-only and never
 * rendered back into the page.
 */
export default function (view) {
    // Must match Plugin.Id in Plugin.cs.
    const pluginId = '08c29809-f890-463d-8f6b-bcfc6a8216b3';

    // Feature toggles rendered on this page. Keep in sync with
    // Configuration/PluginConfiguration.cs.
    const toggles = [
        'SsoEnabled',
        'PresenceEnabled',
        'MusicEnabled',
        'GamificationEnabled',
        'AccountsEnabled'
    ];

    // ------------------------------------------------------------------
    // Admin bot API (M1.5). Auth uses the same MediaBrowser scheme the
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

        // --- M2 SSO (issue #30) ---
        view.querySelector('#SsoOnlyForLinked').checked = !!config.SsoOnlyForLinked;
        view.querySelector('#SsoUserPolicy').value =
            (config.SsoUserPolicy === 'AutoCreate' || config.SsoUserPolicy === 1) ? '1' : '0';
        view.querySelector('#SsoGuildId').value = config.SsoGuildId || '';
        view.querySelector('#RoleAdminIds').value =
            (config.RoleAdminIds || []).join('\n');
        view.querySelector('#RoleLibraryMap').value =
            renderRoleLibraryMap(config.RoleLibraryMap);
        view.querySelector('#DefaultLibraryIds').value =
            (config.DefaultLibraryIds || []).join('\n');
        view.querySelector('#RevokeOnRoleLoss').checked = !!config.RevokeOnRoleLoss;
        view.querySelector('#RoleSyncIntervalMinutes').value =
            config.RoleSyncIntervalMinutes || 15;
        view.querySelector('#SsoClientSecretConfigured').checked =
            !!config.SsoClientSecretConfigured;
    }

    function renderRoleLibraryMap(map) {
        if (!Array.isArray(map)) {
            return '';
        }
        return map.map(function (entry) {
            return entry.RoleId + '=' + (entry.LibraryIds || []).join(',');
        }).join('\n');
    }

    function parseRoleLibraryMap(text) {
        return String(text || '')
            .split(/[\r\n]+/)
            .map(function (line) { return line.trim(); })
            .filter(function (line) { return line.length > 0; })
            .map(function (line) {
                const eq = line.indexOf('=');
                if (eq <= 0) {
                    return null; // ignore malformed lines instead of failing the save
                }
                return {
                    RoleId: line.slice(0, eq).trim(),
                    LibraryIds: line.slice(eq + 1)
                        .split(/[\s,]+/)
                        .map(function (s) { return s.trim(); })
                        .filter(function (s) { return s.length > 0; })
                };
            })
            .filter(function (entry) { return entry !== null; });
    }

    function parseAllowlist(text) {
        return String(text || '')
            .split(/[\r\n,]+/)
            .map(function (line) { return line.trim(); })
            .filter(function (line) { return line.length > 0; });
    }

    function collectConfig(config) {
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

        // --- M2 SSO (issue #30) ---
        config.SsoOnlyForLinked = view.querySelector('#SsoOnlyForLinked').checked;
        config.SsoUserPolicy = view.querySelector('#SsoUserPolicy').value === '1' ? 1 : 0;
        config.SsoGuildId = view.querySelector('#SsoGuildId').value.trim();
        config.RoleAdminIds = parseAllowlist(view.querySelector('#RoleAdminIds').value);
        config.RoleLibraryMap = parseRoleLibraryMap(view.querySelector('#RoleLibraryMap').value);
        config.DefaultLibraryIds = parseAllowlist(view.querySelector('#DefaultLibraryIds').value);
        config.RevokeOnRoleLoss = view.querySelector('#RevokeOnRoleLoss').checked;
        const interval = parseInt(view.querySelector('#RoleSyncIntervalMinutes').value, 10);
        config.RoleSyncIntervalMinutes = (isNaN(interval) || interval < 1) ? 15 : interval;

        // BotTokenConfigured / SsoClientSecretConfigured are owned by the
        // SecretStore — never written from this page.
        return config;
    }

    // ------------------------------------------------------------------
    // Gateway status + token controls (M1.5)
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
    // SSO admin API + controls (M2, issue #30)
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
                throw new Error('HTTP ' + response.status);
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
    });

    view.querySelector('#DiscoJellyConfigForm').addEventListener('submit', function (e) {
        e.preventDefault();
        Dashboard.showLoadingMsg();
        ApiClient.getPluginConfiguration(pluginId).then(function (config) {
            return ApiClient.updatePluginConfiguration(pluginId, collectConfig(config));
        }).then(function (result) {
            // Shows the dashboard success/error toast.
            Dashboard.processPluginConfigurationUpdateResult(result);
        }).catch(function (err) {
            Dashboard.hideLoadingMsg();
            console.error('[DiscoJelly] failed to save configuration', err);
            Dashboard.processPluginConfigurationUpdateResult({ success: false });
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
}
