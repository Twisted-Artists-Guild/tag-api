using Microsoft.AspNetCore.Mvc;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #428: public event discovery list and calendar.
public class EventDiscoveryTests
{
    private static readonly DateTime Day = new(2027, 8, 11, 19, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Since = new(2027, 8, 10, 0, 0, 0, DateTimeKind.Utc);

    private static async Task<TAGDBContext> SeedAsync(string name)
    {
        var options = CreateOptions($"discover-{name}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = 1, Name = "Open Hall", AddressID = 1, IsPublished = true });
        await using var seed = new TAGDBContext(options);
        if (!seed.Addresses.Any()) seed.Addresses.Add(new Address { AddressID = 1, City = "Austin", State = "TX" });
        seed.Venues.Add(new Venue { VenueID = 2, Name = "Draft Hall", AddressID = 1, IsPublished = false });
        seed.Venues.Add(new Venue { VenueID = 3, Name = "Blocked Hall", AddressID = 1, IsPublished = true, IsModerationBlocked = true });
        Event Make(string title, int venue, EventStatus status, int daysAhead, decimal cost = 0) => new()
        {
            Title = title, Title_Plaintext = title, Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co",
            Path = title.ToLower().Replace(' ', '-'), VenueID = venue, StartTime = Day.AddDays(daysAhead), EndTime = Day.AddDays(daysAhead).AddHours(2),
            Doors = Day.AddDays(daysAhead), StatusID = status, Cost = cost, MaxOccupancy = 50,
        };

        seed.Events.AddRange(
            Make("Jazz Night", 1, EventStatus.Published, 3),
            Make("Paid Gala", 1, EventStatus.Published, 5, 25),
            Make("Past Show", 1, EventStatus.Published, -20),
            Make("Secret Draft", 1, EventStatus.Draft, 4),
            Make("Called Off", 1, EventStatus.Cancelled, 4),
            Make("Hidden Venue", 2, EventStatus.Published, 4),
            Make("Blocked Venue", 3, EventStatus.Published, 4),
            Make("Weekly Class", 1, EventStatus.Published, 0));
        await seed.SaveChangesAsync();

        var weekly = seed.Events.Single(e => e.Title == "Weekly Class");
        seed.EventOccurrences.AddRange(
            new EventOccurrence { EventID = weekly.EventID, OriginalStart = Day.AddDays(-7), StartTime = Day.AddDays(-7), EndTime = Day.AddDays(-7).AddHours(2), Doors = Day.AddDays(-7) },
            new EventOccurrence { EventID = weekly.EventID, OriginalStart = Day.AddDays(7), StartTime = Day.AddDays(7), EndTime = Day.AddDays(7).AddHours(2), Doors = Day.AddDays(7), Status = OccurrenceStatus.Cancelled },
            new EventOccurrence { EventID = weekly.EventID, OriginalStart = Day.AddDays(14), StartTime = Day.AddDays(14), EndTime = Day.AddDays(14).AddHours(2), Doors = Day.AddDays(14) },
            new EventOccurrence { EventID = weekly.EventID, OriginalStart = Day.AddDays(21), StartTime = Day.AddDays(21), EndTime = Day.AddDays(21).AddHours(2), Doors = Day.AddDays(21) });
        seed.EventTicketTypes.Add(new EventTicketType { EventID = seed.Events.Single(e => e.Title == "Jazz Night").EventID, Name = "General", PriceCents = 1500 });
        await seed.SaveChangesAsync();
        return new TAGDBContext(options);
    }

    private static List<object> Items(IActionResult result) =>
        ((IEnumerable<object>)Prop(((OkObjectResult)result).Value, "items")!).ToList();

    [Fact]
    public async Task OnlyPublicUpcomingEventsAreListedOncePerEventAtTheirNextDate()
    {
        await using var db = await SeedAsync("list");
        var result = await new EventDiscoveryController(db).Discover(from: Since);
        var titles = Items(result).Select(i => (string)Prop(i, "title")!).ToList();
        Assert.Equal(new[] { "Jazz Night", "Paid Gala", "Weekly Class" }, titles);
        var weekly = Items(result).Single(i => (string)Prop(i, "title")! == "Weekly Class");
        Assert.Equal(Day.AddDays(14), (DateTime)Prop(weekly, "startTime")!);
        Assert.Equal(2, (int)Prop(weekly, "dateCount")!);
    }

    [Fact]
    public async Task FreeAndPaidFiltersUseTheLowestPublicTierOrTheEventCost()
    {
        await using var db = await SeedAsync("price");
        var free = Items(await new EventDiscoveryController(db).Discover(free: true, from: Since)).Select(i => (string)Prop(i, "title")!).ToList();
        var paid = Items(await new EventDiscoveryController(db).Discover(free: false, from: Since)).Select(i => (string)Prop(i, "title")!).ToList();
        Assert.Equal(new[] { "Weekly Class" }, free);
        Assert.Equal(new[] { "Jazz Night", "Paid Gala" }, paid);
        var cheap = Items(await new EventDiscoveryController(db).Discover(maxPrice: 20, free: false, from: Since)).Select(i => (string)Prop(i, "title")!).ToList();
        Assert.Equal(new[] { "Jazz Night" }, cheap);
    }

    [Fact]
    public async Task TextSearchAndPagingBothWork()
    {
        await using var db = await SeedAsync("page");
        var found = Items(await new EventDiscoveryController(db).Discover(q: "gala", from: Since));
        Assert.Single(found);
        var page = (OkObjectResult)await new EventDiscoveryController(db).Discover(from: Since, page: 2, pageSize: 2);
        Assert.Equal(3, (int)Prop(page.Value, "total")!);
        Assert.Single(Items(page));
    }

    [Fact]
    public async Task TheCalendarHasOneRowPerLiveDateAndRefusesHugeRanges()
    {
        await using var db = await SeedAsync("calendar");
        var controller = new EventDiscoveryController(db);
        var rows = Items(await controller.Calendar(Since, Since.AddDays(40)));
        Assert.Equal(4, rows.Count);
        Assert.Equal(2, rows.Count(r => (string)Prop(r, "title")! == "Weekly Class"));
        Assert.IsType<BadRequestObjectResult>(await controller.Calendar(Since, Since.AddDays(EventDiscoveryController.MaxCalendarDays + 1)));
        Assert.IsType<BadRequestObjectResult>(await controller.Calendar(Since, Since));
    }
}
