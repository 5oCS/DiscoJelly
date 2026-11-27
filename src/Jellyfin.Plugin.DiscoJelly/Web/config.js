/**
 * DiscoJelly configuration page controller.
 *
 * Loaded as an ES module by the dashboard viewContainer via
 * data-controller="__plugin/DiscoJelly.js" on the page div. The default
 * export receives the page element; wire load/save against `view`, not
 * document, because the dashboard keeps views cached between navigations.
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

    function applyConfig(config) {
        view.querySelector('#ApplicationId').value = config.ApplicationId || '';
        view.querySelector('#BotTokenConfigured').checked = !!config.BotTokenConfigured;
        for (const key of toggles) {
            const el = view.querySelector('#' + key);
            if (el) {
                el.checked = !!config[key];
            }
        }
    }

    function collectConfig(config) {
        config.ApplicationId = view.querySelector('#ApplicationId').value.trim();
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

    view.addEventListener('viewshow', function () {
        Dashboard.showLoadingMsg();
        ApiClient.getPluginConfiguration(pluginId).then(function (config) {
            applyConfig(config);
            Dashboard.hideLoadingMsg();
        }).catch(function (err) {
            Dashboard.hideLoadingMsg();
            console.error('[DiscoJelly] failed to load configuration', err);
        });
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
}
