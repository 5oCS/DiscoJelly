namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// The script tag target for login-page injection (M2, issue #29).
/// Adds a "Sign in with Discord" button below the Jellyfin login form and
/// drives the start endpoint. Runs on every /web/ page but only acts when
/// the login form is actually present, so it is inert elsewhere.
/// </summary>
public static class SsoLoginScript
{
    /// <summary>JavaScript served from GET /DiscordAuth/login.js.</summary>
    public static readonly string JavaScript = """
(function () {
  'use strict';

  var BUTTON_ID = 'discjelly-sso-button';
  var START_URL = '/DiscordAuth/Start';

  function apiClientDevice() {
    var app = 'Jellyfin Web';
    var version = 'unknown';
    var deviceId = 'unknown';
    var deviceName = 'Web Browser';
    try {
      if (window.ApiClient) {
        version = ApiClient.appVersion() || version;
        deviceName = ApiClient.deviceName() || deviceName;
        deviceId = ApiClient.deviceId() || deviceId;
      }
    } catch (e) { /* defaults are fine */ }
    if (!deviceId || deviceId === 'unknown') {
      try { deviceId = localStorage.getItem('_deviceId2') || deviceId; } catch (e) { /* ignore */ }
    }
    return { App: app, AppVersion: version, DeviceId: deviceId, DeviceName: deviceName };
  }

  function start() {
    var button = document.getElementById(BUTTON_ID);
    if (button) { button.disabled = true; }
    fetch(START_URL, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify(apiClientDevice())
    }).then(function (r) {
      if (r.ok) { return r.json(); }
      // Surface the server's reason (e.g. "Discord SSO is disabled.")
      // instead of an opaque HTTP status (issue #97).
      return r.json()
        .catch(function () { return {}; })
        .then(function (err) {
          throw new Error((err && err.error) || ('HTTP ' + r.status));
        });
    }).then(function (data) {
      window.location.assign(data.AuthorizeUrl);
    }).catch(function (err) {
      if (button) {
        button.disabled = false;
        button.textContent = 'Sign-in unavailable (' + err.message + ')';
      }
    });
  }

  function inject() {
    if (document.getElementById(BUTTON_ID)) { return true; }

    // The Jellyfin login form (issue #101 D): anchor the button to the
    // form's OWN Sign In button so it shares the form's width, spacing
    // and button chrome — never to #loginPage's parent, which spans the
    // whole skin body.
    var form = document.querySelector('form.manualLoginForm') ||
               document.querySelector('.loginPage form') ||
               document.querySelector('form.loginForm') ||
               document.getElementById('loginPage');
    if (!form) { return false; }

    var button = document.createElement('button');
    button.id = BUTTON_ID;
    button.type = 'button';
    // Same classes as Jellyfin's Sign In button, Discord blurple kept as
    // the only colour override.
    button.className = 'raised block emby-button';
    button.style.cssText = 'background-color:#5865f2;color:#fff;margin-top:.5em;';
    button.textContent = 'Sign in with Discord';
    button.addEventListener('click', function (ev) {
      ev.preventDefault();
      start();
    });

    var anchor = form.querySelector('button.button-submit, button[type="submit"]');
    if (anchor && anchor.parentNode) {
      anchor.parentNode.insertBefore(button, anchor.nextSibling);
      return true;
    }
    if (form.tagName === 'FORM') {
      form.appendChild(button);
      return true;
    }
    // #loginPage exists but the form has not rendered yet — retry.
    return false;
  }

  function loop(remaining) {
    if (inject() || remaining <= 0) { return; }
    window.setTimeout(function () { loop(remaining - 1); }, 250);
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', function () { loop(40); });
  } else {
    loop(40);
  }
})();
""";
}
