using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Integrations.ModernTreasury;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #425: the ticket identifier, the signed QR payload, and "my tickets".
public class TicketQrTests
{
    private const int OwnerId = 10;
    private const int BuyerA = 21;
    private const int BuyerB = 22;
    private const int VenueId = 1;
    private const string Token = "3f9a0c1d5e7b42a6b8c0d1e2f3a4b5c6";

    private static string Key(byte seed) => Convert.ToBase64String(Enumerable.Repeat(seed, 32).ToArray());

    private static TicketQrSigner Signer(string? active, params (string Kid, string Key)[] keys) =>
        new(Options.Create(new TicketQrOptions { ActiveKeyId = active, Keys = keys.ToDictionary(k => k.Kid, k => k.Key) }));

    private static TicketQrSigner Configured() => Signer("k1", ("k1", Key(1)));

    private static ControllerContext ContextFor(int? userId) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(userId.HasValue
                ? new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) }, "test")
                : new ClaimsIdentity()),
        },
    };

    private static int Status(object? result) => ((IStatusCodeActionResult)result!).StatusCode ?? 200;

    // ---- the identifier

    [Fact]
    public void TheIdentifier_IsDateTimeEventCodeAndToken()
    {
        var id = TicketIdentity.Build(new DateTime(2026, 8, 11, 17, 0, 0), "Studio-S Wednesday Class!", Token);

        Assert.Equal($"20260811_1700_studio_s_wednesday_class_{Token}", id);
        Assert.Equal(Token, TicketIdentity.TokenOf(id));
    }

    [Fact]
    public void ALongOrEmptyEventPath_StillMakesAValidIdentifier()
    {
        var longId = TicketIdentity.Build(new DateTime(2026, 1, 2, 9, 5, 0), new string('a', 90) + "-end", Token);
        var emptyId = TicketIdentity.Build(new DateTime(2026, 1, 2, 9, 5, 0), "---", Token);

        Assert.True(longId.Length <= 120);
        Assert.Equal(Token, TicketIdentity.TokenOf(longId));
        Assert.StartsWith("20260102_0905_event_", emptyId);
        Assert.Equal(Token, TicketIdentity.TokenOf(emptyId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nounderscore")]
    [InlineData("20260811_1700_class_short")]
    [InlineData("20260811_1700_class_ZZZZZZZZZZZZZZZZZZZZZZZZ")]
    [InlineData("notadate_class_3f9a0c1d5e7b42a6b8c0d1e2f3a4b5c6")]
    public void AMalformedIdentifier_HasNoToken(string? identifier)
    {
        Assert.Null(TicketIdentity.TokenOf(identifier));
    }

    // ---- signing

    private static string Identifier => $"20260811_1700_class_{Token}";

    [Fact]
    public void ASignedCode_VerifiesAndGivesBackTheTicketAndEvent()
    {
        var signer = Configured();
        var payload = signer.Sign(42, Identifier);

        var check = signer.Verify(payload);

        Assert.True(check.Valid);
        Assert.Equal(42, check.EventId);
        Assert.Equal(Identifier, check.TicketIdentifier);
        Assert.Equal(Token, check.TicketCode);
        Assert.StartsWith("TAGT1.42.", payload);
    }

    [Fact]
    public void TheSameTicket_AlwaysGetsTheSameCode_AndDifferentTicketsDiffer()
    {
        var signer = Configured();

        Assert.Equal(signer.Sign(1, Identifier), signer.Sign(1, Identifier));
        Assert.NotEqual(signer.Sign(1, Identifier), signer.Sign(2, Identifier));
        Assert.NotEqual(signer.Sign(1, Identifier), signer.Sign(1, Identifier.Replace("1700", "1800", StringComparison.Ordinal)));
    }

    [Fact]
    public void AnyChangeToACode_IsCaught()
    {
        var signer = Configured();
        var payload = signer.Sign(42, Identifier)!;
        var parts = payload.Split('.');

        string Rebuild(Action<string[]> change) { var copy = (string[])parts.Clone(); change(copy); return string.Join('.', copy); }

        Assert.False(signer.Verify(Rebuild(p => p[1] = "43")).Valid);
        Assert.False(signer.Verify(Rebuild(p => p[2] = p[2].Replace("1700", "1800", StringComparison.Ordinal))).Valid);
        Assert.False(signer.Verify(Rebuild(p => p[4] = (p[4][0] == 'A' ? 'B' : 'A') + p[4][1..])).Valid);
        Assert.False(signer.Verify(Rebuild(p => p[4] = p[4][..^2])).Valid);
        Assert.False(signer.Verify(Rebuild(p => p[0] = "TAGT2")).Valid);
        Assert.False(signer.Verify(Rebuild(p => p[3] = "k9")).Valid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("TAGT1.1.2.3")]
    [InlineData("TAGT1.abc.x_y.k1.sig")]
    [InlineData("TAGT1.0.x.k1.sig")]
    [InlineData("TAGT1.1.2.3.4.5")]
    public void GarbageIsRefused_WithoutAnError(string? payload)
    {
        var check = Configured().Verify(payload);

        Assert.False(check.Valid);
        Assert.False(string.IsNullOrEmpty(check.Reason));
    }

    [Fact]
    public void ACodeSignedWithAnotherKey_IsRefused_EvenUnderTheSameKeyId()
    {
        var forged = Signer("k1", ("k1", Key(9))).Sign(42, Identifier);

        Assert.False(Configured().Verify(forged).Valid);
    }

    [Fact]
    public void RotatingTheKey_KeepsOldTicketsWorking_UntilTheOldKeyIsRemoved()
    {
        var oldPayload = Configured().Sign(42, Identifier);
        var rotated = Signer("k2", ("k1", Key(1)), ("k2", Key(2)));

        Assert.True(rotated.Verify(oldPayload).Valid);
        Assert.Contains(".k2.", rotated.Sign(42, Identifier));
        Assert.True(rotated.Verify(rotated.Sign(42, Identifier)).Valid);

        var retired = Signer("k2", ("k2", Key(2)));
        Assert.False(retired.Verify(oldPayload).Valid);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("k1", 0)]
    [InlineData("missing", 1)]
    public void WithoutAUsableKey_NothingIsSigned(string? active, int keyCount)
    {
        var signer = Signer(active, keyCount == 0 ? Array.Empty<(string, string)>() : new[] { ("k1", Key(1)) });

        Assert.False(signer.IsConfigured);
        Assert.Null(signer.Sign(1, Identifier));
    }

    [Fact]
    public void AShortOrBrokenKey_IsNotUsed()
    {
        Assert.False(Signer("k1", ("k1", Convert.ToBase64String(new byte[16]))).IsConfigured);
        Assert.False(Signer("k1", ("k1", "not base64!!")).IsConfigured);
        Assert.False(Signer("k1", ("k1", "")).IsConfigured);
    }

    [Fact]
    public void AnIdentifierWithADot_CannotBeSigned()
    {
        Assert.Null(Configured().Sign(1, "bad.identifier"));
        Assert.Null(Configured().Sign(1, ""));
    }

    // ---- my tickets

    private static async Task<(DbContextOptions<TAGDBContext> Options, int EventId, int[] TicketIds)> SeedAsync(string name, bool recurring = false)
    {
        var options = CreateOptions($"ticketqr-{name}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = VenueId, Name = "Test Hall", AddressID = AddressId, IsPublished = true }, OwnerId);
        await using var seed = new TAGDBContext(options);
        var start = new DateTime(2027, 8, 11, 17, 0, 0, DateTimeKind.Utc);
        var @event = new Event
        {
            Title = "Class", Title_Plaintext = "Wednesday Class", Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co",
            Path = "wednesday-class", VenueID = VenueId, StartTime = start, EndTime = start.AddHours(2), Doors = start,
            StatusID = EventStatus.Published, MaxOccupancy = 20,
        };
        seed.Events.Add(@event);
        await seed.SaveChangesAsync();
        var type = new EventTicketType { EventID = @event.EventID, Name = "General", Quantity = 20, PriceCents = 0 };
        seed.EventTicketTypes.Add(type);
        await seed.SaveChangesAsync();

        EventTicket Make(int owner, string token, EventTicketStatus status = EventTicketStatus.Active) => new()
        {
            EventID = @event.EventID, EventTicketTypeID = type.EventTicketTypeID, OwnerUserID = owner, TicketCode = token, Status = status,
            AttendeeName = "Buyer", TicketIdentifier = TicketIdentity.Build(start, "wednesday-class", token),
        };

        var tickets = new[]
        {
            Make(BuyerA, "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1"),
            Make(BuyerA, "a2a2a2a2a2a2a2a2a2a2a2a2a2a2a2a2", EventTicketStatus.Cancelled),
            Make(BuyerA, "a3a3a3a3a3a3a3a3a3a3a3a3a3a3a3a3", EventTicketStatus.Used),
            Make(BuyerB, "b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1"),
        };
        seed.EventTickets.AddRange(tickets);
        await seed.SaveChangesAsync();
        return (options, @event.EventID, tickets.Select(t => t.EventTicketID).ToArray());
    }

    private static MyTicketsController Mine(TAGDBContext context, int? user, TicketQrSigner? signer = null) =>
        new(context, signer ?? Configured()) { ControllerContext = ContextFor(user) };

    private static IEnumerable<object> Items(object value, string name) => ((System.Collections.IEnumerable)Prop(value, name)!).Cast<object>();

    [Fact]
    public async Task MyTickets_ListsOnlyMine_AllStatuses_WithTheirEvent()
    {
        var (options, _, _) = await SeedAsync(nameof(MyTickets_ListsOnlyMine_AllStatuses_WithTheirEvent));
        await using var context = new TAGDBContext(options);

        var ok = Assert.IsType<OkObjectResult>(await Mine(context, BuyerA).GetMine());
        var rows = Items(ok.Value!, "Tickets").ToList();

        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal("Wednesday Class", Prop(Prop(r, "Event")!, "Title")));
        Assert.Equal(new[] { "Active", "Cancelled", "Used" }, rows.Select(r => (string)Prop(r, "Status")!).OrderBy(s => s));
        Assert.All(rows, r => Assert.Null(Prop(r, "QrPayload")));
        Assert.Equal(true, Prop(ok.Value!, "QrAvailable"));
    }

    [Fact]
    public async Task MyTickets_CanBeNarrowedToOneOrder()
    {
        var (options, _, _) = await SeedAsync(nameof(MyTickets_CanBeNarrowedToOneOrder));
        await using (var seed = new TAGDBContext(options))
        {
            var order = new Order { UserId = BuyerA, OrderNumber = "TAG-1", Items = { new OrderItem { EventTicketTypeId = 1, Quantity = 1 } } };
            seed.Orders.Add(order);
            await seed.SaveChangesAsync();
            seed.EventTickets.First(t => t.TicketCode.StartsWith("a1")).OrderItemID = order.Items.Single().Id;
            await seed.SaveChangesAsync();
            Assert.True(order.Id > 0);
        }

        await using var context = new TAGDBContext(options);
        var orderId = (await context.Orders.AsNoTracking().SingleAsync()).Id;

        var ok = Assert.IsType<OkObjectResult>(await Mine(context, BuyerA).GetMine(orderId));

        Assert.Single(Items(ok.Value!, "Tickets"));
    }

    [Fact]
    public async Task ATicketDetail_HasASignedCode_ThatVerifies()
    {
        var (options, eventId, ids) = await SeedAsync(nameof(ATicketDetail_HasASignedCode_ThatVerifies));
        await using var context = new TAGDBContext(options);

        var ok = Assert.IsType<OkObjectResult>(await Mine(context, BuyerA).GetOne(ids[0]));
        var payload = (string)Prop(ok.Value!, "QrPayload")!;
        var check = Configured().Verify(payload);

        Assert.True(check.Valid);
        Assert.Equal(eventId, check.EventId);
        Assert.Equal((string)Prop(ok.Value!, "TicketIdentifier")!, check.TicketIdentifier);
        Assert.Equal("a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", check.TicketCode);
        Assert.Equal("Wednesday Class", Prop(Prop(ok.Value!, "Event")!, "Title"));
    }

    [Fact]
    public async Task OnlyActiveTickets_GetACode()
    {
        var (options, _, ids) = await SeedAsync(nameof(OnlyActiveTickets_GetACode));
        await using var context = new TAGDBContext(options);

        var cancelled = Assert.IsType<OkObjectResult>(await Mine(context, BuyerA).GetOne(ids[1]));
        var used = Assert.IsType<OkObjectResult>(await Mine(context, BuyerA).GetOne(ids[2]));

        Assert.Null(Prop(cancelled.Value!, "QrPayload"));
        Assert.Null(Prop(used.Value!, "QrPayload"));
    }

    [Fact]
    public async Task SomeoneElsesTicket_IsNotFound_NotForbidden()
    {
        var (options, _, ids) = await SeedAsync(nameof(SomeoneElsesTicket_IsNotFound_NotForbidden));
        await using var context = new TAGDBContext(options);

        Assert.Equal(404, Status(await Mine(context, BuyerA).GetOne(ids[3])));
        Assert.Equal(404, Status(await Mine(context, BuyerA).GetOne(99999)));
        Assert.Equal(404, Status(await Mine(context, OwnerId).GetOne(ids[0])));
    }

    [Fact]
    public async Task AnonymousVisitors_CannotSeeTickets()
    {
        var (options, _, ids) = await SeedAsync(nameof(AnonymousVisitors_CannotSeeTickets));
        await using var context = new TAGDBContext(options);

        Assert.Equal(401, Status(await Mine(context, null).GetMine()));
        Assert.Equal(401, Status(await Mine(context, null).GetOne(ids[0])));
    }

    [Fact]
    public async Task WithoutASigningKey_TicketsStillShow_ButHaveNoCode()
    {
        var (options, _, ids) = await SeedAsync(nameof(WithoutASigningKey_TicketsStillShow_ButHaveNoCode));
        await using var context = new TAGDBContext(options);
        var none = Signer(null);

        var ok = Assert.IsType<OkObjectResult>(await Mine(context, BuyerA, none).GetOne(ids[0]));

        Assert.Null(Prop(ok.Value!, "QrPayload"));
        Assert.Equal(false, Prop(ok.Value!, "QrAvailable"));
        Assert.NotNull(Prop(ok.Value!, "TicketIdentifier"));
    }

    // ---- issuing

    [Fact]
    public async Task TicketsBoughtThroughCheckout_GetAnIdentifier_WithTheirDateAndToken()
    {
        var options = CreateOptions($"ticketqr-{nameof(TicketsBoughtThroughCheckout_GetAnIdentifier_WithTheirDateAndToken)}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = VenueId, Name = "Hall", AddressID = AddressId, IsPublished = true }, OwnerId);
        int typeId;
        int dateId;
        var start = DateTime.UtcNow.Date.AddDays(30).AddHours(18);
        await using (var seed = new TAGDBContext(options))
        {
            var @event = new Event
            {
                Title = "Class", Title_Plaintext = "Class", Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co",
                Path = "pottery-class", VenueID = VenueId, StartTime = start, EndTime = start.AddHours(2), Doors = start, StatusID = EventStatus.Published, RecurrenceRule = "{}",
            };
            seed.Events.Add(@event);
            await seed.SaveChangesAsync();
            var type = new EventTicketType { EventID = @event.EventID, Name = "General", Quantity = 10 };
            seed.EventTicketTypes.Add(type);
            var second = new EventOccurrence { EventID = @event.EventID, OriginalStart = start.AddDays(7), StartTime = start.AddDays(7), EndTime = start.AddDays(7).AddHours(2), Doors = start.AddDays(7) };
            seed.EventOccurrences.Add(second);
            await seed.SaveChangesAsync();
            typeId = type.EventTicketTypeID;
            dateId = second.EventOccurrenceID;
        }

        await using (var context = new TAGDBContext(options))
        {
            var cart = new TicketCartController(context) { ControllerContext = ContextFor(BuyerA) };
            Assert.Equal(200, Status(await cart.AddTicket(new TicketCartRequest { EventTicketTypeId = typeId, OccurrenceId = dateId, Quantity = 3 })));
            var orders = new OrderController(context, new Mock<IModernTreasuryLedgerService>().Object) { ControllerContext = ContextFor(BuyerA) };
            Assert.Equal(200, Status(await orders.PlaceOrder(new OrderController.PlaceOrderRequest { UserId = BuyerA })));
        }

        await using var check = new TAGDBContext(options);
        var tickets = await check.EventTickets.AsNoTracking().ToListAsync();
        Assert.Equal(3, tickets.Count);
        Assert.Equal(3, tickets.Select(t => t.TicketIdentifier).Distinct().Count());
        var expectedDate = start.AddDays(7).ToString("yyyyMMdd_HHmm", System.Globalization.CultureInfo.InvariantCulture);
        Assert.All(tickets, t =>
        {
            Assert.Matches(new Regex($"^{expectedDate}_pottery_class_[a-f0-9]{{32}}$"), t.TicketIdentifier);
            Assert.Equal(t.TicketCode, TicketIdentity.TokenOf(t.TicketIdentifier));
        });
    }
}
