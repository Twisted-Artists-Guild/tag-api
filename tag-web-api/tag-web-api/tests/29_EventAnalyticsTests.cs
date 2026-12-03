using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #429: organizer attendance and sales analytics.
public class EventAnalyticsTests
{
    private const int OwnerId = 10;
    private const int CheckInHostId = 12;
    private const int StrangerId = 99;
    private static readonly DateTime Start = new(2027, 8, 11, 19, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime After = Start.AddDays(1);

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    private static ControllerContext ContextFor(int userId) => new()
    {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "test")) },
    };

    private static EventAnalyticsController As(TAGDBContext db, int user, DateTime? now = null) =>
        new(db, new FixedTime(now ?? After)) { ControllerContext = ContextFor(user) };

    private static async Task<(TAGDBContext Db, int EventId, int TypeA, int TypeB)> SeedAsync(string name)
    {
        var options = CreateOptions($"analytics-{name}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = 1, Name = "Hall", AddressID = 1, IsPublished = true }, OwnerId);
        var db = new TAGDBContext(options);
        var e = new Event
        {
            Title = "Show", Title_Plaintext = "Show", Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co", Path = "show",
            VenueID = 1, StartTime = Start, EndTime = Start.AddHours(2), Doors = Start, StatusID = EventStatus.Published, MaxOccupancy = 10,
        };
        db.Events.Add(e);
        await db.SaveChangesAsync();
        var a = new EventTicketType { EventID = e.EventID, Name = "General", PriceCents = 1000 };
        var b = new EventTicketType { EventID = e.EventID, Name = "VIP", PriceCents = 3000, SortOrder = 1 };
        db.EventTicketTypes.AddRange(a, b);
        db.EventHosts.Add(new EventHost { EventID = e.EventID, HostType = EventHost.UserType, HostID = CheckInHostId, Role = EventRole.CheckIn });
        await db.SaveChangesAsync();

        EventTicket T(int owner, EventTicketType type, EventTicketStatus status, int day, string code) => new()
        {
            EventID = e.EventID, EventTicketTypeID = type.EventTicketTypeID, OwnerUserID = owner, Status = status, UnitPriceCents = type.PriceCents,
            TicketCode = code, TicketIdentifier = code, CreatedAt = new DateTime(2027, 8, day, 12, 0, 0, DateTimeKind.Utc),
        };

        // 5 live tickets: 3 used, 2 no-shows; one refunded; one from an earlier event for owner 21 (a repeat attendee).
        db.EventTickets.AddRange(
            T(21, a, EventTicketStatus.Used, 1, "t1"), T(22, a, EventTicketStatus.Used, 1, "t2"), T(23, b, EventTicketStatus.Used, 2, "t3"),
            T(24, a, EventTicketStatus.Active, 2, "t4"), T(25, b, EventTicketStatus.Active, 3, "t5"), T(26, a, EventTicketStatus.Refunded, 3, "t6"));
        var other = new Event
        {
            Title = "Old", Title_Plaintext = "Old", Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co", Path = "old",
            VenueID = 1, StartTime = Start.AddDays(-90), EndTime = Start.AddDays(-90).AddHours(2), Doors = Start, StatusID = EventStatus.Published,
        };
        db.Events.Add(other);
        await db.SaveChangesAsync();
        db.EventTickets.Add(new EventTicket { EventID = other.EventID, EventTicketTypeID = a.EventTicketTypeID, OwnerUserID = 21, Status = EventTicketStatus.Used, TicketCode = "o1", TicketIdentifier = "o1" });
        var used = db.EventTickets.Where(t => t.EventID == e.EventID && t.Status == EventTicketStatus.Used).ToList();
        db.EventCheckIns.AddRange(used.Select((t, i) => new EventCheckIn { EventTicketID = t.EventTicketID, EventID = e.EventID, StaffUserID = CheckInHostId, ScannedAt = Start.AddMinutes(i == 2 ? 70 : 5) }));
        db.EventTicketTransactions.Add(new EventTicketTransaction { OrderID = 1, EventID = e.EventID, EventTicketTypeID = a.EventTicketTypeID, Quantity = 5, GrossCents = 8000, PlatformFeeCents = 520, ProcessorFeeCents = 0, NetCents = 7480, OwnerID = 1 });
        await db.SaveChangesAsync();
        return (db, e.EventID, a.EventTicketTypeID, b.EventTicketTypeID);
    }

    private static object Body(IActionResult r) => ((OkObjectResult)r).Value!;

    [Fact]
    public async Task TheNumbersMatchTheFixture()
    {
        var (db, id, _, _) = await SeedAsync("numbers");
        await using var _ = db;
        var body = Body(await As(db, OwnerId).Get(id));
        Assert.Equal(10, (int)Prop(body, "capacity")!);
        Assert.Equal(5, (int)Prop(body, "sold")!);
        Assert.Equal(5, (int)Prop(body, "remaining")!);
        Assert.Equal(3, (int)Prop(body, "redeemed")!);
        Assert.Equal(0.6, (double)Prop(body, "attendanceRate")!);
        Assert.Equal(2, (int)Prop(body, "noShows")!);
        Assert.Equal(0.4, (double)Prop(body, "noShowRate")!);
        Assert.Equal(1, (int)Prop(body, "refunded")!);
        Assert.Equal(1, (int)Prop(body, "repeatAttendees")!);
        var revenue = Prop(body, "revenue");
        Assert.Equal(1000L * 3 + 3000L * 2, (long)Prop(revenue, "grossCents")!);
        Assert.Equal(520L, (long)Prop(revenue, "platformFeeCents")!);
        var tiers = ((IEnumerable<object>)Prop(body, "byTier")!).ToList();
        Assert.Equal(new[] { 3, 2 }, tiers.Select(t => (int)Prop(t, "sold")!).ToArray());
        Assert.Equal(new[] { 2, 1 }, tiers.Select(t => (int)Prop(t, "redeemed")!).ToArray());
        Assert.Equal(3, ((IEnumerable<object>)Prop(body, "salesOverTime")!).Count());
        Assert.Equal(2, ((IEnumerable<object>)Prop(body, "checkInActivity")!).Count());
    }

    [Fact]
    public async Task NoShowsOnlyCountOnceTheDateHasEnded()
    {
        var (db, id, _, _) = await SeedAsync("before");
        await using var _ = db;
        var body = Body(await As(db, OwnerId, Start.AddHours(1)).Get(id));
        Assert.Equal(0, (int)Prop(body, "noShows")!);
        Assert.Null(Prop(body, "noShowRate"));
    }

    [Fact]
    public async Task OnlyAdminsAndAboveSeeIt()
    {
        var (db, id, _, _) = await SeedAsync("access");
        await using var _ = db;
        Assert.IsType<NotFoundResult>(await As(db, StrangerId).Get(id));
        Assert.Equal(403, ((ObjectResult)await As(db, CheckInHostId).Get(id)).StatusCode);
        Assert.IsType<NotFoundResult>(await As(db, OwnerId).Get(id + 1000));
    }
}
