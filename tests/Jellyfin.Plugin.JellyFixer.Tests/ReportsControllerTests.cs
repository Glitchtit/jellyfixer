using System.Security.Claims;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.JellyFixer.Tests;

public class ReportsControllerTests
{
    private static ReportsController Controller(ReportStore store, BaseItem? visible)
    {
        var user = new User("eva", "p", "p");
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(user.Id)).Returns(user);
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById<BaseItem>(It.IsAny<Guid>(), user)).Returns(visible);
        return new ReportsController(store, library.Object, users.Object, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Id.ToString())])) } }
        };
    }

    private static Movie Film(Guid id)
    {
        var movie = new Movie { Id = id, Name = "Film", Path = "/data/movies/Film/Film.mkv" };
        movie.SetProviderId(MetadataProvider.Tmdb, "5");
        return movie;
    }

    [Fact]
    public void Note_is_cut_at_500()
    {
        using var temp = new TempStore();
        Controller(temp.Store, Film(Guid.NewGuid())).Create(new ReportRequest(Guid.NewGuid(), ProblemKind.Audio, new string('x', 900)));

        Assert.Equal(500, Assert.Single(temp.Store.All()).Notes[0].Length);
    }

    [Fact]
    public void Status_is_found_after_item_id_changes()
    {
        using var temp = new TempStore();
        Controller(temp.Store, Film(Guid.NewGuid())).Create(new ReportRequest(Guid.NewGuid(), ProblemKind.Audio, null));

        Assert.Equal(ReportStatus.Queued, Controller(temp.Store, Film(Guid.NewGuid())).Get(Guid.NewGuid()).Value!.Status);
    }

    [Fact]
    public void Item_user_cannot_see_is_404()
    {
        using var temp = new TempStore();
        Assert.IsType<NotFoundResult>(Controller(temp.Store, null).Create(new ReportRequest(Guid.NewGuid(), ProblemKind.Video, null)).Result);
        Assert.Empty(temp.Store.All());
    }

    [Fact]
    public void Series_is_rejected()
    {
        using var temp = new TempStore();
        Assert.IsType<BadRequestObjectResult>(Controller(temp.Store, new Series { Path = "/data/tvshows/Show" }).Create(new ReportRequest(Guid.NewGuid(), ProblemKind.Video, null)).Result);
    }
}
