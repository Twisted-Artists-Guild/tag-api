using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #486: linking businesses to artists and venues.
public class BusinessLinksTests
{
    private const int BusinessOwner = 7;
    private const int ArtistOwner = 8;
    private const int VenueOwner = 9;
    private const int Stranger = 10;
    private const int Staff = 5;

    private static async Task<DbContextOptions<TAGDBContext>> SeedLinksAsync(string name)
    {
        var options = CreateOptions(name);
        var venue = new Venue { VenueID = 1, Name = "The Hall", AddressID = AddressId };
        await VenueTestSupport.SeedAsync(options, venue, VenueOwner, Staff);
        await using var seed = new TAGDBContext(options);
        seed.Artists.Add(new Artist { ArtistID = 1, Title = "Band", Path = "band", Applied = DateTime.UtcNow, Since = DateTime.UtcNow });
        seed.Set<Linker_UserToArtist>().Add(new Linker_UserToArtist { UserID = ArtistOwner, ArtistID = 1, Role = "Member" });
        seed.BusinessEntities.AddRange(
            new BusinessEntity { BusinessEntityID = 1, LegalName = "Band LLC", PublicName = "Band", Country = "US", StructureCode = "LLC", CreatedByUserID = BusinessOwner },
            new BusinessEntity { BusinessEntityID = 2, LegalName = "Mine LLC", Country = "US", StructureCode = "LLC", CreatedByUserID = ArtistOwner },
            new BusinessEntity { BusinessEntityID = 3, LegalName = "Hall Inc", Country = "US", StructureCode = "OTHER", CreatedByUserID = VenueOwner });
        await seed.SaveChangesAsync();
        return options;
    }

