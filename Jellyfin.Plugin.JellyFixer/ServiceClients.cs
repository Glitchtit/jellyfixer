using Jellyfin.Plugin.JellyFixer.Configuration;

namespace Jellyfin.Plugin.JellyFixer;

/// <summary>Makes clients from the current settings, so a change on the settings page works at once.</summary>
public class ServiceClients(HttpClient http, Func<PluginConfiguration> config)
{
    public ArrClient Arr(bool movies) => movies
        ? new ArrClient(http, config().RadarrUrl, config().RadarrKey, true)
        : new ArrClient(http, config().SonarrUrl, config().SonarrKey, false);

    public BazarrClient Bazarr() => new(http, config().BazarrUrl, config().BazarrKey);

    public SeerrClient Seerr() => new(http, config().SeerrUrl, config().SeerrKey);
}

public record TestResult(string Name, bool Ok, string Message);

/// <summary>The settings page's connection test. Uses the saved settings.</summary>
public class ConnectionTest(ServiceClients clients, HttpClient http, Func<PluginConfiguration> config)
{
    public async Task<List<TestResult>> RunAsync(CancellationToken ct)
    {
        var results = new List<TestResult>
        {
            !config().ShowButton
                ? new("Report button", true, "Turned off")
                : WebInjection.Active
                ? new("Report button", true, "Added to the web interface")
                : new("Report button", false, "The File Transformation plugin is missing, so users can't see the button")
        };
        foreach (var movies in new[] { false, true })
        {
            var arr = clients.Arr(movies);
            results.Add(await TryAsync(movies ? "Radarr" : "Sonarr", arr.Configured, async () => await arr.HasRecycleBinAsync(ct).ConfigureAwait(false)
                ? (true, $"Version {await arr.VersionAsync(ct).ConfigureAwait(false)}, recycle bin is set")
                : (false, "Works, but has no recycle bin. Reports stay in dry run until you set one under Settings > Media Management")).ConfigureAwait(false));
        }

        var bazarr = clients.Bazarr();
        results.Add(await TryAsync("Bazarr", bazarr.Configured, async () => (true, $"Version {await bazarr.VersionAsync(ct).ConfigureAwait(false)}")).ConfigureAwait(false));
        var seerr = clients.Seerr();
        results.Add(await TryAsync("Seerr", seerr.Configured, async () =>
        {
            var (open, usable, _) = await seerr.OpenIssuesAsync(ct).ConfigureAwait(false);
            return (true, $"{open.Count} open issues, {usable.Count} of them about the video, audio or subtitles of one movie or episode");
        }).ConfigureAwait(false));
        results.Add(await TryAsync("Anthropic", config().AnthropicKey.Length > 0, async () =>
        {
            var client = new Anthropic.AnthropicClient { ApiKey = config().AnthropicKey, HttpClient = http };
            var model = await client.Models.Retrieve(config().Model, cancellationToken: ct).ConfigureAwait(false);
            return (true, $"Key accepted, using {model.DisplayName}");
        }).ConfigureAwait(false));
        return results;
    }

    private static async Task<TestResult> TryAsync(string name, bool configured, Func<Task<(bool Ok, string Message)>> check)
    {
        if (!configured)
        {
            return new TestResult(name, false, "Not set up");
        }

        try
        {
            var (ok, message) = await check().ConfigureAwait(false);
            return new TestResult(name, ok, message);
        }
        catch (ServiceException ex)
        {
            return new TestResult(name, false, ex.Message);
        }
        catch (Anthropic.Exceptions.AnthropicUnauthorizedException)
        {
            return new TestResult(name, false, "The key was rejected");
        }
        catch (Anthropic.Exceptions.AnthropicNotFoundException)
        {
            return new TestResult(name, false, "The key works, but that model doesn't exist");
        }
        catch (Anthropic.Exceptions.AnthropicException ex)
        {
            return new TestResult(name, false, $"Failed: {ex.GetType().Name}");
        }
    }
}
