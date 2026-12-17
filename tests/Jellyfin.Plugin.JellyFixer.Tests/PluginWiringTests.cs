using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;

namespace Jellyfin.Plugin.JellyFixer.Tests;

public class PluginWiringTests
{
    [Fact]
    public void Registrator_registers_both_background_services()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, Mock.Of<IServerApplicationHost>());

        Assert.Equal(2, services.Count(d => d.ServiceType == typeof(IHostedService)));
    }

    [Fact]
    public void Page_and_script_are_embedded()
    {
        var names = typeof(Plugin).Assembly.GetManifestResourceNames();

        Assert.Contains("Jellyfin.Plugin.JellyFixer.Configuration.configPage.html", names);
        Assert.Contains("Jellyfin.Plugin.JellyFixer.Web.client.js", names);
    }

    [Fact]
    public void Script_is_added_once()
    {
        var html = WebInjection.AddScript(new TransformationInput { Contents = "<body></body>" });

        Assert.Contains("JellyFixer/client.js", html, StringComparison.Ordinal);
        Assert.Equal(html, WebInjection.AddScript(new TransformationInput { Contents = html }));
    }
}
