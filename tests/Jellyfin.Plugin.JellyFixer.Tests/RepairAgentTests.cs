using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.JellyFixer.Tests;

public class RepairAgentTests
{
    private static readonly Release Good = new("g", 1, "GOOD", "WEBDL-1080p", 4_000_000_000, "English", 3, "usenet", null, 0);

    private static object Call(string tool, object input) => new
    {
        id = "msg", type = "message", role = "assistant", model = "claude-opus-5-5", stop_reason = "tool_use", stop_sequence = (string?)null,
        content = new[] { new { type = "tool_use", id = "toolu_" + Guid.NewGuid().ToString("N"), name = tool, input } },
        usage = new { input_tokens = 1, output_tokens = 1 }
    };

    private static object Grab(int number) => Call("grab_release", new { number, reason = "why", audio_languages = new[] { "en" }, subtitle_languages = Array.Empty<string>() });

    private static async Task<(Decision? Decision, FakeHttp Http)> Run(Func<int, object?> answer, Func<CancellationToken, Task<List<Release>>>? releases = null)
    {
        var calls = 0;
        var http = new FakeHttp((_, _) => answer(calls++));
        var report = new Report { Title = "Film", User = "eva.svensson", Kind = ProblemKind.Audio, Notes = ["wrong language"], Path = "/data/movies/secret-place/Film.mkv" };
        var match = new ArrMatch(1, [], 1, "/data/media/Films/Film/Film.mkv", 100, "English", "ORIGINAL");
        var agent = new RepairAgent(new HttpClient(http), () => ("key", "claude-opus-5-5", "English, German"), NullLogger<RepairAgent>.Instance);
        try
        {
            return (await agent.DecideAsync(new AgentRequest(report, match, new MediaFacts(null, 6000, "h264", [], [], [], []), releases ?? (_ => Task.FromResult(new List<Release> { Good })), null, null), default), http);
        }
        finally
        {
            Last = http;
        }
    }

    private static FakeHttp? Last { get; set; }

    [Fact]
    public async Task Decision_ends_the_run()
    {
        var (decision, http) = await Run(i => i == 0 ? Call("list_releases", new { }) : Grab(1));

        Assert.Equal(Good, decision!.Grab);
        Assert.Equal(["en"], decision.Audio);
        Assert.Equal(2, http.Calls.Count);
    }

    [Fact]
    public async Task Grab_of_unlisted_release_is_refused()
    {
        // Number 1 before any listing, then number 9 of 1: neither may become a decision.
        var (decision, http) = await Run(i => i switch { 0 => Grab(1), 1 => Call("list_releases", new { }), 2 => Grab(9), _ => Call("give_up", new { reason = "nothing" }) });

        Assert.Null(decision!.Grab);
        Assert.Equal("nothing", decision.Reason);
        Assert.Equal(4, http.Calls.Count);
    }

    [Fact]
    public async Task Stops_after_10_calls()
    {
        var (decision, http) = await Run(_ => Call("list_releases", new { }));

        Assert.Null(decision);
        Assert.Equal(RepairAgent.MaxCalls, http.Calls.Count);
    }

    [Fact]
    public async Task Request_holds_no_user_name_or_folder()
    {
        var (_, http) = await Run(_ => Call("give_up", new { reason = "x" }));
        var body = http.Calls[0].Body;

        Assert.Contains("wrong language", body, StringComparison.Ordinal);
        Assert.Contains("Wanted subtitle languages: English, German", body, StringComparison.Ordinal);
        Assert.DoesNotContain("svensson", body, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-place", body, StringComparison.Ordinal);
        Assert.DoesNotContain("/data/", body, StringComparison.Ordinal);
        Assert.Equal("medium", JsonDocument.Parse(body).RootElement.GetProperty("output_config").GetProperty("effort").GetString());
    }

    [Fact]
    public async Task Rejected_key_is_reported_as_such() =>
        await Assert.ThrowsAsync<RejectedKeyException>(() => Run(_ => HttpStatusCode.Unauthorized));

    [Fact]
    public async Task Wrong_model_is_not_retried()
    {
        var error = await Assert.ThrowsAsync<ServiceException>(() => Run(_ => HttpStatusCode.NotFound));
        Assert.Equal(Failure.Refused, error.Failure);
    }

    [Fact]
    public async Task Failed_release_search_is_an_outage_not_a_decision()
    {
        var error = await Assert.ThrowsAsync<ServiceException>(() => Run(_ => Call("list_releases", new { }), _ => throw new ServiceException("Radarr down", Failure.Unreachable)));

        Assert.Equal("Radarr down", error.Message);
        Assert.Single(Last!.Calls);
    }

    [Fact]
    public async Task Unexpected_search_error_stops_the_run()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(_ => Call("list_releases", new { }), _ => throw new InvalidOperationException()));
        Assert.Single(Last!.Calls);
    }
}
