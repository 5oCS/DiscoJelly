using System.Text.Json;
using Jellyfin.Plugin.DiscoJelly.Audit;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Health;

/// <summary>
/// Subscribes to plugin configuration saves and records the
/// <c>admin_config_change</c> audit action (M6.6, issue #59). Jellyfin
/// does not expose WHICH admin saved, so the actor is "system"; only the
/// names of properties whose values actually changed are recorded —
/// never the values themselves (config can hold operational details).
/// A save with no effective change records nothing.
/// </summary>
public sealed class ConfigAuditService : IHostedService
{
    private readonly IPluginConfigProvider _config;
    private readonly AuditLog _audit;
    private readonly ILogger<ConfigAuditService> _logger;
    private readonly Dictionary<string, string> _lastSerialized = new();
    private readonly object _gate = new();

    /// <summary>Initializes a new instance of the <see cref="ConfigAuditService"/> class.</summary>
    public ConfigAuditService(
        IPluginConfigProvider config,
        AuditLog audit,
        ILogger<ConfigAuditService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(audit);
        _config = config;
        _audit = audit;
        _logger = logger ?? NullLogger<ConfigAuditService>.Instance;
        Snapshot(_config.Current);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _config.Changed += OnChanged;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _config.Changed -= OnChanged;
        return Task.CompletedTask;
    }

    private void OnChanged(object? sender, PluginConfiguration configuration) =>
        _ = RecordChangeAsync(configuration);

    private async Task RecordChangeAsync(PluginConfiguration configuration)
    {
        try
        {
            var changed = Diff(configuration);
            if (changed.Count == 0)
            {
                return;
            }

            await _audit.RecordAsync(
                "admin_config_change", "system", null,
                new Dictionary<string, object?>
                {
                    ["changed"] = string.Join(", ", changed)
                }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The save already succeeded; an audit failure must never
            // bubble into the dashboard request.
            _logger.LogWarning(ex, "Could not record admin_config_change.");
        }
    }

    private List<string> Diff(PluginConfiguration configuration)
    {
        var changed = new List<string>();
        lock (_gate)
        {
            foreach (var property in typeof(PluginConfiguration).GetProperties())
            {
                if (!property.CanRead || property.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                string serialized;
                try
                {
                    serialized = JsonSerializer.Serialize(
                        property.GetValue(configuration));
                }
                catch (Exception)
                {
                    // Unserializable property: treat as changed rather
                    // than silently skipping a real edit.
                    serialized = Guid.NewGuid().ToString("N");
                }

                if (_lastSerialized.TryGetValue(property.Name, out var previous) &&
                    string.Equals(previous, serialized, StringComparison.Ordinal))
                {
                    continue;
                }

                changed.Add(property.Name);
                _lastSerialized[property.Name] = serialized;
            }
        }

        return changed;
    }

    private void Snapshot(PluginConfiguration configuration)
    {
        lock (_gate)
        {
            foreach (var property in typeof(PluginConfiguration).GetProperties())
            {
                if (!property.CanRead || property.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                try
                {
                    _lastSerialized[property.Name] = JsonSerializer.Serialize(
                        property.GetValue(configuration));
                }
                catch (Exception)
                {
                    _lastSerialized[property.Name] = string.Empty;
                }
            }
        }
    }
}
