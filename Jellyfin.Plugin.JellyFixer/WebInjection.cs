using System.Runtime.Loader;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyFixer;

/// <summary>What File Transformation hands to a callback.</summary>
public class TransformationInput
{
    public string? Contents { get; set; }
}

/// <summary>Adds the button's script to Jellyfin's web page through the File Transformation plugin.</summary>
public class WebInjection(ILogger<WebInjection> logger) : IHostedService
{
    private const string ScriptTag = "<script defer src=\"../JellyFixer/client.js\"></script>";

    /// <summary>Gets a value indicating whether the script was registered; shown on the settings page.</summary>
    public static bool Active { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var register = AssemblyLoadContext.All.SelectMany(c => c.Assemblies)
                .FirstOrDefault(a => a.GetName().Name == "Jellyfin.Plugin.FileTransformation")
                ?.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface")
                ?.GetMethod("RegisterTransformation");
            if (register is null)
            {
                logger.LogWarning("The File Transformation plugin is missing, so the report button can't be shown");
                return Task.CompletedTask;
            }

            // The parameter is that plugin's own JObject type, so build it from there.
            var payload = register.GetParameters()[0].ParameterType.GetMethod("Parse", [typeof(string)])!.Invoke(null, [
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    id = "b0a3c7de-52a4-4b7e-8f0b-6d1f0c9e7a11",
                    fileNamePattern = "index.html",
                    callbackAssembly = GetType().Assembly.FullName,
                    callbackClass = GetType().FullName,
                    callbackMethod = nameof(AddScript)
                })
            ]);
            register.Invoke(null, [payload]);
            Active = true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not add the report button to the web interface");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public static string AddScript(TransformationInput input)
    {
        var html = input.Contents ?? string.Empty;
        return html.Contains(ScriptTag, StringComparison.Ordinal) ? html : html.Replace("</body>", ScriptTag + "</body>", StringComparison.Ordinal);
    }
}
