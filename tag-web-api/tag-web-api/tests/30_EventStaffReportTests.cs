using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #430: staff-only platform event report.
public class EventStaffReportTests
{
    private const int StaffId = 2;
    private const int OwnerId = 10;
    private static readonly DateTime Now = new(2027, 8, 20, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    private static EventStaffReportController As(TAGDBContext db, int user) =>
        new(db, new FixedTime(Now))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, user.ToString()) }, "test")) },
            },
        };

    private static async Task<TAGDBContext> SeedAsync(string name, bool balanced = true)
    {
        var options = CreateOptions($"staffreport-{name}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = 1, Name = "Hall", AddressID = 1, IsPublished = true }, OwnerId, StaffId);
        var db = new TAGDBContext(options);
        Event Make(string title, EventStatus status) => new()
        {
            Title = title, Title_Plaintext = title, Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co", Path = title.ToLower(),
            VenueID = 1, StartTime = Now.AddDays(3), EndTime = Now.AddDays(3).AddHours(2), Doors = Now.AddDays(3), StatusID = status,
        };
        db.Events.AddRange(Make("Alpha", EventStatus.Published), Make("Beta", EventStatus.Draft));
        await db.SaveChangesAsync();
        var alpha = db.Events.Single(e => e.Title == "Alpha").EventID;
        var type = new EventTicketType { EventID = alpha, Name = "General", PriceCents = 2000 };
        db.EventTicketTypes.Add(type);
        await db.SaveChangesAsync();
        EventTicket T(int owner, EventTicketStatus s, int price, string code, DateTime at) => new()
        {
            EventID = alpha, EventTicketTypeID = type.EventTicketTypeID, OwnerUserID = owner, Status = s, UnitPriceCents = price, TicketCode = code, TicketIdentifier = code, CreatedAt = at,
        };
        db.EventTickets.AddRange(
            T(21, EventTicketStatus.Active, 2000, "a", Now.AddDays(-2)), T(22, EventTicketStatus.Used, 2000, "b", Now.AddDays(-1)),
            T(23, EventTicketStatus.Active, 0, "c", Now.AddDays(-1)), T(24, EventTicketStatus.Active, 2000, "old", Now.AddDays(-100)));
        db.EventTicketTransactions.Add(new EventTicketTransaction
        {
            OrderID = 1, EventID = alpha, EventTicketTypeID = type.EventTicketTypeID, Quantity = balanced ? 3 : 2, GrossCents = balanced ? 4000 : 4000,
            PlatformFeeCents = 260, ProcessorFeeCents = 0, NetCents = 3740, OwnerID = 1, CreatedAt = Now.AddDays(-1),
        });
        await db.SaveChangesAsync();
        return db;
    }

    private static object Body(IActionResult r) => ((OkObjectResult)r).Value!;

    [Fact]
    public async Task OnlyStaffMaySeeTheReport()
    {
        await using var db = await SeedAsync("auth");
        Assert.IsType<ForbidResult>(await As(db, OwnerId).Get());
        Assert.IsType<ForbidResult>(await As(db, 77).Get());
        Assert.IsType<OkObjectResult>(await As(db, StaffId).Get());
    }

    [Fact]
    public async Task TotalsReconcileWithTheTicketLedger()
    {
        await using var db = await SeedAsync("totals");
        var body = Body(await As(db, StaffId).Get());
        var tickets = Prop(body, "tickets");
        Assert.Equal(3, (int)Prop(tickets, "issued")!);
        Assert.Equal(1, (int)Prop(tickets, "used")!);
        Assert.Equal(1, (int)Prop(tickets, "free")!);
        Assert.Equal(2, (int)Prop(tickets, "paid")!);
        var revenue = Prop(body, "revenue");
        Assert.Equal(4000L, (long)Prop(revenue, "grossCents")!);
        Assert.Equal(260L, (long)Prop(revenue, "platformFeeCents")!);
        var rec = Prop(body, "reconciliation");
        Assert.True((bool)Prop(rec, "balanced")!);
        Assert.Equal(0L, (long)Prop(rec, "differenceCents")!);
        var top = ((IEnumerable<object>)Prop(body, "topEvents")!).ToList();
        Assert.Equal("Alpha", (string)Prop(top[0], "title")!);
        var statuses = ((IEnumerable<object>)Prop(Prop(body, "events"), "byStatus")!).ToList();
        Assert.Equal(2, statuses.Count);
    }

    [Fact]
    public async Task StaffCanSeeAndRetryFailedLedgerPostings()
    {
        await using var db = await SeedAsync("ledgerretry");
        var order = new Order { UserId = 21, OrderNumber = "TAG-X", TotalCents = 4000, Status = "Completed" };
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        db.EventTicketTransactions.Add(new EventTicketTransaction { OrderID = order.Id, EventID = db.Events.First().EventID, EventTicketTypeID = 1, Quantity = 1, GrossCents = 2000, OwnerType = "Venue", OwnerID = 1, CreatedAt = Now });
        db.TicketPayments.Add(new TicketPayment { UserID = 21, PaymentIntentID = "pi_x", AmountCents = 2000, Status = TicketPaymentStatus.Fulfilled, OrderID = order.Id, LedgerStatus = LedgerPostStatus.Failed, LedgerError = "down" });
        await db.SaveChangesAsync();

        var ledger = new Moq.Mock<TAGWEBAPI.Integrations.ModernTreasury.IModernTreasuryLedgerService>();
        var staff = new EventStaffReportController(db, new FixedTime(Now), ledger.Object) { ControllerContext = As(db, StaffId).ControllerContext };
        Assert.Equal(1, (int)Prop(Prop(Body(await staff.Get()), "ledger"), "failed")!);

        var other = new EventStaffReportController(db, new FixedTime(Now), ledger.Object) { ControllerContext = As(db, OwnerId).ControllerContext };
        Assert.IsType<ForbidResult>(await other.RetryLedger());

        var result = Body(await staff.RetryLedger());
        Assert.Equal(1, (int)Prop(result, "posted")!);
        Assert.Equal(LedgerPostStatus.Posted, db.TicketPayments.Single().LedgerStatus);
    }

    [Fact]
    public async Task AMismatchIsFlaggedAndBadRangesAreRefused()
    {
        await using var db = await SeedAsync("mismatch", balanced: false);
        var controller = As(db, StaffId);
        Assert.False((bool)Prop(Prop(Body(await controller.Get()), "reconciliation"), "balanced")!);
        Assert.IsType<BadRequestObjectResult>(await controller.Get(Now, Now));
        Assert.IsType<BadRequestObjectResult>(await controller.Get(Now.AddDays(-400), Now));
    }
}
