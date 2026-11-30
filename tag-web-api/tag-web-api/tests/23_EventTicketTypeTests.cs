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

// Story #423: ticket types and capacity planning.
public class EventTicketTypeTests
{
    private const int OwnerId = 10;
    private const int ReadOnlyId = 11;
    private const int StrangerId = 12;
    private const int VenueId = 1;

    private static async Task<(DbContextOptions<TAGDBContext> Options, int EventId)> SeedAsync(string name, int capacity = 100, EventStatus status = EventStatus.Draft)
    {
        var options = CreateOptions($"eventtickets-{name}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = VenueId, Name = "Hall", AddressID = AddressId, IsPublished = true }, OwnerId);
        await using var seed = new TAGDBContext(options);
        foreach (var id in new[] { OwnerId, ReadOnlyId, StrangerId })
        {
            seed.Users.Add(new User { UserID = id, EmailOne = $"u{id}@example.com", Username = $"user{id}" });
        }

        var start = DateTime.UtcNow.AddDays(30);
        var @event = new Event
        {
            Title = "Class", Title_Plaintext = "Class", Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co",
            Path = $"class-{Guid.NewGuid():N}", VenueID = VenueId, StartTime = start, EndTime = start.AddHours(2), Doors = start,
            StatusID = status, MaxOccupancy = capacity,
        };
        seed.Events.Add(@event);
        seed.EventHosts.Add(new EventHost { HostType = EventHost.UserType, HostID = ReadOnlyId, Role = EventRole.ReadOnly, Event = @event });
        await seed.SaveChangesAsync();
        return (options, @event.EventID);
    }

    private static EventTicketTypeController Controller(TAGDBContext context, int? userId) => new(context)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(userId.HasValue
                    ? new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) }, "test")
                    : new ClaimsIdentity()),
            },
        },
    };

    private static int Status(object? result) => ((IStatusCodeActionResult)result!).StatusCode ?? 200;

    private static async Task<int> AddAsync(DbContextOptions<TAGDBContext> options, int eventId, TicketTypeRequest request, int? userId = OwnerId)
    {
        await using var context = new TAGDBContext(options);
        return Status(await Controller(context, userId).AddTicketType(eventId, request));
    }

    private static async Task<List<EventTicketType>> RowsAsync(DbContextOptions<TAGDBContext> options, int eventId)
    {
        await using var context = new TAGDBContext(options);
        return await context.EventTicketTypes.AsNoTracking().Where(t => t.EventID == eventId).OrderBy(t => t.SortOrder).ToListAsync();
    }

    private static TicketTypeRequest Tier(string name = "General Admission", int? quantity = 50, int? percent = null, int price = 1500) =>
        new() { Name = name, Quantity = quantity, Percent = percent, PriceCents = price };

    // ---- the capacity arithmetic

    [Fact]
    public void APercentageRoundsDown_AndAQuantityIsAsGiven()
    {
        Assert.Equal(33, TicketCapacity.Allocation(new EventTicketType { Percent = 33 }, 100));
        Assert.Equal(3, TicketCapacity.Allocation(new EventTicketType { Percent = 33 }, 10));
        Assert.Equal(40, TicketCapacity.Allocation(new EventTicketType { Quantity = 40 }, 100));
    }

    [Fact]
    public void TiersThatAddUpToMoreThanTheCapacity_DoNotFit()
    {
        var tiers = new List<EventTicketType> { new() { Quantity = 60 }, new() { Percent = 50 } };

        Assert.NotNull(TicketCapacity.CheckFits(tiers, 100));
        Assert.Null(TicketCapacity.CheckFits(tiers, 120));
        Assert.Null(TicketCapacity.CheckFits(new List<EventTicketType> { new() { Quantity = 500 } }, 0));
        Assert.NotNull(TicketCapacity.CheckFits(new List<EventTicketType> { new() { Percent = 10 } }, 0));
    }

    [Fact]
    public void ATierIsOnSaleOnlyInsideBothItsOwnAndTheEventsWindow()
    {
        var now = DateTime.UtcNow;
        var open = new EventTicketType();
        Assert.True(TicketCapacity.IsOnSale(open, new Event(), now));
        Assert.False(TicketCapacity.IsOnSale(new EventTicketType { SalesStart = now.AddHours(1) }, new Event(), now));
        Assert.False(TicketCapacity.IsOnSale(new EventTicketType { SalesEnd = now.AddHours(-1) }, new Event(), now));
        Assert.False(TicketCapacity.IsOnSale(open, new Event { SalesEnd = now.AddHours(-1) }, now));
        Assert.True(TicketCapacity.IsOnSale(new EventTicketType { SalesStart = now.AddHours(-1), SalesEnd = now.AddHours(1) }, new Event { SalesStart = now.AddDays(-1) }, now));
    }

    // ---- creating and changing tiers

    [Fact]
    public async Task AnOwner_AddsTiers_InOrder()
    {
        var (options, id) = await SeedAsync(nameof(AnOwner_AddsTiers_InOrder));

        Assert.Equal(201, await AddAsync(options, id, Tier("General Admission", 60)));
        Assert.Equal(201, await AddAsync(options, id, Tier("VIP", 10, price: 5000)));

        var rows = await RowsAsync(options, id);
        Assert.Equal(new[] { "General Admission", "VIP" }, rows.Select(r => r.Name));
        Assert.Equal(5000, rows[1].PriceCents);
        Assert.Equal(EventTicketType.DefaultMaxPerOrder, rows[0].MaxPerOrder);
    }

    [Fact]
    public async Task TiersCannotAddUpToMoreThanTheEventsCapacity()
    {
        var (options, id) = await SeedAsync(nameof(TiersCannotAddUpToMoreThanTheEventsCapacity), capacity: 100);
        await AddAsync(options, id, Tier("A", 60));

        Assert.Equal(400, await AddAsync(options, id, Tier("B", 41)));
        Assert.Equal(400, await AddAsync(options, id, Tier("C", percent: 41, quantity: null)));
        Assert.Equal(201, await AddAsync(options, id, Tier("D", percent: 40, quantity: null)));
        Assert.Equal(2, (await RowsAsync(options, id)).Count);
    }

    [Fact]
    public async Task APercentage_NeedsTheEventsCapacity()
    {
        var (options, id) = await SeedAsync(nameof(APercentage_NeedsTheEventsCapacity), capacity: 0);

        Assert.Equal(400, await AddAsync(options, id, Tier("A", quantity: null, percent: 50)));
        Assert.Equal(201, await AddAsync(options, id, Tier("B", 500)));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(10, 10)]
    [InlineData(-1, null)]
    [InlineData(null, 0)]
    [InlineData(null, 101)]
    public async Task ATierNeedsExactlyOneOfQuantityAndPercent(int? quantity, int? percent)
    {
        var (options, id) = await SeedAsync($"{nameof(ATierNeedsExactlyOneOfQuantityAndPercent)}-{quantity}-{percent}");

        Assert.Equal(400, await AddAsync(options, id, Tier("A", quantity, percent)));
        Assert.Empty(await RowsAsync(options, id));
    }

    [Theory]
    [InlineData("", 10, 100, 400)]
    [InlineData("  ", 10, 100, 400)]
    [InlineData("A", 10, -1, 400)]
    [InlineData("A", 10, 1_000_001, 400)]
    [InlineData("A", 10, 0, 201)]
    [InlineData("A", 0, 100, 201)]
    public async Task ANameAndPrice_AreChecked(string name, int quantity, int price, int expected)
    {
        var (options, id) = await SeedAsync($"{nameof(ANameAndPrice_AreChecked)}-{name.Length}-{quantity}-{price}");

        Assert.Equal(expected, await AddAsync(options, id, Tier(name, quantity, price: price)));
    }

    [Fact]
    public async Task ANameIsUsedOncePerEvent_IgnoringCase()
    {
        var (options, id) = await SeedAsync(nameof(ANameIsUsedOncePerEvent_IgnoringCase));
        await AddAsync(options, id, Tier("VIP", 5));

        Assert.Equal(400, await AddAsync(options, id, Tier("vip", 5)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task ThePurchaseLimit_IsBetween1And100(int limit)
    {
        var (options, id) = await SeedAsync($"{nameof(ThePurchaseLimit_IsBetween1And100)}-{limit}");
        var request = Tier("A", 5);
        request.MaxPerOrder = limit;

        Assert.Equal(400, await AddAsync(options, id, request));
    }

    [Fact]
    public async Task VisibilityMustBePublicOrHidden()
    {
        var (options, id) = await SeedAsync(nameof(VisibilityMustBePublicOrHidden));
        var bad = Tier("A", 5);
        bad.Visibility = "Secret";
        var hidden = Tier("B", 5);
        hidden.Visibility = "hidden";

        Assert.Equal(400, await AddAsync(options, id, bad));
        Assert.Equal(201, await AddAsync(options, id, hidden));
        Assert.Equal(TicketVisibility.Hidden, (await RowsAsync(options, id)).Single().Visibility);
    }

    [Fact]
    public async Task TheSalesWindow_MustBeInOrderAndEndBeforeTheEvent()
    {
        var (options, id) = await SeedAsync(nameof(TheSalesWindow_MustBeInOrderAndEndBeforeTheEvent));
        var now = DateTime.UtcNow;
        var backwards = Tier("A", 5);
        backwards.SalesStart = now.AddDays(5);
        backwards.SalesEnd = now.AddDays(2);
        var afterEvent = Tier("B", 5);
        afterEvent.SalesEnd = now.AddDays(90);
        var fine = Tier("C", 5);
        fine.SalesStart = now.AddDays(1);
        fine.SalesEnd = now.AddDays(20);

        Assert.Equal(400, await AddAsync(options, id, backwards));
        Assert.Equal(400, await AddAsync(options, id, afterEvent));
        Assert.Equal(201, await AddAsync(options, id, fine));
    }

    [Fact]
    public async Task ChangingATier_KeepsWhatWasNotSent_AndRechecksCapacity()
    {
        var (options, id) = await SeedAsync(nameof(ChangingATier_KeepsWhatWasNotSent_AndRechecksCapacity), capacity: 100);
        await AddAsync(options, id, Tier("A", 60, price: 2000));
        await AddAsync(options, id, Tier("B", 40));
        var a = (await RowsAsync(options, id))[0];

        await using (var context = new TAGDBContext(options))
        {
            Assert.Equal(200, Status(await Controller(context, OwnerId).UpdateTicketType(id, a.EventTicketTypeID, new TicketTypeRequest { Quantity = 50 })));
        }

        await using (var context = new TAGDBContext(options))
        {
            Assert.Equal(400, Status(await Controller(context, OwnerId).UpdateTicketType(id, a.EventTicketTypeID, new TicketTypeRequest { Quantity = 70 })));
        }

        var changed = (await RowsAsync(options, id))[0];
        Assert.Equal(50, changed.Quantity);
        Assert.Equal(2000, changed.PriceCents);
        Assert.Equal("A", changed.Name);
    }

    [Fact]
    public async Task ATierCanSwitchBetweenQuantityAndPercent()
    {
        var (options, id) = await SeedAsync(nameof(ATierCanSwitchBetweenQuantityAndPercent));
        await AddAsync(options, id, Tier("A", 60));
        var a = (await RowsAsync(options, id)).Single();

        await using (var context = new TAGDBContext(options))
        {
            Assert.Equal(200, Status(await Controller(context, OwnerId).UpdateTicketType(id, a.EventTicketTypeID, new TicketTypeRequest { Percent = 25 })));
        }

        var changed = (await RowsAsync(options, id)).Single();
        Assert.Null(changed.Quantity);
        Assert.Equal(25, changed.Percent);
    }

    [Fact]
    public async Task ATierCannotGoBelowWhatHasAlreadyBeenSold_AndCannotBeDeleted()
    {
        var (options, id) = await SeedAsync(nameof(ATierCannotGoBelowWhatHasAlreadyBeenSold_AndCannotBeDeleted));
        await AddAsync(options, id, Tier("A", 60));
        var a = (await RowsAsync(options, id)).Single();
        await using (var seed = new TAGDBContext(options))
        {
            seed.EventTicketTypes.Single().Sold = 30;
            await seed.SaveChangesAsync();
        }

        await using var context = new TAGDBContext(options);
        var controller = Controller(context, OwnerId);

        Assert.Equal(400, Status(await controller.UpdateTicketType(id, a.EventTicketTypeID, new TicketTypeRequest { Quantity = 20 })));
        Assert.Equal(409, Status(await controller.DeleteTicketType(id, a.EventTicketTypeID)));
    }

    [Fact]
    public async Task AnUnsoldTierCanBeDeleted_AndFreesItsCapacity()
    {
        var (options, id) = await SeedAsync(nameof(AnUnsoldTierCanBeDeleted_AndFreesItsCapacity), capacity: 100);
        await AddAsync(options, id, Tier("A", 100));
        var a = (await RowsAsync(options, id)).Single();
        await using (var context = new TAGDBContext(options))
        {
            Assert.Equal(204, Status(await Controller(context, OwnerId).DeleteTicketType(id, a.EventTicketTypeID)));
        }

        Assert.Equal(201, await AddAsync(options, id, Tier("B", 100)));
    }

    // ---- the event's capacity

    [Fact]
    public async Task TheEventsCapacity_CannotDropBelowTheTiers()
    {
        var (options, id) = await SeedAsync(nameof(TheEventsCapacity_CannotDropBelowTheTiers), capacity: 100);
        await AddAsync(options, id, Tier("A", 60));
        await AddAsync(options, id, Tier("B", percent: 20, quantity: null));

        await using var context = new TAGDBContext(options);
        var events = new EventController(context) { ControllerContext = Controller(context, OwnerId).ControllerContext };

        Assert.Equal(400, Status(await events.UpdateEventDetails(id, new EventDetailsRequest { MaxOccupancy = 70 })));
        Assert.Equal(200, Status(await events.UpdateEventDetails(id, new EventDetailsRequest { MaxOccupancy = 80 })));
    }

    // ---- who can see and change tiers

    [Theory]
    [InlineData(OwnerId, 201)]
    [InlineData(ReadOnlyId, 403)]
    [InlineData(StrangerId, 404)]
    public async Task OnlyAdminsAndAbove_CanAddTiers(int userId, int expected)
    {
        var (options, id) = await SeedAsync($"{nameof(OnlyAdminsAndAbove_CanAddTiers)}-{userId}");

        Assert.Equal(expected, await AddAsync(options, id, Tier("A", 5), userId));
    }

    [Fact]
    public async Task AnonymousVisitors_CannotAddTiers()
    {
        var (options, id) = await SeedAsync(nameof(AnonymousVisitors_CannotAddTiers));

        Assert.Equal(401, await AddAsync(options, id, Tier("A", 5), null));
    }

    [Fact]
    public async Task ADraftsTiers_AreOnlyListedToThePeopleInvolved()
    {
        var (options, id) = await SeedAsync(nameof(ADraftsTiers_AreOnlyListedToThePeopleInvolved));
        await AddAsync(options, id, Tier("A", 5));
        await using var context = new TAGDBContext(options);

        Assert.Equal(404, Status(await Controller(context, null).GetTicketTypes(id)));
        Assert.Equal(404, Status(await Controller(context, StrangerId).GetTicketTypes(id)));
        Assert.Equal(200, Status(await Controller(context, ReadOnlyId).GetTicketTypes(id)));
    }

    [Fact]
    public async Task APublishedEvent_ShowsTheWorldOnlyThePublicTiers_AndHostsAll()
    {
        var (options, id) = await SeedAsync(nameof(APublishedEvent_ShowsTheWorldOnlyThePublicTiers_AndHostsAll), status: EventStatus.Published);
        var hidden = Tier("Members", 5);
        hidden.Visibility = "Hidden";
        await AddAsync(options, id, Tier("General", 50));
        await AddAsync(options, id, hidden);
        await using var context = new TAGDBContext(options);

        var anonymous = Assert.IsType<OkObjectResult>(await Controller(context, null).GetTicketTypes(id));
        var owner = Assert.IsType<OkObjectResult>(await Controller(context, OwnerId).GetTicketTypes(id));

        Assert.Single((System.Collections.IEnumerable)Prop(anonymous.Value!, "TicketTypes")!);
        Assert.Equal(2, ((System.Collections.IEnumerable)Prop(owner.Value!, "TicketTypes")!).Cast<object>().Count());
        Assert.Equal(false, Prop(anonymous.Value!, "CanManage"));
        Assert.Equal(true, Prop(owner.Value!, "CanManage"));
        Assert.Equal(55, Prop(owner.Value!, "Allocated"));
        Assert.Equal(45, Prop(owner.Value!, "Unallocated"));
    }

    [Fact]
    public async Task ATierReportsItsRemainingTicketsAndWhetherItIsOnSale()
    {
        var (options, id) = await SeedAsync(nameof(ATierReportsItsRemainingTicketsAndWhetherItIsOnSale), status: EventStatus.Published);
        var later = Tier("Later", 10);
        later.SalesStart = DateTime.UtcNow.AddDays(3);
        await AddAsync(options, id, Tier("Now", 10));
        await AddAsync(options, id, later);
        await using (var seed = new TAGDBContext(options))
        {
            seed.EventTicketTypes.Single(t => t.Name == "Now").Sold = 4;
            await seed.SaveChangesAsync();
        }

        await using var context = new TAGDBContext(options);
        var ok = Assert.IsType<OkObjectResult>(await Controller(context, null).GetTicketTypes(id));
        var rows = ((System.Collections.IEnumerable)Prop(ok.Value!, "TicketTypes")!).Cast<object>().ToList();

        Assert.Equal(6, Prop(rows[0], "Remaining"));
        Assert.Equal(true, Prop(rows[0], "OnSale"));
        Assert.Equal(false, Prop(rows[1], "OnSale"));
    }

    [Fact]
    public async Task TheTemplatesAreSuggestions_AndTierChangesAreAudited()
    {
        var (options, id) = await SeedAsync(nameof(TheTemplatesAreSuggestions_AndTierChangesAreAudited));
        await AddAsync(options, id, Tier("A", 5));
        await using var context = new TAGDBContext(options);

        var templates = Assert.IsType<OkObjectResult>(Controller(context, null).GetTemplates());

        Assert.Equal(7, ((System.Collections.IEnumerable)templates.Value!).Cast<object>().Count());
        Assert.Contains(await context.Set<Log>().AsNoTracking().ToListAsync(), l => l.Tags.Contains("operation=ticket-type-add") && l.UserID == OwnerId);
    }
}
