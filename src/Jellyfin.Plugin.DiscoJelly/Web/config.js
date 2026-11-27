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
        // BotTokenConfigured is owned by the SecretStore (M1) — never written
        // from this page.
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
}