    private static BusinessLinksController Controller(TAGDBContext context, int? userId)
    {
        var identity = userId.HasValue
            ? new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) }, "test")
            : new ClaimsIdentity();
        return new BusinessLinksController(context)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } },
        };
    }

    [Fact]
    public async Task LinkingNeedsRightsOnBothSides()
    {
        var options = await SeedLinksAsync(nameof(LinkingNeedsRightsOnBothSides));
        await using var context = new TAGDBContext(options);

        // The artist owner cannot attach someone else's business, and a business owner cannot attach someone else's artist.
        Assert.IsType<NotFoundResult>(await Controller(context, ArtistOwner).LinkArtist(1, 1));
        Assert.IsType<NotFoundResult>(await Controller(context, BusinessOwner).LinkArtist(1, 1));
        Assert.IsType<NotFoundResult>(await Controller(context, Stranger).LinkArtist(1, 1));
        Assert.IsType<UnauthorizedResult>(await Controller(context, null).LinkArtist(1, 1));
        Assert.IsType<NotFoundResult>(await Controller(context, ArtistOwner).LinkArtist(99, 1));
        Assert.IsType<NotFoundResult>(await Controller(context, ArtistOwner).LinkArtist(2, 99));
        Assert.Empty(context.BusinessEntityArtists);

        Assert.IsType<NoContentResult>(await Controller(context, ArtistOwner).LinkArtist(2, 1));
        Assert.IsType<NoContentResult>(await Controller(context, ArtistOwner).LinkArtist(2, 1));
        Assert.Single(context.BusinessEntityArtists);
        Assert.Equal(ArtistOwner, context.BusinessEntityArtists.Single().LinkedByUserID);
    }

    [Fact]
    public async Task OneBusinessCanHaveManyArtistsAndVenuesAndTheReverse()
    {
        var options = await SeedLinksAsync(nameof(OneBusinessCanHaveManyArtistsAndVenuesAndTheReverse));
        await using (var extra = new TAGDBContext(options))
        {
            extra.Artists.Add(new Artist { ArtistID = 2, Title = "Solo", Path = "solo", Applied = DateTime.UtcNow, Since = DateTime.UtcNow });
            extra.Set<Linker_UserToArtist>().Add(new Linker_UserToArtist { UserID = ArtistOwner, ArtistID = 2, Role = "Member" });
            extra.Set<Venue>().Add(new Venue { VenueID = 2, Name = "Second Hall", AddressID = AddressId });
            extra.Set<Linker_UserToVenue>().Add(new Linker_UserToVenue { UserID = ArtistOwner, VenueID = 2, Role = Linker_UserToVenue.OwnerRole });
            await extra.SaveChangesAsync();
        }

        await using var context = new TAGDBContext(options);
        var owner = Controller(context, ArtistOwner);
        Assert.IsType<NoContentResult>(await owner.LinkArtist(2, 1));
        Assert.IsType<NoContentResult>(await owner.LinkArtist(2, 2));
        Assert.IsType<NoContentResult>(await owner.LinkVenue(2, 2));
        Assert.IsType<NoContentResult>(await Controller(context, VenueOwner).LinkVenue(3, 1));
        Assert.IsType<NoContentResult>(await Controller(context, Staff).LinkArtist(1, 1));

        var links = Assert.IsType<BusinessLinksDto>(Assert.IsType<OkObjectResult>((await owner.GetLinks(2)).Result).Value);
        Assert.Equal(new[] { "Band", "Solo" }, links.Artists.Select(a => a.Title));
        Assert.Equal("Second Hall", links.Venues.Single().Name);

        var forArtist = Assert.IsAssignableFrom<IEnumerable<LinkedBusinessDto>>(Assert.IsType<OkObjectResult>((await owner.ForArtist(1)).Result).Value).ToList();
        Assert.Equal(new[] { "Band", "Mine LLC" }, forArtist.Select(b => b.Name));
        Assert.Equal(new[] { false, true }, forArtist.Select(b => b.CanManage));
        Assert.Single(Assert.IsAssignableFrom<IEnumerable<LinkedBusinessDto>>(Assert.IsType<OkObjectResult>((await Controller(context, VenueOwner).ForVenue(1)).Result).Value));
    }

    [Fact]
    public async Task ListsAreHiddenFromPeopleWhoCannotManageTheTarget()
    {
        var options = await SeedLinksAsync(nameof(ListsAreHiddenFromPeopleWhoCannotManageTheTarget));
        await using var context = new TAGDBContext(options);
        var stranger = Controller(context, Stranger);
        Assert.IsType<NotFoundResult>((await stranger.GetLinks(1)).Result);
        Assert.IsType<NotFoundResult>((await stranger.ForArtist(1)).Result);
        Assert.IsType<NotFoundResult>((await stranger.ForVenue(1)).Result);
        Assert.IsType<NotFoundResult>((await Controller(context, ArtistOwner).GetLinks(1)).Result);
        Assert.IsType<UnauthorizedResult>((await Controller(context, null).ForArtist(1)).Result);
    }

    [Fact]
    public async Task EitherSideCanUnlinkButOthersCannot()
    {
        var options = await SeedLinksAsync(nameof(EitherSideCanUnlinkButOthersCannot));
        await using var context = new TAGDBContext(options);
        context.BusinessEntityArtists.Add(new BusinessEntityArtist { BusinessEntityID = 1, ArtistID = 1 });
        context.BusinessEntityVenues.Add(new BusinessEntityVenue { BusinessEntityID = 1, VenueID = 1 });
        await context.SaveChangesAsync();

        Assert.IsType<NotFoundResult>(await Controller(context, Stranger).UnlinkArtist(1, 1));
        Assert.IsType<NotFoundResult>(await Controller(context, Stranger).UnlinkVenue(1, 1));
        Assert.IsType<NotFoundResult>(await Controller(context, ArtistOwner).UnlinkVenue(1, 1));
        Assert.IsType<NotFoundResult>(await Controller(context, ArtistOwner).UnlinkArtist(1, 99));

        // The artist's owner can detach their artist from a business they do not control; the business owner can detach the venue.
        Assert.IsType<NoContentResult>(await Controller(context, ArtistOwner).UnlinkArtist(1, 1));
        Assert.IsType<NoContentResult>(await Controller(context, BusinessOwner).UnlinkVenue(1, 1));
        Assert.Empty(context.BusinessEntityArtists);
        Assert.Empty(context.BusinessEntityVenues);
    }
}
