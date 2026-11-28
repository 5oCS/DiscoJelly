using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace Jellyfin.Plugin.DiscoJelly.Middleware;

/// <summary>
/// Registers <see cref="LoginButtonMiddleware"/> in the ASP.NET pipeline.
/// Jellyfin discovers plugin <see cref="IStartupFilter"/> registrations
/// through DI when it builds the app, so this filter only has to be added
/// as a singleton in <c>PluginServiceRegistrator</c>.
/// </summary>
public sealed class SsoStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<LoginButtonMiddleware>();
            next(app);
        };
    }
}
