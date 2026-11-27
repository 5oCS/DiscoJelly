using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.DiscoJelly.Configuration;

/// <summary>
/// Read access to the live plugin configuration with a change notification.
/// Jellyfin does not register plugin configurations with
/// <c>IOptionsMonitor&lt;T&gt;</c>, so services depend on this instead of
/// reaching for the <see cref="Plugin.Instance"/> static everywhere (and
/// tests can substitute a fake).
/// </summary>
public interface IPluginConfigProvider
{
    /// <summary>
    /// Current configuration snapshot. Never null.
    /// </summary>
    PluginConfiguration Current { get; }

    /// <summary>
    /// Raised after the configuration is saved through the dashboard or API.
    /// </summary>
    event EventHandler<PluginConfiguration>? Changed;
}

/// <summary>
/// Production implementation backed by <see cref="Plugin.Instance"/>.
/// Subscribes to the plugin's <c>ConfigurationChanged</c> once, on first
/// construction (hosted services and controllers are all created after
/// plugin instantiation, so the instance is guaranteed present).
/// </summary>
public sealed class PluginConfigProvider : IPluginConfigProvider
{
    // Backing field: events with custom accessors have no invokable field.
    private EventHandler<PluginConfiguration>? _changed;

    // Forward to the plugin's event exactly once regardless of how many
    // consumers subscribe here — otherwise every save would raise Changed
    // once per subscriber.
    private int _forwarders;

    /// <inheritdoc />
    public PluginConfiguration Current =>
        Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <inheritdoc />
    public event EventHandler<PluginConfiguration>? Changed
    {
        add
        {
            _changed += value;
            if (Interlocked.Increment(ref _forwarders) == 1 && Plugin.Instance is { } plugin)
            {
                plugin.ConfigurationChanged += Forward;
            }
        }

        remove
        {
            _changed -= value;
            if (Interlocked.Decrement(ref _forwarders) == 0 && Plugin.Instance is { } plugin)
            {
                plugin.ConfigurationChanged -= Forward;
            }
        }
    }

    private void Forward(object? sender, BasePluginConfiguration configuration) =>
        _changed?.Invoke(this, (PluginConfiguration)configuration);
}
