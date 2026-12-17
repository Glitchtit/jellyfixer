using Jellyfin.Plugin.JellyFixer.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyFixer;

/// <summary>Registers the plugin's services.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        static PluginConfiguration Config() => Plugin.Instance?.Configuration ?? new PluginConfiguration();

        // Interactive searches ask every indexer, which can take minutes.
        var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromMinutes(5) };
        serviceCollection.AddSingleton(sp => new ReportStore(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().PluginConfigurationsPath, "JellyFixer", "reports.json"),
            sp.GetRequiredService<ILogger<ReportStore>>()));
        serviceCollection.AddSingleton(new ServiceClients(http, Config));
        serviceCollection.AddSingleton(sp => new ConnectionTest(sp.GetRequiredService<ServiceClients>(), http, Config));
        serviceCollection.AddSingleton<IMediaCatalog, MediaCatalog>();
        serviceCollection.AddSingleton<IMediaProbe, MediaProbe>();
        serviceCollection.AddSingleton<IRepairAgent>(sp => new RepairAgent(http, () => (Config().AnthropicKey, Config().Model, Config().SubtitleLanguages), sp.GetRequiredService<ILogger<RepairAgent>>()));
        serviceCollection.AddSingleton(sp => ActivatorUtilities.CreateInstance<SeerrSync>(sp, (Func<PluginConfiguration>)Config));
        serviceCollection.AddHostedService<WebInjection>();
        serviceCollection.AddHostedService(sp => ActivatorUtilities.CreateInstance<RepairService>(sp, (Func<PluginConfiguration>)Config, TimeProvider.System));
    }
}
