using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.JellyFixer;

public enum Failure
{
    /// <summary>The service said no; trying again won't help.</summary>
    Refused,

    /// <summary>The service answered with an error of its own.</summary>
    Broken,

    /// <summary>The request never arrived.</summary>
    Unreachable,

    /// <summary>No answer in time, so it may or may not have worked.</summary>
    TimedOut,

    /// <summary>Nothing is wrong, but something else has to finish first.</summary>
    Waiting
}

/// <summary>A call to another service failed. The message never contains an address, folder or key.</summary>
/// <param name="detail">The service's own words. These can hold folder names, so they are only for the administrator's log.</param>
public class ServiceException(string message, Failure failure, string detail = "") : Exception(message)
{
    public Failure Failure => failure;

    public string Full => detail.Length == 0 ? Message : $"{Message} {detail}";
}

/// <summary>Shared HTTP handling for Sonarr, Radarr and Bazarr.</summary>
public abstract class ServiceClient(HttpClient http, string name, string url, string key)
{
    public bool Configured => url.Length > 0 && key.Length > 0;

    protected string Name => name;

    protected async Task<JsonNode?> SendAsync(HttpMethod method, string path, CancellationToken ct, object? body = null)
    {
        try
        {
            using var request = new HttpRequestMessage(method, url.TrimEnd('/') + path);
            request.Headers.Add("X-Api-Key", key);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var broken = response.StatusCode is >= HttpStatusCode.InternalServerError or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout;
                throw new ServiceException($"{name} answered with error {(int)response.StatusCode}.", broken ? Failure.Broken : Failure.Refused, text[..Math.Min(text.Length, 200)]);
            }

            return text.Length == 0 ? null : JsonNode.Parse(text);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException($"{name} did not answer in time.", Failure.TimedOut);
        }
        catch (Exception ex) when (ex is HttpRequestException or UriFormatException or InvalidOperationException)
        {
            throw new ServiceException($"{name} could not be reached.", Failure.Unreachable);
        }
        catch (JsonException)
        {
            throw new ServiceException($"{name} gave an answer that isn't JSON. Check its address.", Failure.Broken);
        }
    }

    protected async Task<JsonArray> ListAsync(string path, CancellationToken ct) =>
        await SendAsync(HttpMethod.Get, path, ct).ConfigureAwait(false) as JsonArray ?? [];
}
