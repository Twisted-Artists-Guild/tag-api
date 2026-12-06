using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Integrations.ModernTreasury;
using TAGWEBAPI.Integrations.Payments;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #440: secure paid ticket checkout, refunds, fees and the ledger.
public class PaidTicketCheckoutTests
{
    private const int OwnerId = 10;
    private const int Buyer = 21;
    private const int OtherBuyer = 22;
    private const int VenueId = 1;
    private const string Secret = "whsec_test";
    private static readonly DateTime Now = new(2027, 8, 1, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    private sealed class FakeGateway : IPaymentGateway
    {
        public Dictionary<string, GatewayIntent> Intents { get; } = new();
        public List<(string Intent, long Amount, string Key)> Refunds { get; } = new();
        public bool FailRefunds { get; set; }
        public bool Configured { get; set; } = true;
        public bool IsConfigured => Configured;

        public Task<GatewayIntent> CreateIntentAsync(long amountCents, string currency, IReadOnlyDictionary<string, string> metadata, string idempotencyKey, CancellationToken cancellationToken)
        {
            var intent = new GatewayIntent($"pi_{Intents.Count + 1}", "requires_payment_method", amountCents, currency, "secret", metadata["userId"], 0);
            Intents[intent.Id] = intent;
            return Task.FromResult(intent);
        }

        public Task<GatewayIntent?> GetIntentAsync(string intentId, CancellationToken cancellationToken) =>
            Task.FromResult(Intents.TryGetValue(intentId, out var i) ? i : null);

        public Task<GatewayRefund> RefundAsync(string intentId, long amountCents, string idempotencyKey, CancellationToken cancellationToken)
        {
            if (FailRefunds) throw new HttpRequestException("down");
            Refunds.Add((intentId, amountCents, idempotencyKey));
            return Task.FromResult(new GatewayRefund("re_1", "succeeded", amountCents));
        }

        public void Pay(string id, int fee = 0) => Intents[id] = Intents[id] with { Status = "succeeded", ProcessorFeeCents = fee };

        public void Change(string id, Func<GatewayIntent, GatewayIntent> change) => Intents[id] = change(Intents[id]);
    }

    private static ControllerContext ContextFor(int userId) => new()
    {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "test")) },
    };

    private static int Status(object? result) => result switch
    {
        IStatusCodeActionResult code => code.StatusCode ?? 200,
        _ => throw new InvalidOperationException($"Unexpected {result?.GetType().Name}"),
    };

    private sealed class Rig
    {
        public DbContextOptions<TAGDBContext> Options { get; init; } = null!;
        public FakeGateway Gateway { get; } = new();
        public Mock<IModernTreasuryLedgerService> Ledger { get; } = new();
        public int TypeId { get; init; }
        public int EventId { get; init; }

        public TAGDBContext Db() => new(Options);

        public async Task<int> AddToCartAsync(int user, int quantity)
        {
            await using var db = Db();
            return Status(await new TicketCartController(db) { ControllerContext = ContextFor(user) }.AddTicket(new TicketCartRequest { EventTicketTypeId = TypeId, Quantity = quantity }));
        }

        public async Task<int> HoldAsync(int user)
        {
            await using var db = Db();
            return Status(await new TicketCartController(db) { ControllerContext = ContextFor(user) }.StartCheckout());
        }

        public async Task<(int Status, string? IntentId, int Amount)> StartPaymentAsync(int user)
        {
            await using var db = Db();
            var result = await new TicketPaymentController(db, Gateway) { ControllerContext = ContextFor(user) }.Start(default);
            return result is OkObjectResult ok
                ? (200, (string)Prop(ok.Value, "PaymentIntentId")!, (int)Prop(ok.Value, "AmountCents")!)
                : (Status(result), null, 0);
        }

        public async Task<(int Status, string? Message)> PlaceAsync(int user, string? intentId)
        {
            await using var db = Db();
            var orders = new OrderController(db, Ledger.Object, null, Gateway) { ControllerContext = ContextFor(user) };
            var result = await orders.PlaceOrder(new OrderController.PlaceOrderRequest { UserId = user, PaymentIntentId = intentId ?? string.Empty });
            return (Status(result), result is ObjectResult { Value: not null } o ? Prop(o.Value, "message") as string : null);
        }

        // Cart, hold, start the payment, and pay it at the provider: ready to place the order.
        public async Task<string> ReadyToPlaceAsync(int user, int quantity, int fee = 0)
        {
            Assert.Equal(200, await AddToCartAsync(user, quantity));
            Assert.Equal(200, await HoldAsync(user));
            var (status, id, _) = await StartPaymentAsync(user);
            Assert.Equal(200, status);
            Gateway.Pay(id!, fee);
            return id!;
        }

        public async Task<List<EventTicket>> TicketsAsync()
        {
            await using var db = Db();
            return await db.EventTickets.AsNoTracking().OrderBy(t => t.EventTicketID).ToListAsync();
        }

        public async Task<TicketPayment> PaymentAsync(string id)
        {
            await using var db = Db();
            return await db.TicketPayments.AsNoTracking().SingleAsync(p => p.PaymentIntentID == id);
        }
    }

    private static async Task<Rig> NewRigAsync(string name, int price = 2500, int quantity = 10, bool artistEvent = false)
    {
        var options = CreateOptions($"paid-{name}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = VenueId, Name = "Hall", AddressID = 1, IsPublished = true }, OwnerId);
        await using var seed = new TAGDBContext(options);
        seed.NextAuthUsers.AddRange(new NextAuthUser { Id = Buyer, Name = "Alex" }, new NextAuthUser { Id = OtherBuyer, Name = "Sam" });
        var start = Now.AddDays(30);
        var @event = new Event
        {
            Title = "Gala", Title_Plaintext = "Gala", Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co", Path = $"gala-{Guid.NewGuid():N}",
            VenueID = VenueId, StartTime = start, EndTime = start.AddHours(2), Doors = start, StatusID = EventStatus.Published, ArtistID = artistEvent ? 5 : null,
        };
        seed.Events.Add(@event);
        await seed.SaveChangesAsync();
        var type = new EventTicketType { EventID = @event.EventID, Name = "General", Quantity = quantity, PriceCents = price };
        seed.EventTicketTypes.Add(type);
        await seed.SaveChangesAsync();
        return new Rig { Options = options, TypeId = type.EventTicketTypeID, EventId = @event.EventID };
    }

    // ---- fees

    [Theory]
    [InlineData(100, new[] { 3000, 1000, 1000 }, new[] { 60, 20, 20 })]
    [InlineData(10, new[] { 1, 1, 1 }, new[] { 4, 3, 3 })]
    [InlineData(0, new[] { 500 }, new[] { 0 })]
    [InlineData(50, new[] { 0, 0 }, new[] { 0, 0 })]
    public void TheProcessorFeeIsSplitExactlyAcrossTheLines(int fee, int[] grosses, int[] expected)
    {
        var parts = TicketPricing.AllocateProcessorFee(fee, grosses);
        Assert.Equal(expected, parts);
        if (grosses.Sum() > 0) Assert.Equal(fee, parts.Sum());
    }

    // ---- starting a payment

    [Fact]
    public async Task ThePaymentIsPricedFromTheDatabaseAndNeedsAHold()
    {
        var rig = await NewRigAsync("price");
        Assert.Equal(200, await rig.AddToCartAsync(Buyer, 2));
        Assert.Equal(409, (await rig.StartPaymentAsync(Buyer)).Status);
        Assert.Equal(200, await rig.HoldAsync(Buyer));
        var (status, id, amount) = await rig.StartPaymentAsync(Buyer);
        Assert.Equal(200, status);
        Assert.Equal(5000, amount);
        Assert.Equal(5000, rig.Gateway.Intents[id!].AmountCents);
        var payment = await rig.PaymentAsync(id!);
        Assert.Equal(Buyer, payment.UserID);
        Assert.Equal(TicketPaymentStatus.Created, payment.Status);
    }

    [Fact]
    public async Task FreeCartsAndUnconfiguredPaymentsAreRefused()
    {
        var free = await NewRigAsync("free", price: 0);
        await free.AddToCartAsync(Buyer, 1);
        await free.HoldAsync(Buyer);
        Assert.Equal(400, (await free.StartPaymentAsync(Buyer)).Status);

        var off = await NewRigAsync("off");
        off.Gateway.Configured = false;
        await off.AddToCartAsync(Buyer, 1);
        await off.HoldAsync(Buyer);
        Assert.Equal(503, (await off.StartPaymentAsync(Buyer)).Status);
    }

    // ---- placing the order

    [Fact]
    public async Task AVerifiedPaymentIssuesTicketsRecordsFeesAndPostsTheLedgerToTheVenue()
    {
        var rig = await NewRigAsync("happy");
        var id = await rig.ReadyToPlaceAsync(Buyer, 2, fee: 175);
        var placed = await rig.PlaceAsync(Buyer, id);
        Assert.Equal(200, placed.Status);
        Assert.Equal(2, (await rig.TicketsAsync()).Count);

        await using var db = rig.Db();
        var order = await db.Orders.SingleAsync();
        Assert.Equal(5000, order.TotalCents);
        Assert.Equal(id, order.StripePaymentIntentId);
        var tx = await db.EventTicketTransactions.SingleAsync();
        Assert.Equal(5000, tx.GrossCents);
        Assert.Equal(325, tx.PlatformFeeCents);
        Assert.Equal(175, tx.ProcessorFeeCents);
        Assert.Equal(4500, tx.NetCents);
        Assert.Equal("Venue", tx.OwnerType);
        var payment = await rig.PaymentAsync(id);
        Assert.Equal(TicketPaymentStatus.Fulfilled, payment.Status);
        Assert.Equal(LedgerPostStatus.Posted, payment.LedgerStatus);
        rig.Ledger.Verify(l => l.PostStripeEventAsync(It.Is<StripeEventAccountingRequest>(r => r.SellerType == "vendor" && r.SellerAccountId == "venue_1" && r.AmountTotalCents == 5000 && r.PlatformFeeCents == 325 && r.StripeFeeCents == 175), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnArtistEventPostsTheLedgerToTheArtist()
    {
        var rig = await NewRigAsync("artist", artistEvent: true);
        var id = await rig.ReadyToPlaceAsync(Buyer, 1);
        Assert.Equal(200, (await rig.PlaceAsync(Buyer, id)).Status);
        rig.Ledger.Verify(l => l.PostStripeEventAsync(It.Is<StripeEventAccountingRequest>(r => r.SellerType == "artist" && r.SellerAccountId == "5"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NoPaymentOrAnUnpaidOrForeignOrUnknownPaymentGetsNoTickets()
    {
        var rig = await NewRigAsync("refuse");
        Assert.Equal(200, await rig.AddToCartAsync(Buyer, 1));
        Assert.Equal(200, await rig.HoldAsync(Buyer));
        Assert.Equal(402, (await rig.PlaceAsync(Buyer, null)).Status);
        Assert.Equal(404, (await rig.PlaceAsync(Buyer, "pi_unknown")).Status);

        var (_, id, _) = await rig.StartPaymentAsync(Buyer);
        Assert.Equal(402, (await rig.PlaceAsync(Buyer, id)).Status);

        rig.Gateway.Pay(id!);
        await rig.AddToCartAsync(OtherBuyer, 1);
        Assert.Equal(404, (await rig.PlaceAsync(OtherBuyer, id)).Status);
        Assert.Empty(await rig.TicketsAsync());
    }

    [Fact]
    public async Task APaymentCannotBeReused()
    {
        var rig = await NewRigAsync("replay");
        var id = await rig.ReadyToPlaceAsync(Buyer, 1);
        Assert.Equal(200, (await rig.PlaceAsync(Buyer, id)).Status);

        Assert.Equal(200, await rig.AddToCartAsync(Buyer, 1));
        Assert.Equal(200, await rig.HoldAsync(Buyer));
        Assert.Equal(409, (await rig.PlaceAsync(Buyer, id)).Status);
        Assert.Single(await rig.TicketsAsync());
    }

    [Fact]
    public async Task APaymentThatDoesNotMatchWhatWasStartedIsRefused()
    {
        var less = await NewRigAsync("less");
        var id = await less.ReadyToPlaceAsync(Buyer, 2);
        less.Gateway.Change(id, i => i with { AmountCents = 100 });
        Assert.Equal(409, (await less.PlaceAsync(Buyer, id)).Status);
        Assert.Empty(await less.TicketsAsync());

        var wrongBuyer = await NewRigAsync("wrongbuyer");
        var id2 = await wrongBuyer.ReadyToPlaceAsync(Buyer, 1);
        wrongBuyer.Gateway.Change(id2, i => i with { UserId = OtherBuyer.ToString() });
        Assert.Equal(409, (await wrongBuyer.PlaceAsync(Buyer, id2)).Status);
        Assert.Empty(await wrongBuyer.TicketsAsync());
    }

    [Fact]
    public async Task ChangingTheCartAfterPayingRefundsThePayment()
    {
        var rig = await NewRigAsync("changed");
        var id = await rig.ReadyToPlaceAsync(Buyer, 1);
        Assert.Equal(200, await rig.AddToCartAsync(Buyer, 1));
        var placed = await rig.PlaceAsync(Buyer, id);
        Assert.Equal(409, placed.Status);
        Assert.Contains("refunded", placed.Message);
        Assert.Equal(2500, rig.Gateway.Refunds.Single().Amount);
        Assert.Equal(TicketPaymentStatus.Refunded, (await rig.PaymentAsync(id)).Status);
        Assert.Empty(await rig.TicketsAsync());
    }

    [Fact]
    public async Task IfTheSeatsAreGoneAfterPayingThePaymentIsRefunded()
    {
        var rig = await NewRigAsync("gone", quantity: 1);
        var id = await rig.ReadyToPlaceAsync(Buyer, 1);
        await using (var db = rig.Db())
        {
            db.EventTicketHolds.RemoveRange(db.EventTicketHolds);
            var inventory = await db.EventTicketInventory.SingleAsync();
            inventory.Held = 0;
            inventory.Sold = 1;
            await db.SaveChangesAsync();
        }

        var placed = await rig.PlaceAsync(Buyer, id);
        Assert.Equal(409, placed.Status);
        Assert.Contains("refunded", placed.Message);
        Assert.Equal(TicketPaymentStatus.Refunded, (await rig.PaymentAsync(id)).Status);
        Assert.Empty(await rig.TicketsAsync());
    }

    [Fact]
    public async Task ALedgerFailureIsRecordedNotLostAndCanBeRetried()
    {
        var rig = await NewRigAsync("ledger");
        rig.Ledger.Setup(l => l.PostStripeEventAsync(It.IsAny<StripeEventAccountingRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("treasury down"));
        var id = await rig.ReadyToPlaceAsync(Buyer, 1);
        Assert.Equal(200, (await rig.PlaceAsync(Buyer, id)).Status);
        Assert.Single(await rig.TicketsAsync());
        var failed = await rig.PaymentAsync(id);
        Assert.Equal(LedgerPostStatus.Failed, failed.LedgerStatus);
        Assert.Contains("treasury down", failed.LedgerError);

        rig.Ledger.Reset();
        await using var db = rig.Db();
        Assert.True(await new TicketCheckout(db, null, rig.Gateway, rig.Ledger.Object).PostLedgerAsync(failed.TicketPaymentID));
        Assert.Equal(LedgerPostStatus.Posted, (await rig.PaymentAsync(id)).LedgerStatus);
    }

    // ---- refunds

    [Fact]
    public async Task CancellingAPaidTicketRefundsItReleasesTheSeatAndRecordsTheAmount()
    {
        var rig = await NewRigAsync("refund");
        var id = await rig.ReadyToPlaceAsync(Buyer, 2);
        await rig.PlaceAsync(Buyer, id);
        var ticket = (await rig.TicketsAsync())[0];

        await using (var db = rig.Db())
        {
            var controller = new EventTicketController(db, rig.Gateway) { ControllerContext = ContextFor(OwnerId) };
            var result = Assert.IsType<OkObjectResult>(await controller.CancelTicket(rig.EventId, ticket.EventTicketID));
            Assert.True((bool)Prop(result.Value, "Refunded")!);
            Assert.Equal(2500, (int)Prop(result.Value, "RefundedCents")!);
        }

        Assert.Equal((id, 2500L), (rig.Gateway.Refunds.Single().Intent, rig.Gateway.Refunds.Single().Amount));
        await using var check = rig.Db();
        Assert.Equal(EventTicketStatus.Refunded, (await check.EventTickets.SingleAsync(t => t.EventTicketID == ticket.EventTicketID)).Status);
        var tx = await check.EventTicketTransactions.SingleAsync();
        Assert.Equal((1, 2500), (tx.RefundedQuantity, tx.RefundedCents));
        Assert.Equal(1, (await check.EventTicketInventory.SingleAsync()).Sold);
    }

    [Fact]
    public async Task AFailedRefundLeavesTheTicketAlone()
    {
        var rig = await NewRigAsync("refundfail");
        var id = await rig.ReadyToPlaceAsync(Buyer, 1);
        await rig.PlaceAsync(Buyer, id);
        var ticket = (await rig.TicketsAsync()).Single();
        rig.Gateway.FailRefunds = true;

        await using var db = rig.Db();
        var controller = new EventTicketController(db, rig.Gateway) { ControllerContext = ContextFor(OwnerId) };
        Assert.Equal(502, Status(await controller.CancelTicket(rig.EventId, ticket.EventTicketID)));
        await using var check = rig.Db();
        Assert.Equal(EventTicketStatus.Active, (await check.EventTickets.SingleAsync()).Status);
        Assert.Equal(1, (await check.EventTicketInventory.SingleAsync()).Sold);
    }

    // ---- the webhook

    private static string Sign(string body, DateTime at, string secret = Secret)
    {
        var timestamp = new DateTimeOffset(at).ToUnixTimeSeconds();
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return $"t={timestamp},v1={Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{timestamp}.{body}"))).ToLowerInvariant()}";
    }

    [Fact]
    public void WebhookSignaturesAreChecked()
    {
        const string body = "{\"a\":1}";
        Assert.True(StripeWebhookVerifier.Verify(body, Sign(body, Now), Secret, Now));
        Assert.False(StripeWebhookVerifier.Verify(body + " ", Sign(body, Now), Secret, Now));
        Assert.False(StripeWebhookVerifier.Verify(body, Sign(body, Now, "other"), Secret, Now));
        Assert.False(StripeWebhookVerifier.Verify(body, Sign(body, Now.AddMinutes(-10)), Secret, Now));
        Assert.False(StripeWebhookVerifier.Verify(body, null, Secret, Now));
        Assert.False(StripeWebhookVerifier.Verify(body, Sign(body, Now), null, Now));
    }

    private static async Task<int> WebhookAsync(Rig rig, string body, string? signature)
    {
        await using var db = rig.Db();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Stripe:WebhookSecret"] = Secret }).Build();
        var http = new DefaultHttpContext();
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        if (signature != null) http.Request.Headers["Stripe-Signature"] = signature;
        var controller = new TicketPaymentWebhookController(db, rig.Gateway, rig.Ledger.Object, configuration, null, new FixedTime(Now)) { ControllerContext = new ControllerContext { HttpContext = http } };
        return Status(await controller.Receive(default));
    }

    private static string SucceededBody(string id) => $"{{\"type\":\"payment_intent.succeeded\",\"data\":{{\"object\":{{\"id\":\"{id}\"}}}}}}";

    [Fact]
    public async Task AVerifiedWebhookIssuesTheTicketsOnceAndABadOneDoesNothing()
    {
        var rig = await NewRigAsync("webhook");
        var id = await rig.ReadyToPlaceAsync(Buyer, 2);
        var body = SucceededBody(id);

        Assert.Equal(400, await WebhookAsync(rig, body, null));
        Assert.Equal(400, await WebhookAsync(rig, body, Sign(body, Now, "wrong")));
        Assert.Empty(await rig.TicketsAsync());

        Assert.Equal(200, await WebhookAsync(rig, body, Sign(body, Now)));
        Assert.Equal(2, (await rig.TicketsAsync()).Count);
        Assert.Equal(TicketPaymentStatus.Fulfilled, (await rig.PaymentAsync(id)).Status);

        Assert.Equal(200, await WebhookAsync(rig, body, Sign(body, Now)));
        Assert.Equal(2, (await rig.TicketsAsync()).Count);
    }

    [Fact]
    public async Task AWebhookForAPaymentThatNeverSucceededIssuesNothing()
    {
        var rig = await NewRigAsync("webhookunpaid");
        await rig.AddToCartAsync(Buyer, 1);
        await rig.HoldAsync(Buyer);
        var (_, id, _) = await rig.StartPaymentAsync(Buyer);
        var body = SucceededBody(id!);
        Assert.Equal(200, await WebhookAsync(rig, body, Sign(body, Now)));
        Assert.Empty(await rig.TicketsAsync());
    }
}
