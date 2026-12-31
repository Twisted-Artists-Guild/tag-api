using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #521: members save and remove favorites, only for themselves, only for public items.
public class FavoritesTests
{
    private const int Me = 6;
    private const int Other = 7;

    private static FavoritesController Api(TAGDBContext context, int? userId) => new(context)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    userId.HasValue ? new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) } : Array.Empty<Claim>(),
                    userId.HasValue ? "test" : null)),
            },
        },
    };

    private static async Task<DbContextOptions<TAGDBContext>> SeedAsync(string name)
    {
        var options = CreateOptions(name);
        await using var context = new TAGDBContext(options);
        context.Users.AddRange(
            new User { UserID = Me, EmailOne = "me@example.com", Username = "me" },
            new User { UserID = Other, EmailOne = "other@example.com", Username = "other" });
        context.Artists.AddRange(
            new Artist { ArtistID = 1, Title = "Visible Artist", Path = "visible-artist", IsPublished = true, Applied = DateTime.UtcNow, Since = DateTime.UtcNow },
            new Artist { ArtistID = 2, Title = "Hidden Artist", Path = "hidden-artist", IsPublished = false, Applied = DateTime.UtcNow, Since = DateTime.UtcNow },
            new Artist { ArtistID = 3, Title = "Blocked Artist", Path = "blocked-artist", IsPublished = true, IsModerationBlocked = true, Applied = DateTime.UtcNow, Since = DateTime.UtcNow });
        context.Listings.Add(new Listing { ListingID = 1, ArtistID = 1, Title = "Blue Vase", Description = "d", Path = "blue-vase", IsPublished = true });
        context.Venues.Add(new Venue { VenueID = 1, Name = "Old Hall", AddressID = 1, IsPublished = true });
        context.Events.AddRange(
            new Event { EventID = 1, ArtistID = 1, VenueID = 1, Title = "Future Show", Description = "d", PointOfContact = "p", Path = "future-show", StatusID = EventStatus.Published, StartTime = DateTime.UtcNow.AddDays(1), EndTime = DateTime.UtcNow.AddDays(2) },
            new Event { EventID = 2, ArtistID = 1, VenueID = 1, Title = "Past Show", Description = "d", PointOfContact = "p", Path = "past-show", StatusID = EventStatus.Published, StartTime = DateTime.UtcNow.AddDays(-3), EndTime = DateTime.UtcNow.AddDays(-2) },
            new Event { EventID = 3, ArtistID = 1, VenueID = 1, Title = "Draft Show", Description = "d", PointOfContact = "p", Path = "draft-show", StatusID = EventStatus.Draft, StartTime = DateTime.UtcNow.AddDays(1), EndTime = DateTime.UtcNow.AddDays(2) });
        await context.SaveChangesAsync();
        return options;
    }

    private static async Task<int> StatusOf(Task<IActionResult> call) => (await call as IStatusCodeActionResult)?.StatusCode ?? 0;

    [Fact]
    public async Task SignedOutIsRefusedEverywhere()
    {
        var options = await SeedAsync(nameof(SignedOutIsRefusedEverywhere));
        await using var context = new TAGDBContext(options);
        var api = Api(context, null);

        Assert.Equal(401, await StatusOf(api.List()));
        Assert.Equal(401, await StatusOf(api.SeedNavbar()));
        Assert.Equal(401, await StatusOf(api.Add(new AddFavoriteRequest { TargetType = "Artist", TargetId = 1 })));
        Assert.Equal(401, await StatusOf(api.Remove("Artist", 1)));
    }

    [Fact]
    public async Task AddingStoresTheFavoriteForTheCallerAndIsRepeatable()
    {
        var options = await SeedAsync(nameof(AddingStoresTheFavoriteForTheCallerAndIsRepeatable));
        await using var context = new TAGDBContext(options);
        var api = Api(context, Me);

        Assert.Equal(201, await StatusOf(api.Add(new AddFavoriteRequest { TargetType = "artist", TargetId = 1 })));
        Assert.Equal(200, await StatusOf(api.Add(new AddFavoriteRequest { TargetType = "Artist", TargetId = 1 })));

        var saved = await context.UserFavorites.ToListAsync();
        var favorite = Assert.Single(saved);
        Assert.Equal((Me, "Artist", 1), (favorite.UserID, favorite.TargetType, favorite.TargetID));
    }

    [Theory]
    [InlineData("Planet", 1)]
    [InlineData("", 1)]
    [InlineData("Artist", 0)]
    public async Task InvalidInputIsRefused(string type, int id)
    {
        var options = await SeedAsync("Invalid" + type + id);
        await using var context = new TAGDBContext(options);

        Assert.Equal(400, await StatusOf(Api(context, Me).Add(new AddFavoriteRequest { TargetType = type, TargetId = id })));
        Assert.Empty(await context.UserFavorites.ToListAsync());
    }

    [Fact]
    public async Task OnlyPublicItemsCanBeFavorited()
    {
        var options = await SeedAsync(nameof(OnlyPublicItemsCanBeFavorited));
        await using var context = new TAGDBContext(options);
        var api = Api(context, Me);

        Assert.Equal(404, await StatusOf(api.Add(new AddFavoriteRequest { TargetType = "Artist", TargetId = 2 })));
        Assert.Equal(404, await StatusOf(api.Add(new AddFavoriteRequest { TargetType = "Artist", TargetId = 3 })));
        Assert.Equal(404, await StatusOf(api.Add(new AddFavoriteRequest { TargetType = "Artist", TargetId = 99 })));
        Assert.Equal(404, await StatusOf(api.Add(new AddFavoriteRequest { TargetType = "Event", TargetId = 3 })));
        Assert.Equal(201, await StatusOf(api.Add(new AddFavoriteRequest { TargetType = "Listing", TargetId = 1 })));
        Assert.Equal(201, await StatusOf(api.Add(new AddFavoriteRequest { TargetType = "Venue", TargetId = 1 })));
        Assert.Equal(201, await StatusOf(api.Add(new AddFavoriteRequest { TargetType = "Event", TargetId = 1 })));
    }

    [Fact]
    public async Task MembersOnlySeeAndRemoveTheirOwnFavorites()
    {
        var options = await SeedAsync(nameof(MembersOnlySeeAndRemoveTheirOwnFavorites));
        await using var context = new TAGDBContext(options);
        await Api(context, Me).Add(new AddFavoriteRequest { TargetType = "Artist", TargetId = 1 });

        var others = Assert.IsType<OkObjectResult>(await Api(context, Other).List());
        Assert.Empty(Assert.IsAssignableFrom<System.Collections.IEnumerable>(others.Value!).Cast<object>());

        Assert.Equal(204, await StatusOf(Api(context, Other).Remove("Artist", 1)));
        Assert.Single(await context.UserFavorites.ToListAsync());

        Assert.Equal(204, await StatusOf(Api(context, Me).Remove("Artist", 1)));
        Assert.Empty(await context.UserFavorites.ToListAsync());
        Assert.Equal(204, await StatusOf(Api(context, Me).Remove("Artist", 1)));
    }

    [Fact]
    public async Task ListCanBeFilteredByType()
    {
        var options = await SeedAsync(nameof(ListCanBeFilteredByType));
        await using var context = new TAGDBContext(options);
        var api = Api(context, Me);
        await api.Add(new AddFavoriteRequest { TargetType = "Artist", TargetId = 1 });
        await api.Add(new AddFavoriteRequest { TargetType = "Venue", TargetId = 1 });

        var venues = Assert.IsType<OkObjectResult>(await api.List("venue"));
        Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(venues.Value!).Cast<object>());
        Assert.Equal(400, await StatusOf(api.List("planet")));
    }

    [Fact]
    public async Task NavbarShowsResolvedPublicItemsAndSkipsEndedEvents()
    {
        var options = await SeedAsync(nameof(NavbarShowsResolvedPublicItemsAndSkipsEndedEvents));
        await using var context = new TAGDBContext(options);
        var api = Api(context, Me);
        await api.Add(new AddFavoriteRequest { TargetType = "Artist", TargetId = 1 });
        await api.Add(new AddFavoriteRequest { TargetType = "Listing", TargetId = 1 });
        await api.Add(new AddFavoriteRequest { TargetType = "Venue", TargetId = 1 });
        await api.Add(new AddFavoriteRequest { TargetType = "Event", TargetId = 1 });
        await api.Add(new AddFavoriteRequest { TargetType = "Event", TargetId = 2 });

        var result = Assert.IsType<OkObjectResult>(await api.SeedNavbar());
        var groups = Assert.IsType<Dictionary<string, List<FavoriteItemDto>>>(result.Value);

        Assert.Equal("/artists/visible-artist", Assert.Single(groups["artists"]).Href);
        Assert.Equal("/artists/visible-artist/listings/blue-vase", Assert.Single(groups["listings"]).Href);
        Assert.Equal("/venue/old-hall", Assert.Single(groups["venues"]).Href);
        var events = Assert.Single(groups["events"]);
        Assert.Equal(("Future Show", "/events/future-show"), (events.Label, events.Href));
        Assert.Equal(2, await context.UserFavorites.CountAsync(f => f.TargetType == "Event"));
    }

    [Fact]
    public async Task NavbarDropsItemsThatStopBeingPublic()
    {
        var options = await SeedAsync(nameof(NavbarDropsItemsThatStopBeingPublic));
        await using var context = new TAGDBContext(options);
        var api = Api(context, Me);
        await api.Add(new AddFavoriteRequest { TargetType = "Artist", TargetId = 1 });

        (await context.Artists.FindAsync(1))!.IsModerationBlocked = true;
        await context.SaveChangesAsync();

        var result = Assert.IsType<OkObjectResult>(await api.SeedNavbar());
        Assert.Empty(Assert.IsType<Dictionary<string, List<FavoriteItemDto>>>(result.Value)["artists"]);
    }

    [Fact]
    public async Task TheNumberOfFavoritesIsCapped()
    {
        var options = await SeedAsync(nameof(TheNumberOfFavoritesIsCapped));
        await using var context = new TAGDBContext(options);
        for (var i = 1000; i < 1000 + FavoritesController.MaxFavoritesPerUser; i++)
        {
            context.UserFavorites.Add(new UserFavorite { UserID = Me, TargetType = "Artist", TargetID = i });
        }

        await context.SaveChangesAsync();

        Assert.Equal(409, await StatusOf(Api(context, Me).Add(new AddFavoriteRequest { TargetType = "Artist", TargetId = 1 })));
    }
}
