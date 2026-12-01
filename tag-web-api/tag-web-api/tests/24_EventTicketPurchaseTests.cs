using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Integrations.ModernTreasury;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #424: ticket lines in the cart, holds, per-date inventory, free ticket orders, cancelling tickets, and the
// sign-in checks on the cart and order endpoints.
public class EventTicketPurchaseTests
{
    private const int StaffId = 1;
    private const int OwnerId = 10;
    private const int BuyerA = 21;
    private const int BuyerB = 22;
    private const int VenueId = 1;

    private static ClaimsPrincipal Principal(int? userId) => new(userId.HasValue
        ? new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) }, "test")
        : new ClaimsIdentity());

    private static ControllerContext ContextFor(int? userId) => new() { HttpContext = new DefaultHttpContext { User = Principal(userId) } };

    private static TicketCartController Cart(TAGDBContext c, int? user) => new(c) { ControllerContext = ContextFor(user) };

    private static CartController Merch(TAGDBContext c, int? user) => new(c) { ControllerContext = ContextFor(user) };

    private static EventTicketController Tickets(TAGDBContext c, int? user) => new(c) { ControllerContext = ContextFor(user) };

    private static OrderController Orders(TAGDBContext c, int? user) => new(c, new Mock<IModernTreasuryLedgerService>().Object) { ControllerContext = ContextFor(user) };

    private static int Status(object? result) => result switch
    {
        IStatusCodeActionResult code => code.StatusCode ?? 200,
        _ => throw new InvalidOperationException($"Unexpected result {result?.GetType().Name}"),
    };

    private sealed record Seed(DbContextOptions<TAGDBContext> Options, int EventId, int TypeId, int[] Dates);

    private static async Task<Seed> SeedAsync(string name, int quantity = 5, int price = 0, bool recurring = false, int capacity = 0, int maxPerOrder = 10)
    {
        var options = CreateOptions($"ticketbuy-{name}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = VenueId, Name = "Hall", AddressID = AddressId, IsPublished = true }, OwnerId, StaffId);
        await using var seed = new TAGDBContext(options);
        seed.NextAuthUsers.AddRange(new NextAuthUser { Id = BuyerA, Name = "Alex Buyer" }, new NextAuthUser { Id = BuyerB, Name = "Sam Buyer" });
        var start = DateTime.UtcNow.AddDays(30);
        var @event = new Event
        {
            Title = "Class", Title_Plaintext = "Class", Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co",
            Path = $"class-{Guid.NewGuid():N}", VenueID = VenueId, StartTime = start, EndTime = start.AddHours(2), Doors = start,
            StatusID = EventStatus.Published, MaxOccupancy = capacity, RecurrenceRule = recurring ? "{}" : null,
        };
        seed.Events.Add(@event);
        await seed.SaveChangesAsync();
        var type = new EventTicketType { EventID = @event.EventID, Name = "General", Quantity = quantity, PriceCents = price, MaxPerOrder = maxPerOrder };
        seed.EventTicketTypes.Add(type);
        var dates = new List<EventOccurrence>();
        if (recurring)
        {
            for (var i = 0; i < 2; i++)
            {
                var s = start.AddDays(7 * i);
                dates.Add(new EventOccurrence { EventID = @event.EventID, OriginalStart = s, StartTime = s, EndTime = s.AddHours(2), Doors = s });
            }

            seed.EventOccurrences.AddRange(dates);
        }

        await seed.SaveChangesAsync();
        return new Seed(options, @event.EventID, type.EventTicketTypeID, dates.Select(d => d.EventOccurrenceID).ToArray());
    }

    private static async Task<int> AddAsync(Seed s, int user, int quantity, int? occurrence = null)
    {
        await using var context = new TAGDBContext(s.Options);
        return Status(await Cart(context, user).AddTicket(new TicketCartRequest { EventTicketTypeId = s.TypeId, OccurrenceId = occurrence, Quantity = quantity }));
    }

    private static async Task<int> StartAsync(Seed s, int user)
    {
        await using var context = new TAGDBContext(s.Options);
        return Status(await Cart(context, user).StartCheckout());
    }

    private static async Task<(int Status, OrderResultView? View)> PlaceAsync(Seed s, int user)
    {
        await using var context = new TAGDBContext(s.Options);
        var result = await Orders(context, user).PlaceOrder(new OrderController.PlaceOrderRequest { UserId = user });
        return (Status(result), result is OkObjectResult ok ? new OrderResultView((int)Prop(ok.Value!, "TicketCount")!) : null);
    }

    private sealed record OrderResultView(int TicketCount);

    private static async Task<List<EventTicket>> IssuedAsync(Seed s)
    {
        await using var context = new TAGDBContext(s.Options);
        return await context.EventTickets.AsNoTracking().OrderBy(t => t.EventTicketID).ToListAsync();
    }

    private static async Task<List<EventTicketInventory>> InventoryAsync(Seed s)
    {
        await using var context = new TAGDBContext(s.Options);
        return await context.EventTicketInventory.AsNoTracking().OrderBy(i => i.OccurrenceID).ToListAsync();
    }

    private static async Task BuyAsync(Seed s, int user, int quantity, int? occurrence = null)
    {
        Assert.Equal(200, await AddAsync(s, user, quantity, occurrence));
        Assert.Equal(200, (await PlaceAsync(s, user)).Status);
    }

    // ---- fees

    [Theory]
    [InlineData(1000, 65, 935)]
    [InlineData(1500, 98, 1402)]
    [InlineData(0, 0, 0)]
    [InlineData(1, 0, 1)]
    public void ThePlatformKeeps6AndAHalfPercent_RoundedToTheCent(int gross, int fee, int net)
    {
        Assert.Equal(fee, TicketPricing.PlatformFeeCents(gross));
        Assert.Equal(net, TicketPricing.NetCents(gross));
        Assert.Equal(Math.Max(net - 30, 0), TicketPricing.NetCents(gross, processorFeeCents: 30));
    }

    // ---- what can go in the cart

    [Fact]
    public async Task AFreeTicket_GoesInTheBuyersCart_AndMergesWithTheSameTicket()
    {
        var s = await SeedAsync(nameof(AFreeTicket_GoesInTheBuyersCart_AndMergesWithTheSameTicket));

        Assert.Equal(200, await AddAsync(s, BuyerA, 2));
        Assert.Equal(200, await AddAsync(s, BuyerA, 1));

        await using var context = new TAGDBContext(s.Options);
        var item = await context.CartItems.AsNoTracking().SingleAsync();
        Assert.Equal(3, item.Quantity);
        Assert.Null(item.ListingId);
        Assert.Equal((await context.Carts.AsNoTracking().SingleAsync()).Id, item.CartId);
        Assert.Equal(BuyerA, (await context.Carts.AsNoTracking().SingleAsync()).UserId);
    }

    [Fact]
    public async Task AnonymousVisitors_CannotUseTheTicketCart()
    {
        var s = await SeedAsync(nameof(AnonymousVisitors_CannotUseTheTicketCart));
        await using var context = new TAGDBContext(s.Options);

        Assert.Equal(401, Status(await Cart(context, null).AddTicket(new TicketCartRequest { EventTicketTypeId = s.TypeId, Quantity = 1 })));
        Assert.Equal(401, Status(await Cart(context, null).GetTickets()));
    }

    [Fact]
    public async Task PaidTickets_AreRefusedUntilThereIsASecureCheckout()
    {
        var s = await SeedAsync(nameof(PaidTickets_AreRefusedUntilThereIsASecureCheckout), price: 1500);

        Assert.Equal(409, await AddAsync(s, BuyerA, 1));
        await using var context = new TAGDBContext(s.Options);
        Assert.Empty(await context.CartItems.ToListAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(11)]
    public async Task TheQuantityMustBeAtLeastOne_AndWithinThePurchaseLimit(int quantity)
    {
        var s = await SeedAsync($"{nameof(TheQuantityMustBeAtLeastOne_AndWithinThePurchaseLimit)}-{quantity}", quantity: 50);

        Assert.Equal(400, await AddAsync(s, BuyerA, quantity));
    }

    [Fact]
    public async Task ThePurchaseLimit_CountsWhatIsAlreadyInTheCart()
    {
        var s = await SeedAsync(nameof(ThePurchaseLimit_CountsWhatIsAlreadyInTheCart), quantity: 50, maxPerOrder: 4);
        await AddAsync(s, BuyerA, 3);

        Assert.Equal(400, await AddAsync(s, BuyerA, 2));
        Assert.Equal(200, await AddAsync(s, BuyerA, 1));
    }

    [Fact]
    public async Task ADraftEventsOrAHiddenTiersTickets_CannotBeBought()
    {
        var s = await SeedAsync(nameof(ADraftEventsOrAHiddenTiersTickets_CannotBeBought));
        await using (var context = new TAGDBContext(s.Options))
        {
            context.EventTicketTypes.Single().Visibility = TicketVisibility.Hidden;
            await context.SaveChangesAsync();
        }

        Assert.Equal(404, await AddAsync(s, BuyerA, 1));

        await using (var context = new TAGDBContext(s.Options))
        {
            context.EventTicketTypes.Single().Visibility = TicketVisibility.Public;
            context.Events.Single().StatusID = EventStatus.Draft;
            await context.SaveChangesAsync();
        }

        Assert.Equal(404, await AddAsync(s, BuyerA, 1));
    }

    [Fact]
    public async Task ATierThatIsNotOnSale_CannotBeBought()
    {
        var s = await SeedAsync(nameof(ATierThatIsNotOnSale_CannotBeBought));
        await using (var context = new TAGDBContext(s.Options))
        {
            context.EventTicketTypes.Single().SalesStart = DateTime.UtcNow.AddDays(2);
            await context.SaveChangesAsync();
        }

        Assert.Equal(409, await AddAsync(s, BuyerA, 1));
    }

    [Fact]
    public async Task ARecurringEventNeedsADate_AndAOneTimeEventRefusesOne()
    {
        var recurring = await SeedAsync(nameof(ARecurringEventNeedsADate_AndAOneTimeEventRefusesOne) + "-r", recurring: true);
        var single = await SeedAsync(nameof(ARecurringEventNeedsADate_AndAOneTimeEventRefusesOne) + "-s");

        Assert.Equal(400, await AddAsync(recurring, BuyerA, 1));
        Assert.Equal(404, await AddAsync(recurring, BuyerA, 1, occurrence: 9999));
        Assert.Equal(200, await AddAsync(recurring, BuyerA, 1, recurring.Dates[0]));
        Assert.Equal(400, await AddAsync(single, BuyerA, 1, occurrence: 5));
    }

    [Fact]
    public async Task ACancelledOrFinishedDate_CannotBeBought()
    {
        var s = await SeedAsync(nameof(ACancelledOrFinishedDate_CannotBeBought), recurring: true);
        await using (var context = new TAGDBContext(s.Options))
        {
            var dates = await context.EventOccurrences.OrderBy(o => o.StartTime).ToListAsync();
            dates[0].Status = OccurrenceStatus.Cancelled;
            dates[1].StartTime = DateTime.UtcNow.AddDays(-5);
            dates[1].EndTime = DateTime.UtcNow.AddDays(-5).AddHours(2);
            await context.SaveChangesAsync();
        }

        Assert.Equal(409, await AddAsync(s, BuyerA, 1, s.Dates[0]));
        Assert.Equal(409, await AddAsync(s, BuyerA, 1, s.Dates[1]));
    }

    [Fact]
    public async Task ACartHoldsTicketsOrMerchandise_NotBoth()
    {
        var s = await SeedAsync(nameof(ACartHoldsTicketsOrMerchandise_NotBoth));
        await AddAsync(s, BuyerA, 1);
        await using var context = new TAGDBContext(s.Options);

        var merch = await Merch(context, BuyerA).AddToCart(new CartController.AddItemRequest { UserId = BuyerA, ListingId = 7, Quantity = 1 });

        Assert.Equal(409, Status(merch));

        await using var other = new TAGDBContext(s.Options);
        other.CartItems.RemoveRange(other.CartItems);
        other.CartItems.Add(new CartItem { CartId = (await other.Carts.SingleAsync()).Id, ListingId = 7, Quantity = 1 });
        await other.SaveChangesAsync();
        Assert.Equal(409, await AddAsync(s, BuyerA, 1));
    }

    [Fact]
    public async Task TheCartListsTheTicketsWithTheirEvent()
    {
        var s = await SeedAsync(nameof(TheCartListsTheTicketsWithTheirEvent));
        await AddAsync(s, BuyerA, 2);
        await using var context = new TAGDBContext(s.Options);

        var ok = Assert.IsType<OkObjectResult>(await Cart(context, BuyerA).GetTickets());
        var line = ((System.Collections.IEnumerable)Prop(ok.Value!, "Lines")!).Cast<object>().Single();

        Assert.Equal("Class", Prop(line, "EventTitle"));
        Assert.Equal("General", Prop(line, "TicketName"));
        Assert.Equal(2, Prop(line, "Quantity"));
        Assert.Equal(true, Prop(line, "Valid"));
    }

    [Fact]
    public async Task UpdatingToZeroRemovesTheTicket()
    {
        var s = await SeedAsync(nameof(UpdatingToZeroRemovesTheTicket));
        await AddAsync(s, BuyerA, 2);
        await using var context = new TAGDBContext(s.Options);

        Assert.Equal(200, Status(await Cart(context, BuyerA).UpdateTicket(new TicketCartRequest { EventTicketTypeId = s.TypeId, Quantity = 0 })));
        Assert.Empty(await context.CartItems.ToListAsync());
    }

    // ---- holds, selling and overselling

    [Fact]
    public async Task StartingCheckout_HoldsTheTickets_ForFifteenMinutes()
    {
        var s = await SeedAsync(nameof(StartingCheckout_HoldsTheTickets_ForFifteenMinutes));
        await AddAsync(s, BuyerA, 3);

        Assert.Equal(200, await StartAsync(s, BuyerA));

        var inventory = Assert.Single(await InventoryAsync(s));
        Assert.Equal(3, inventory.Held);
        Assert.Equal(0, inventory.Sold);
        await using var context = new TAGDBContext(s.Options);
        var hold = await context.EventTicketHolds.AsNoTracking().SingleAsync();
        Assert.InRange((hold.ExpiresAt - DateTime.UtcNow).TotalMinutes, 14, 15.1);
    }

    [Fact]
    public async Task StartingCheckoutAgain_ReplacesTheHold_AndNeverDoubleHolds()
    {
        var s = await SeedAsync(nameof(StartingCheckoutAgain_ReplacesTheHold_AndNeverDoubleHolds));
        await AddAsync(s, BuyerA, 3);

        await StartAsync(s, BuyerA);
        await StartAsync(s, BuyerA);

        Assert.Equal(3, Assert.Single(await InventoryAsync(s)).Held);
    }

    [Fact]
    public async Task AnotherBuyer_CannotTakeTicketsThatAreHeld()
    {
        var s = await SeedAsync(nameof(AnotherBuyer_CannotTakeTicketsThatAreHeld), quantity: 5);
        await AddAsync(s, BuyerA, 3);
        await StartAsync(s, BuyerA);
        await AddAsync(s, BuyerB, 3);

        Assert.Equal(409, await StartAsync(s, BuyerB));
        Assert.Equal(409, (await PlaceAsync(s, BuyerB)).Status);
        Assert.Empty(await IssuedAsync(s));
    }

    [Fact]
    public async Task WhenAHoldExpires_TheTicketsGoBackOnSale()
    {
        var s = await SeedAsync(nameof(WhenAHoldExpires_TheTicketsGoBackOnSale), quantity: 5);
        await AddAsync(s, BuyerA, 3);
        await StartAsync(s, BuyerA);
        await using (var context = new TAGDBContext(s.Options))
        {
            context.EventTicketHolds.Single().ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await context.SaveChangesAsync();
        }

        await AddAsync(s, BuyerB, 3);

        Assert.Equal(200, await StartAsync(s, BuyerB));
        var inventory = Assert.Single(await InventoryAsync(s));
        Assert.Equal(3, inventory.Held);
    }

    [Fact]
    public async Task PlacingTheOrder_IssuesUniqueTickets_AndTurnsTheHoldIntoSales()
    {
        var s = await SeedAsync(nameof(PlacingTheOrder_IssuesUniqueTickets_AndTurnsTheHoldIntoSales));
        await AddAsync(s, BuyerA, 3);
        await StartAsync(s, BuyerA);

        var (status, view) = await PlaceAsync(s, BuyerA);

        Assert.Equal(200, status);
        Assert.Equal(3, view!.TicketCount);
        var tickets = await IssuedAsync(s);
        Assert.Equal(3, tickets.Count);
        Assert.Equal(3, tickets.Select(t => t.TicketCode).Distinct().Count());
        Assert.All(tickets, t => { Assert.Equal(BuyerA, t.OwnerUserID); Assert.Equal(EventTicketStatus.Active, t.Status); Assert.Equal(32, t.TicketCode.Length); Assert.Equal("Alex Buyer", t.AttendeeName); });
        var inventory = Assert.Single(await InventoryAsync(s));
        Assert.Equal(3, inventory.Sold);
        Assert.Equal(0, inventory.Held);
        await using var context = new TAGDBContext(s.Options);
        Assert.Empty(await context.CartItems.ToListAsync());
        Assert.Equal(3, (await context.EventTicketTypes.AsNoTracking().SingleAsync()).Sold);
        var order = await context.Orders.Include(o => o.Items).AsNoTracking().SingleAsync();
        Assert.Equal(BuyerA, order.UserId);
        Assert.Equal(0, order.TotalCents);
        Assert.Equal(s.TypeId, order.Items.Single().EventTicketTypeId);
        Assert.Null(order.Items.Single().ListingId);
        var money = await context.EventTicketTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(("Venue", VenueId, 3, 0), (money.OwnerType, money.OwnerID, money.Quantity, money.GrossCents));
    }

    [Fact]
    public async Task PlacingTheSameOrderTwice_IssuesNothingTheSecondTime()
    {
        var s = await SeedAsync(nameof(PlacingTheSameOrderTwice_IssuesNothingTheSecondTime));
        await BuyAsync(s, BuyerA, 2);

        Assert.Equal(400, (await PlaceAsync(s, BuyerA)).Status);
        Assert.Equal(2, (await IssuedAsync(s)).Count);
    }

    [Fact]
    public async Task APlacedOrderWithoutAHold_StillWorks_WhileTicketsRemain()
    {
        var s = await SeedAsync(nameof(APlacedOrderWithoutAHold_StillWorks_WhileTicketsRemain), quantity: 2);

        await BuyAsync(s, BuyerA, 2);

        Assert.Equal(2, (await IssuedAsync(s)).Count);
    }

    [Fact]
    public async Task TheTicketsCanNeverBeOversold()
    {
        var s = await SeedAsync(nameof(TheTicketsCanNeverBeOversold), quantity: 3);

        var results = new List<int>();
        for (var i = 0; i < 6; i++)
        {
            var user = 100 + i;
            await AddAsync(s, user, 1);
            results.Add((await PlaceAsync(s, user)).Status);
        }

        Assert.Equal(3, results.Count(r => r == 200));
        Assert.Equal(3, results.Count(r => r == 409));
        Assert.Equal(3, (await IssuedAsync(s)).Count);
        Assert.Equal(3, Assert.Single(await InventoryAsync(s)).Sold);
    }

    [Fact]
    public async Task AnOrderThatDoesNotFit_IssuesNothingAtAll()
    {
        var s = await SeedAsync(nameof(AnOrderThatDoesNotFit_IssuesNothingAtAll), quantity: 4);
        await BuyAsync(s, BuyerB, 3);
        await AddAsync(s, BuyerA, 2);

        Assert.Equal(409, (await PlaceAsync(s, BuyerA)).Status);

        Assert.Equal(3, (await IssuedAsync(s)).Count);
        await using var context = new TAGDBContext(s.Options);
        Assert.Single(await context.CartItems.ToListAsync());
    }

    [Fact]
    public async Task EachDateHasItsOwnTickets()
    {
        var s = await SeedAsync(nameof(EachDateHasItsOwnTickets), quantity: 2, recurring: true);

        await BuyAsync(s, BuyerA, 2, s.Dates[0]);
        await AddAsync(s, BuyerB, 1, s.Dates[0]);

        Assert.Equal(409, (await PlaceAsync(s, BuyerB)).Status);
        await using (var context = new TAGDBContext(s.Options))
        {
            context.CartItems.RemoveRange(context.CartItems);
            await context.SaveChangesAsync();
        }

        await BuyAsync(s, BuyerB, 2, s.Dates[1]);
        var rows = await InventoryAsync(s);
        Assert.Equal(new[] { 2, 2 }, rows.Select(r => r.Sold));
        Assert.Equal(s.Dates.OrderBy(d => d), rows.Select(r => r.OccurrenceID!.Value).OrderBy(d => d));
    }

    [Fact]
    public async Task ADatesSmallerCapacity_LimitsAllItsTicketTypes()
    {
        var s = await SeedAsync(nameof(ADatesSmallerCapacity_LimitsAllItsTicketTypes), quantity: 50, recurring: true, capacity: 100);
        await using (var context = new TAGDBContext(s.Options))
        {
            context.EventOccurrences.Single(o => o.EventOccurrenceID == s.Dates[0]).CapacityOverride = 3;
            await context.SaveChangesAsync();
        }

        await BuyAsync(s, BuyerA, 2, s.Dates[0]);
        await AddAsync(s, BuyerB, 2, s.Dates[0]);

        Assert.Equal(409, (await PlaceAsync(s, BuyerB)).Status);
        await using var other = new TAGDBContext(s.Options);
        other.CartItems.RemoveRange(other.CartItems);
        await other.SaveChangesAsync();
        await BuyAsync(s, BuyerB, 1, s.Dates[0]);
    }

    [Fact]
    public async Task APaidTicketThatSlippedIntoACart_IsStillRefusedAtCheckout()
    {
        var s = await SeedAsync(nameof(APaidTicketThatSlippedIntoACart_IsStillRefusedAtCheckout));
        await AddAsync(s, BuyerA, 1);
        await using (var context = new TAGDBContext(s.Options))
        {
            context.EventTicketTypes.Single().PriceCents = 2500;
            await context.SaveChangesAsync();
        }

        Assert.Equal(409, await StartAsync(s, BuyerA));
        Assert.Equal(409, (await PlaceAsync(s, BuyerA)).Status);
        Assert.Empty(await IssuedAsync(s));
    }

    // ---- cancelling tickets and the attendee list

    [Fact]
    public async Task CancellingATicket_PutsItBackOnSale_AndIsAudited()
    {
        var s = await SeedAsync(nameof(CancellingATicket_PutsItBackOnSale_AndIsAudited), quantity: 2);
        await BuyAsync(s, BuyerA, 2);
        var ticket = (await IssuedAsync(s))[0];
        await using (var context = new TAGDBContext(s.Options))
        {
            Assert.Equal(200, Status(await Tickets(context, OwnerId).CancelTicket(s.EventId, ticket.EventTicketID)));
        }

        Assert.Equal(1, Assert.Single(await InventoryAsync(s)).Sold);
        await using var check = new TAGDBContext(s.Options);
        Assert.Equal(EventTicketStatus.Cancelled, (await check.EventTickets.AsNoTracking().SingleAsync(t => t.EventTicketID == ticket.EventTicketID)).Status);
        Assert.Equal(1, (await check.EventTicketTypes.AsNoTracking().SingleAsync()).Sold);
        Assert.Contains(await check.Set<Log>().AsNoTracking().ToListAsync(), l => l.Tags.Contains("operation=ticket-cancel") && l.UserID == OwnerId);

        await AddAsync(s, BuyerB, 1);
        Assert.Equal(200, (await PlaceAsync(s, BuyerB)).Status);
    }

    [Fact]
    public async Task ATicketCannotBeCancelledTwice_OrAfterItWasUsed()
    {
        var s = await SeedAsync(nameof(ATicketCannotBeCancelledTwice_OrAfterItWasUsed));
        await BuyAsync(s, BuyerA, 2);
        var tickets = await IssuedAsync(s);
        await using (var context = new TAGDBContext(s.Options))
        {
            context.EventTickets.Single(t => t.EventTicketID == tickets[1].EventTicketID).Status = EventTicketStatus.Used;
            await context.SaveChangesAsync();
        }

        await using var cancel = new TAGDBContext(s.Options);
        var controller = Tickets(cancel, OwnerId);

        Assert.Equal(200, Status(await controller.CancelTicket(s.EventId, tickets[0].EventTicketID)));
        Assert.Equal(409, Status(await controller.CancelTicket(s.EventId, tickets[0].EventTicketID)));
        Assert.Equal(409, Status(await controller.CancelTicket(s.EventId, tickets[1].EventTicketID)));
        Assert.Equal(404, Status(await controller.CancelTicket(s.EventId, 9999)));
    }

    [Theory]
    [InlineData(OwnerId, 200)]
    [InlineData(StaffId, 200)]
    [InlineData(BuyerA, 404)]
    [InlineData(BuyerB, 404)]
    public async Task OnlyEventAdminsCancelTickets_AndStrangersGetNotFound(int userId, int expected)
    {
        var s = await SeedAsync($"{nameof(OnlyEventAdminsCancelTickets_AndStrangersGetNotFound)}-{userId}");
        await BuyAsync(s, BuyerA, 1);
        var ticket = (await IssuedAsync(s)).Single();
        await using var context = new TAGDBContext(s.Options);

        Assert.Equal(expected, Status(await Tickets(context, userId).CancelTicket(s.EventId, ticket.EventTicketID)));
    }

    [Fact]
    public async Task CheckInStaffSeeTheAttendees_ButCannotCancel()
    {
        var s = await SeedAsync(nameof(CheckInStaffSeeTheAttendees_ButCannotCancel));
        await BuyAsync(s, BuyerA, 2);
        await using (var context = new TAGDBContext(s.Options))
        {
            context.EventHosts.Add(new EventHost { EventID = s.EventId, HostType = EventHost.UserType, HostID = BuyerB, Role = EventRole.CheckIn });
            await context.SaveChangesAsync();
        }

        await using var check = new TAGDBContext(s.Options);
        var ok = Assert.IsType<OkObjectResult>(await Tickets(check, BuyerB).GetTickets(s.EventId));

        Assert.Equal(2, Prop(ok.Value!, "Total"));
        Assert.Equal(403, Status(await Tickets(check, BuyerB).CancelTicket(s.EventId, (await IssuedAsync(s))[0].EventTicketID)));
        Assert.Equal(404, Status(await Tickets(check, 77).GetTickets(s.EventId)));
    }

    // ---- the cart and order endpoints belong to the signed-in user

    [Fact]
    public async Task TheCartIsOnlyForItsOwner()
    {
        var s = await SeedAsync(nameof(TheCartIsOnlyForItsOwner));
        await using var context = new TAGDBContext(s.Options);

        Assert.Equal(403, Status(await Merch(context, BuyerA).GetCart(BuyerB)));
        Assert.Equal(200, Status(await Merch(context, BuyerA).GetCart(BuyerA)));
        Assert.Equal(401, Status(await Merch(context, null).GetCart(BuyerA)));
        Assert.Equal(403, Status(await Merch(context, BuyerA).AddToCart(new CartController.AddItemRequest { UserId = BuyerB, ListingId = 1, Quantity = 1 })));
        Assert.Equal(403, Status(await Merch(context, BuyerA).UpdateQuantity(new CartController.UpdateItemRequest { UserId = BuyerB, ListingId = 1, Quantity = 1 })));
        Assert.Equal(403, Status(await Merch(context, BuyerA).RemoveFromCart(new CartController.RemoveItemRequest { UserId = BuyerB, ListingId = 1 })));
    }

    [Fact]
    public async Task OrdersAreOnlyForTheBuyer_AndTheArtistsOwnUsers()
    {
        var s = await SeedAsync(nameof(OrdersAreOnlyForTheBuyer_AndTheArtistsOwnUsers));
        await using (var seed = new TAGDBContext(s.Options))
        {
            seed.Users.Add(new User { UserID = OwnerId, EmailOne = "o@example.com", Username = "owner" });
            await seed.SaveChangesAsync();
        }

        await using var context = new TAGDBContext(s.Options);

        Assert.Equal(200, Status(await Orders(context, BuyerA).GetUserOrders(BuyerA)));
        Assert.Equal(403, Status(await Orders(context, BuyerA).GetUserOrders(BuyerB)));
        Assert.Equal(200, Status(await Orders(context, StaffId).GetUserOrders(BuyerB)));
        Assert.Equal(403, Status(await Orders(context, BuyerA).GetArtistOrders(5)));
        Assert.Equal(403, Status(await Orders(context, BuyerA).GetOrderDetails(1, BuyerB, null)));
        Assert.Equal(403, Status(await Orders(context, BuyerA).GetOrderDetails(1, null, 5)));
        Assert.Equal(403, Status(await Orders(context, BuyerA).MarkOrderAsShipped(1, 5)));
        Assert.Equal(400, Status(await Orders(context, BuyerA).GetOrderDetails(1, null, null)));
    }

    [Fact]
    public async Task APlacedOrder_CannotBeForSomeoneElse()
    {
        var s = await SeedAsync(nameof(APlacedOrder_CannotBeForSomeoneElse));
        await AddAsync(s, BuyerB, 1);
        await using var context = new TAGDBContext(s.Options);

        var result = await Orders(context, BuyerA).PlaceOrder(new OrderController.PlaceOrderRequest { UserId = BuyerB });

        Assert.Equal(403, Status(result));
        Assert.Empty(await IssuedAsync(s));
    }
}
