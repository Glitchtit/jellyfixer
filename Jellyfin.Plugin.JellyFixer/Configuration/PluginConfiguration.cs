using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.JellyFixer.Configuration;

/// <summary>Plugin settings. Jellyfin only shows these to administrators.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public string AnthropicKey { get; set; } = string.Empty;

    public string Model { get; set; } = "claude-opus-5-5";

    public string SubtitleLanguages { get; set; } = "English";

    public string SonarrUrl { get; set; } = string.Empty;

    public string SonarrKey { get; set; } = string.Empty;

    public string RadarrUrl { get; set; } = string.Empty;

    public string RadarrKey { get; set; } = string.Empty;

    public string BazarrUrl { get; set; } = string.Empty;

    public string BazarrKey { get; set; } = string.Empty;

    public string SeerrUrl { get; set; } = string.Empty;

    public string SeerrKey { get; set; } = string.Empty;

    public string WebhookUrl { get; set; } = string.Empty;

    public bool DryRun { get; set; } = true;

    public bool ShowButton { get; set; } = true;
}
