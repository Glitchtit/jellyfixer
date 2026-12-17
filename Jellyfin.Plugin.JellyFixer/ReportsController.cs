using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Claims;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyFixer;

public record ReportRequest([Required] Guid ItemId, [Required] ProblemKind? Kind, string? Note);

public record ReportView(ProblemKind Kind, ReportStatus Status, DateTime Created, DateTime? Finished);

[ApiController]
[Route("JellyFixer")]
public class ReportsController(ReportStore store, ILibraryManager library, IUserManager users, ConnectionTest test) : ControllerBase
{
    [HttpPost("Reports")]
    [Authorize]
    public ActionResult<ReportView> Create([FromBody] ReportRequest request)
    {
        var user = CurrentUser();
        if (user is null || request.Kind is null)
        {
            return BadRequest();
        }

        var item = library.GetItemById<BaseItem>(request.ItemId, user);
        if (item is null)
        {
            return NotFound();
        }

        if (MediaCatalog.Describe(item) is not { } report)
        {
            return BadRequest("Only movies and episodes can be reported.");
        }

        report.Kind = request.Kind.Value;
        report.User = user.Username;
        report.AddNote(request.Note);
        return View(store.Add(report));
    }

    [HttpGet("Reports/{itemId}")]
    [Authorize]
    public ActionResult<ReportView> Get(Guid itemId)
    {
        var user = CurrentUser();
        var item = user is null ? null : library.GetItemById<BaseItem>(itemId, user);
        return item is not null && MediaCatalog.Describe(item) is { } described && store.Latest(described.Key) is { } report
            ? View(report)
            : NoContent();
    }

    [HttpGet("Reports")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult<IEnumerable<Report>> All() => Ok(store.All().OrderByDescending(r => r.Created).Take(200));

    [HttpGet("Test")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<IEnumerable<TestResult>>> Test(CancellationToken ct) => Ok(await test.RunAsync(ct).ConfigureAwait(false));

    [HttpGet("client.js")]
    [AllowAnonymous]
    public ActionResult Script()
    {
        Response.Headers.CacheControl = "no-cache";
        if (Plugin.Instance?.Configuration.ShowButton == false)
        {
            return Content(string.Empty, "text/javascript");
        }

        return File(Assembly.GetExecutingAssembly().GetManifestResourceStream("Jellyfin.Plugin.JellyFixer.Web.client.js")!, "text/javascript");
    }

    private static ReportView View(Report r) => new(r.Kind, r.Status, r.Created, r.Finished);

    private Jellyfin.Database.Implementations.Entities.User? CurrentUser() =>
        Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var id) ? users.GetUserById(id) : null;
}
