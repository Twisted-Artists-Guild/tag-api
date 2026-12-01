using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Moq;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Hubs;
using TAGWEBAPI.Integrations.ModernTreasury;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #427: event notifications and the reminders at 24 hours, 2 hours and 30 minutes.
public class EventNotificationTests
{
    private const int OwnerId = 10;
    private const int OtherOwnerId = 11;
    private const int HostUserId = 12;
    private const int BuyerA = 21;
    private const int BuyerB = 22;
    private const int VenueId = 1;

    // Start 2027-08-11 19:00 (UTC unless an event has a time zone), end 21:00.
    private static readonly DateTime Start = new(2027, 8, 11, 19, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2027, 8, 11, 21, 0, 0, DateTimeKind.Utc);

    private static DateTime Before(TimeSpan span) => Start - span;

    private static readonly DateTime Long = Start.AddDays(-30);

    // ---- when to remind (pure)

    [Theory]
    [InlineData(25 * 60 * 60, null)]
    [InlineData(24 * 60 * 60, "Reminder24h")]
    [InlineData(23 * 60 * 60, "Reminder24h")]
    [InlineData(2 * 60 * 60 + 1, "Reminder24h")]
    [InlineData(2 * 60 * 60, "Reminder2h")]
    [InlineData(60 * 60, "Reminder2h")]
    [InlineData(30 * 60 + 1, "Reminder2h")]
    [InlineData(30 * 60, "Reminder30m")]
    [InlineData(1, "Reminder30m")]
    [InlineData(0, null)]
    [InlineData(-60, null)]
    public void TheReminderFollowsTheTimeLeft(int secondsBeforeStart, string? expected)
    {
        Assert.Equal(expected, ReminderPlanner.DueKind(Start.AddSeconds(-secondsBeforeStart), Start, Long));
    }

    [Theory]
    [InlineData(3 * 3600, 2 * 3600 + 1800, null)]
    [InlineData(3 * 3600, 2 * 3600, "Reminder2h")]
    [InlineData(3600, 45 * 60, null)]
    [InlineData(3600, 30 * 60, "Reminder30m")]
    [InlineData(20 * 60, 10 * 60, null)]
    [InlineData(20 * 60, 60, null)]
    public void SomeoneWhoBoughtLate_OnlyGetsTheRemindersStillAhead(int boughtSecondsBefore, int nowSecondsBefore, string? expected)
    {
        Assert.Equal(expected, ReminderPlanner.DueKind(Start.AddSeconds(-nowSecondsBefore), Start, Start.AddSeconds(-boughtSecondsBefore)));
    }

    [Fact]
    public void ABuyerAtExactlyTheLeadTime_StillGetsThatReminder()
    {
        Assert.Equal("Reminder24h", ReminderPlanner.DueKind(Before(TimeSpan.FromHours(24)), Start, Before(TimeSpan.FromHours(24))));
    }

    [Theory]
    [InlineData(30, "in a minute")]
    [InlineData(20 * 60, "in 20 minutes")]
    [InlineData(60 * 60, "in 60 minutes")]
    [InlineData(2 * 3600, "in about 2 hours")]
    [InlineData(3600 + 1200, "in 80 minutes")]
    [InlineData(24 * 3600, "in about 24 hours")]
    [InlineData(5 * 24 * 3600, "in about 5 days")]
    public void TheTimeLeftIsPutInWords(int seconds, string expected)
    {
        Assert.Equal(expected, ReminderPlanner.Until(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void DirectionsAreAMapSearchOfTheVenue_OrNothingWithoutAnAddress()
    {
        var url = EventNotifier.DirectionsUrl("Test Hall & Co", new Address { AddressLine1 = "1 Main St", City = "Atlanta", State = "GA", ZipCode = "30301" });

        Assert.StartsWith("https://www.google.com/maps/search/?api=1&query=", url);
        Assert.Contains("Test%20Hall%20%26%20Co", url, StringComparison.Ordinal);
        Assert.Contains("Atlanta", url, StringComparison.Ordinal);
        Assert.Null(EventNotifier.DirectionsUrl("Hall", null));
        Assert.Null(EventNotifier.DirectionsUrl("Hall", new Address()));
        Assert.Null(EventNotifier.DirectionsUrl("Hall", new Address { AddressLine1 = new string('a', 600) }));
    }

    // ---- setup

    private sealed record Setup(DbContextOptions<TAGDBContext> Options, int EventId, int[] Dates);

    private static async Task<Setup> SeedAsync(string name, string? zone = null, EventStatus status = EventStatus.Published, bool recurring = false)
    {
        var options = CreateOptions($"notify-{name}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = VenueId, Name = "Test Hall", AddressID = AddressId, IsPublished = true }, OwnerId);
        await using var seed = new TAGDBContext(options);
        foreach (var id in new[] { OwnerId, OtherOwnerId, HostUserId, BuyerA, BuyerB })
        {
            seed.Users.Add(new User { UserID = id, EmailOne = $"u{id}@example.com", Username = $"user{id}" });
        }

        seed.Set<Linker_UserToVenue>().Add(new Linker_UserToVenue { UserID = OtherOwnerId, VenueID = VenueId, Role = Linker_UserToVenue.OwnerRole });
        var @event = new Event
        {
            Title = "Class", Title_Plaintext = "Wednesday Class", Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co",
            Path = "wednesday-class", VenueID = VenueId, StartTime = Start, EndTime = End, Doors = Start, StatusID = status, TimeZoneId = zone,
            RecurrenceRule = recurring ? "{}" : null, MaxOccupancy = 50,
        };
        seed.Events.Add(@event);
        await seed.SaveChangesAsync();
        seed.EventTicketTypes.Add(new EventTicketType { EventID = @event.EventID, Name = "General", Quantity = 50 });
        seed.EventHosts.Add(new EventHost { EventID = @event.EventID, HostType = EventHost.UserType, HostID = HostUserId, Role = EventRole.CheckIn });
        var dates = new List<EventOccurrence>();
        if (recurring)
        {
            for (var i = 0; i < 2; i++)
            {
                dates.Add(new EventOccurrence { EventID = @event.EventID, OriginalStart = Start.AddDays(7 * i), StartTime = Start.AddDays(7 * i), EndTime = End.AddDays(7 * i), Doors = Start.AddDays(7 * i) });
            }

            seed.EventOccurrences.AddRange(dates);
        }

        await seed.SaveChangesAsync();
        return new Setup(options, @event.EventID, dates.Select(d => d.EventOccurrenceID).ToArray());
    }

    private static int _counter;

    private static async Task<int> TicketAsync(Setup s, int owner, EventTicketStatus status = EventTicketStatus.Active, int? occurrenceId = null, DateTime? created = null)
    {
        await using var seed = new TAGDBContext(s.Options);
        var typeId = (await seed.EventTicketTypes.AsNoTracking().FirstAsync(t => t.EventID == s.EventId)).EventTicketTypeID;
        var token = Convert.ToHexString(BitConverter.GetBytes(Interlocked.Increment(ref _counter)).Concat(new byte[12]).ToArray()).ToLowerInvariant();
        var ticket = new EventTicket
        {
            EventID = s.EventId, OccurrenceID = occurrenceId, EventTicketTypeID = typeId, OwnerUserID = owner, TicketCode = token, Status = status,
            TicketIdentifier = $"20270811_1900_wednesday_class_{token}", CreatedAt = created ?? Long,
        };
        seed.EventTickets.Add(ticket);
        await seed.SaveChangesAsync();
        return ticket.EventTicketID;
    }

    private static async Task<int> RemindAsync(Setup s, DateTime now)
    {
        await using var context = new TAGDBContext(s.Options);
        return await new EventNotifier(context).RunRemindersAsync(now);
    }

    private static async Task<List<UserNotification>> NotificationsAsync(Setup s, int? userId = null)
    {
        await using var context = new TAGDBContext(s.Options);
        var query = context.UserNotifications.AsNoTracking().AsQueryable();
        if (userId.HasValue)
        {
            query = query.Where(n => n.UserID == userId);
        }

        return await query.OrderBy(n => n.UserNotificationID).ToListAsync();
    }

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

    // ---- reminders

    [Fact]
    public async Task AHolder_GetsAPinnedHighPriorityReminder_WithTheEventVenueAndTicketLink()
    {
        var s = await SeedAsync(nameof(AHolder_GetsAPinnedHighPriorityReminder_WithTheEventVenueAndTicketLink));
        var first = await TicketAsync(s, BuyerA);
        await TicketAsync(s, BuyerA);

        Assert.Equal(1, await RemindAsync(s, Before(TimeSpan.FromHours(24))));

        var n = Assert.Single(await NotificationsAsync(s));
        Assert.Equal((BuyerA, "Reminder24h", 1), (n.UserID, n.Kind, n.Priority));
        Assert.Equal($"/tickets/{first}", n.Url);
        Assert.Equal(End, n.PinnedUntil);
        Assert.Contains("Wednesday Class", n.Title, StringComparison.Ordinal);
        Assert.Contains("Test Hall", n.Body, StringComparison.Ordinal);
        Assert.Contains("2 tickets", n.Body, StringComparison.Ordinal);
        Assert.Contains("Wed, Aug 11 at 7:00 PM", n.Body, StringComparison.Ordinal);
        Assert.StartsWith("https://www.google.com/maps/search/", n.DirectionsUrl);
        Assert.Null(n.ReadAt);
    }

    [Fact]
    public async Task TheThreeRemindersComeOnce_EachAtItsOwnTime_EvenIfTheJobRunsOften()
    {
        var s = await SeedAsync(nameof(TheThreeRemindersComeOnce_EachAtItsOwnTime_EvenIfTheJobRunsOften));
        await TicketAsync(s, BuyerA);

        Assert.Equal(0, await RemindAsync(s, Before(TimeSpan.FromHours(25))));
        Assert.Equal(1, await RemindAsync(s, Before(TimeSpan.FromHours(24))));
        Assert.Equal(0, await RemindAsync(s, Before(TimeSpan.FromHours(24)).AddMinutes(1)));
        Assert.Equal(0, await RemindAsync(s, Before(TimeSpan.FromHours(10))));
        Assert.Equal(1, await RemindAsync(s, Before(TimeSpan.FromHours(2))));
        Assert.Equal(0, await RemindAsync(s, Before(TimeSpan.FromHours(1))));
        Assert.Equal(1, await RemindAsync(s, Before(TimeSpan.FromMinutes(30))));
        Assert.Equal(0, await RemindAsync(s, Before(TimeSpan.FromMinutes(5))));
        Assert.Equal(0, await RemindAsync(s, Start));

        Assert.Equal(new[] { "Reminder24h", "Reminder2h", "Reminder30m" }, (await NotificationsAsync(s)).Select(n => n.Kind));
        Assert.Equal(3, (await NotificationsAsync(s)).Select(n => n.DedupeKey).Distinct().Count());
    }

    [Fact]
    public async Task IfTheJobWasDown_OnlyTheReminderThatStillMakesSenseIsSent()
    {
        var s = await SeedAsync(nameof(IfTheJobWasDown_OnlyTheReminderThatStillMakesSenseIsSent));
        await TicketAsync(s, BuyerA);

        Assert.Equal(1, await RemindAsync(s, Before(TimeSpan.FromMinutes(20))));

        var n = Assert.Single(await NotificationsAsync(s));
        Assert.Equal("Reminder30m", n.Kind);
        Assert.Contains("in 20 minutes", n.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SomeoneWhoBoughtAfterTheLeadTime_IsNotRemindedOfIt()
    {
        var s = await SeedAsync(nameof(SomeoneWhoBoughtAfterTheLeadTime_IsNotRemindedOfIt));
        await TicketAsync(s, BuyerA, created: Before(TimeSpan.FromHours(1)));

        Assert.Equal(0, await RemindAsync(s, Before(TimeSpan.FromMinutes(50))));
        Assert.Equal(1, await RemindAsync(s, Before(TimeSpan.FromMinutes(30))));
        Assert.Equal("Reminder30m", Assert.Single(await NotificationsAsync(s)).Kind);
    }

    [Fact]
    public async Task OnlyPeopleWithValidTicketsAreReminded()
    {
        var s = await SeedAsync(nameof(OnlyPeopleWithValidTicketsAreReminded));
        await TicketAsync(s, BuyerA);
        await TicketAsync(s, BuyerB, EventTicketStatus.Refunded);
        await TicketAsync(s, 99, EventTicketStatus.Cancelled);
        await TicketAsync(s, 98, EventTicketStatus.Used);

        Assert.Equal(1, await RemindAsync(s, Before(TimeSpan.FromHours(2))));

        Assert.Equal(BuyerA, Assert.Single(await NotificationsAsync(s)).UserID);
    }

    [Theory]
    [InlineData(EventStatus.Draft)]
    [InlineData(EventStatus.Cancelled)]
    [InlineData(EventStatus.Archived)]
    public async Task AnEventThatIsNotOn_SendsNoReminders(EventStatus status)
    {
        var s = await SeedAsync($"{nameof(AnEventThatIsNotOn_SendsNoReminders)}-{status}", status: status);
        await TicketAsync(s, BuyerA);

        Assert.Equal(0, await RemindAsync(s, Before(TimeSpan.FromHours(2))));
    }

    [Fact]
    public async Task EachDateOfARecurringEventIsRemindedOnItsOwn_AndACancelledDateNot()
    {
        var s = await SeedAsync(nameof(EachDateOfARecurringEventIsRemindedOnItsOwn_AndACancelledDateNot), recurring: true);
        await TicketAsync(s, BuyerA, occurrenceId: s.Dates[0]);
        await TicketAsync(s, BuyerA, occurrenceId: s.Dates[1]);
        await TicketAsync(s, BuyerB, occurrenceId: s.Dates[1]);

        Assert.Equal(1, await RemindAsync(s, Before(TimeSpan.FromHours(2))));
        Assert.Equal(2, await RemindAsync(s, Before(TimeSpan.FromHours(2)).AddDays(7)));

        var all = await NotificationsAsync(s);
        Assert.Equal(3, all.Count);
        Assert.Equal(new[] { s.Dates[0], s.Dates[1], s.Dates[1] }, all.Select(n => n.OccurrenceID!.Value));
        Assert.Contains($":{s.Dates[1]}:", all[1].DedupeKey, StringComparison.Ordinal);

        await using (var seed = new TAGDBContext(s.Options))
        {
            seed.EventOccurrences.Single(o => o.EventOccurrenceID == s.Dates[1]).Status = OccurrenceStatus.Cancelled;
            await seed.SaveChangesAsync();
        }

        Assert.Equal(0, await RemindAsync(s, Before(TimeSpan.FromMinutes(30)).AddDays(7)));
    }

    [Fact]
    public async Task AVenueWithoutAnAddress_GetsAReminderWithNoDirectionsLink()
    {
        var s = await SeedAsync(nameof(AVenueWithoutAnAddress_GetsAReminderWithNoDirectionsLink));
        await TicketAsync(s, BuyerA);
        await using (var seed = new TAGDBContext(s.Options))
        {
            var address = await seed.Set<Address>().SingleAsync();
            address.AddressLine1 = null;
            address.City = null;
            address.State = null;
            address.ZipCode = null;
            await seed.SaveChangesAsync();
        }

        Assert.Equal(1, await RemindAsync(s, Before(TimeSpan.FromHours(2))));

        Assert.Null(Assert.Single(await NotificationsAsync(s)).DirectionsUrl);
    }

    [Theory]
    [InlineData(22, 59, 0)]
    [InlineData(23, 0, 1)]
    public async Task TheTimeZoneDecidesWhenTheEventReallyStarts(int hour, int minute, int expected)
    {
        // 19:00 in New York in August is 23:00 UTC, so the 24 hour reminder is due at 23:00 UTC the day before.
        var s = await SeedAsync($"{nameof(TheTimeZoneDecidesWhenTheEventReallyStarts)}-{hour}-{minute}", zone: "America/New_York");
        await TicketAsync(s, BuyerA);

        Assert.Equal(expected, await RemindAsync(s, new DateTime(2027, 8, 10, hour, minute, 0, DateTimeKind.Utc)));
        if (expected == 1)
        {
            Assert.Equal(new DateTime(2027, 8, 12, 1, 0, 0, DateTimeKind.Utc), (await NotificationsAsync(s)).Single().PinnedUntil);
        }
    }

    // ---- the other notifications

    private static async Task<int> PurchaseAsync(Setup s, int buyer, int quantity, int? occurrenceId = null)
    {
        await using var context = new TAGDBContext(s.Options);
        var typeId = (await context.EventTicketTypes.AsNoTracking().FirstAsync(t => t.EventID == s.EventId)).EventTicketTypeID;
        var cart = new TicketCartController(context) { ControllerContext = ContextFor(buyer) };
        Assert.Equal(200, Status(await cart.AddTicket(new TicketCartRequest { EventTicketTypeId = typeId, OccurrenceId = occurrenceId, Quantity = quantity })));
        var orders = new OrderController(context, new Mock<IModernTreasuryLedgerService>().Object) { ControllerContext = ContextFor(buyer) };
        return Status(await orders.PlaceOrder(new OrderController.PlaceOrderRequest { UserId = buyer }));
    }

    private static async Task MakeFutureAsync(Setup s)
    {
        await using var context = new TAGDBContext(s.Options);
        var days = (int)Math.Ceiling((DateTime.UtcNow.AddDays(10) - Start).TotalDays);
        var @event = context.Events.Single();
        @event.StartTime = @event.StartTime.AddDays(days);
        @event.EndTime = @event.EndTime.AddDays(days);
        @event.Doors = @event.Doors.AddDays(days);
        foreach (var o in context.EventOccurrences)
        {
            o.StartTime = o.StartTime.AddDays(days);
            o.EndTime = o.EndTime.AddDays(days);
            o.Doors = o.Doors.AddDays(days);
        }

        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task BuyingTickets_NotifiesTheBuyer_WithALinkToTheirFirstTicket()
    {
        var s = await SeedAsync(nameof(BuyingTickets_NotifiesTheBuyer_WithALinkToTheirFirstTicket));
        await MakeFutureAsync(s);

        Assert.Equal(200, await PurchaseAsync(s, BuyerA, 2));

        var n = Assert.Single(await NotificationsAsync(s));
        Assert.Equal((BuyerA, NotificationKinds.TicketPurchased), (n.UserID, n.Kind));
        Assert.StartsWith("Tickets confirmed:", n.Title, StringComparison.Ordinal);
        Assert.Contains("2 tickets", n.Body, StringComparison.Ordinal);
        Assert.Matches(@"^/tickets/\d+$", n.Url);
        await using var check = new TAGDBContext(s.Options);
        Assert.Equal(await check.EventTickets.MinAsync(t => t.EventTicketID), n.EventTicketID);
        Assert.StartsWith("purchased:", n.DedupeKey, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellingAnEvent_NotifiesEveryHolderOfAValidTicketOnce()
    {
        var s = await SeedAsync(nameof(CancellingAnEvent_NotifiesEveryHolderOfAValidTicketOnce));
        await TicketAsync(s, BuyerA);
        await TicketAsync(s, BuyerA);
        await TicketAsync(s, BuyerB, EventTicketStatus.Refunded);
        await using (var context = new TAGDBContext(s.Options))
        {
            var controller = new EventController(context) { ControllerContext = ContextFor(OwnerId) };
            Assert.Equal(200, Status(await controller.CancelEvent(s.EventId)));
        }

        var n = Assert.Single(await NotificationsAsync(s));
        Assert.Equal((BuyerA, NotificationKinds.EventCancelled, 1), (n.UserID, n.Kind, n.Priority));
        Assert.Contains("was cancelled", n.Body, StringComparison.Ordinal);
        Assert.Contains("refund", n.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellingOneDate_NotifiesOnlyThePeopleWithTicketsForIt()
    {
        var s = await SeedAsync(nameof(CancellingOneDate_NotifiesOnlyThePeopleWithTicketsForIt), recurring: true);
        await TicketAsync(s, BuyerA, occurrenceId: s.Dates[0]);
        await TicketAsync(s, BuyerB, occurrenceId: s.Dates[1]);
        await using (var context = new TAGDBContext(s.Options))
        {
            var controller = new EventOccurrenceController(context) { ControllerContext = ContextFor(OwnerId) };
            Assert.Equal(200, Status(await controller.CancelOccurrence(s.EventId, s.Dates[1])));
        }

        var n = Assert.Single(await NotificationsAsync(s));
        Assert.Equal((BuyerB, s.Dates[1]), (n.UserID, n.OccurrenceID!.Value));
        Assert.StartsWith("Date cancelled:", n.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangingTheDateOfAPublicEvent_NotifiesHolders_AndRepeatEditsAreFoldedTogether()
    {
        var s = await SeedAsync(nameof(ChangingTheDateOfAPublicEvent_NotifiesHolders_AndRepeatEditsAreFoldedTogether));
        await TicketAsync(s, BuyerA);
        await TicketAsync(s, BuyerB, EventTicketStatus.Cancelled);

        async Task EditAsync(EventDetailsRequest request)
        {
            await using var context = new TAGDBContext(s.Options);
            var controller = new EventController(context) { ControllerContext = ContextFor(OwnerId) };
            Assert.Equal(200, Status(await controller.UpdateEventDetails(s.EventId, request)));
        }

        await EditAsync(new EventDetailsRequest { Description = "<p>Only the description changed</p>" });
        Assert.Empty(await NotificationsAsync(s));

        await EditAsync(new EventDetailsRequest { StartTime = Start.AddHours(1), EndTime = End.AddHours(1), Doors = Start.AddHours(1) });
        var first = Assert.Single(await NotificationsAsync(s));
        Assert.Equal((BuyerA, NotificationKinds.EventUpdated), (first.UserID, first.Kind));
        Assert.Contains("the date or time", first.Body, StringComparison.Ordinal);

        await EditAsync(new EventDetailsRequest { Title = "A new name" });
        var folded = Assert.Single(await NotificationsAsync(s));
        Assert.Equal(first.UserNotificationID, folded.UserNotificationID);
        Assert.Contains("the name", folded.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditingADraft_NotifiesNobody()
    {
        var s = await SeedAsync(nameof(EditingADraft_NotifiesNobody), status: EventStatus.Draft);
        await TicketAsync(s, BuyerA);
        await using var context = new TAGDBContext(s.Options);
        var controller = new EventController(context) { ControllerContext = ContextFor(OwnerId) };

        Assert.Equal(200, Status(await controller.UpdateEventDetails(s.EventId, new EventDetailsRequest { Title = "New name" })));
        Assert.Empty(await NotificationsAsync(s));
    }

    [Fact]
    public async Task PublishingAnEvent_NotifiesThePeopleWhoRunIt_ExceptWhoPublished()
    {
        var s = await SeedAsync(nameof(PublishingAnEvent_NotifiesThePeopleWhoRunIt_ExceptWhoPublished), status: EventStatus.Draft);
        await MakeFutureAsync(s);
        await using (var context = new TAGDBContext(s.Options))
        {
            var controller = new EventController(context) { ControllerContext = ContextFor(OwnerId) };
            Assert.Equal(200, Status(await controller.PublishEvent(s.EventId)));
        }

        var all = await NotificationsAsync(s);

        Assert.Equal(new[] { OtherOwnerId, HostUserId }.OrderBy(i => i), all.Select(n => n.UserID).OrderBy(i => i));
        Assert.All(all, n =>
        {
            Assert.Equal(NotificationKinds.EventPublished, n.Kind);
            Assert.Equal("/events/wednesday-class", n.Url);
        });
    }

    [Fact]
    public async Task PublishingTwice_NeverNotifiesTheSamePersonTwice()
    {
        var s = await SeedAsync(nameof(PublishingTwice_NeverNotifiesTheSamePersonTwice), status: EventStatus.Draft);
        await MakeFutureAsync(s);
        for (var i = 0; i < 2; i++)
        {
            await using var context = new TAGDBContext(s.Options);
            var controller = new EventController(context) { ControllerContext = ContextFor(OwnerId) };
            Assert.Equal(200, Status(await controller.PublishEvent(s.EventId)));
            Assert.Equal(200, Status(await controller.UnpublishEvent(s.EventId)));
        }

        Assert.Equal(2, (await NotificationsAsync(s)).Count);
    }

    // ---- reading and marking

    private static NotificationController Mine(TAGDBContext context, int? user, DateTime? now = null) =>
        new(context, new FixedTime(now ?? DateTime.UtcNow)) { ControllerContext = ContextFor(user) };

    private sealed class FixedTime : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FixedTime(DateTime utc) => _now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private static IEnumerable<object> Items(object value) => ((System.Collections.IEnumerable)Prop(value, "Items")!).Cast<object>();

    [Fact]
    public async Task MyNotifications_ListsOnlyMine_PinnedFirst_ThenNewest()
    {
        var s = await SeedAsync(nameof(MyNotifications_ListsOnlyMine_PinnedFirst_ThenNewest));
        var now = Start.AddDays(-1);
        await using (var seed = new TAGDBContext(s.Options))
        {
            UserNotification Make(int user, string title, DateTime created, DateTime? pinned = null) => new() { UserID = user, Kind = "X", Title = title, Body = "b", CreatedAt = created, PinnedUntil = pinned, EventID = s.EventId };
            seed.UserNotifications.AddRange(
                Make(BuyerA, "old", now.AddHours(-5)),
                Make(BuyerA, "pinned-old", now.AddHours(-9), now.AddHours(3)),
                Make(BuyerA, "new", now.AddHours(-1)),
                Make(BuyerA, "pin-expired", now.AddHours(-2), now.AddHours(-1)),
                Make(BuyerB, "someone else", now));
            await seed.SaveChangesAsync();
        }

        await using var context = new TAGDBContext(s.Options);
        var ok = Assert.IsType<OkObjectResult>(await Mine(context, BuyerA, now).GetMine());
        var titles = Items(ok.Value!).Select(i => (string)Prop(i, "Title")!).ToList();

        Assert.Equal(new[] { "pinned-old", "new", "pin-expired", "old" }, titles);
        Assert.Equal(4, Prop(ok.Value!, "UnreadCount"));
        Assert.Equal(true, Prop(Items(ok.Value!).First(), "Pinned"));
        Assert.Equal(false, Prop(Items(ok.Value!).Last(), "Pinned"));
    }

    [Fact]
    public async Task MarkingRead_ChangesOnlyMine_AndTheCountFollows()
    {
        var s = await SeedAsync(nameof(MarkingRead_ChangesOnlyMine_AndTheCountFollows));
        int mineId;
        int theirsId;
        await using (var seed = new TAGDBContext(s.Options))
        {
            var mine = new UserNotification { UserID = BuyerA, Kind = "X", Title = "t", Body = "b" };
            var more = new UserNotification { UserID = BuyerA, Kind = "X", Title = "t2", Body = "b" };
            var theirs = new UserNotification { UserID = BuyerB, Kind = "X", Title = "t3", Body = "b" };
            seed.UserNotifications.AddRange(mine, more, theirs);
            await seed.SaveChangesAsync();
            mineId = mine.UserNotificationID;
            theirsId = theirs.UserNotificationID;
        }

        await using var context = new TAGDBContext(s.Options);
        var controller = Mine(context, BuyerA);

        Assert.Equal(204, Status(await controller.MarkRead(mineId)));
        Assert.Equal(404, Status(await controller.MarkRead(theirsId)));
        Assert.Equal(404, Status(await controller.MarkRead(99999)));
        var afterOne = Assert.IsType<OkObjectResult>(await Mine(context, BuyerA).GetMine(unreadOnly: true));
        Assert.Equal(1, Prop(afterOne.Value!, "UnreadCount"));
        Assert.Single(Items(afterOne.Value!));

        var all = Assert.IsType<OkObjectResult>(await controller.MarkAllRead());
        Assert.Equal(1, Prop(all.Value!, "Marked"));
        Assert.Null((await context.UserNotifications.AsNoTracking().SingleAsync(n => n.UserNotificationID == theirsId)).ReadAt);
    }

    [Fact]
    public async Task AnonymousCallers_AreRefused_AndTheLimitIsKeptReasonable()
    {
        var s = await SeedAsync(nameof(AnonymousCallers_AreRefused_AndTheLimitIsKeptReasonable));
        await using (var seed = new TAGDBContext(s.Options))
        {
            seed.UserNotifications.AddRange(Enumerable.Range(0, 60).Select(i => new UserNotification { UserID = BuyerA, Kind = "X", Title = $"t{i}", Body = "b", CreatedAt = Start.AddMinutes(i) }));
            await seed.SaveChangesAsync();
        }

        await using var context = new TAGDBContext(s.Options);

        Assert.Equal(401, Status(await Mine(context, null).GetMine()));
        Assert.Equal(401, Status(await Mine(context, null).MarkRead(1)));
        Assert.Equal(401, Status(await Mine(context, null).MarkAllRead()));
        Assert.Equal(50, Items(((OkObjectResult)await Mine(context, BuyerA).GetMine(limit: 5000)).Value!).Count());
        Assert.Single(Items(((OkObjectResult)await Mine(context, BuyerA).GetMine(limit: -3)).Value!));
    }

    // ---- the live ping

    [Fact]
    public async Task TheLivePing_OnlySaysSomethingNewArrived_NeverWhatItIs()
    {
        var calls = new List<(string Method, object?[] Args)>();
        var proxy = new Mock<IClientProxy>();
        proxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((method, args, _) => calls.Add((method, args)))
            .Returns(Task.CompletedTask);
        var groups = new List<string>();
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Callback<string>(groups.Add).Returns(proxy.Object);
        var hub = new Mock<IHubContext<MessagingHub>>();
        hub.SetupGet(h => h.Clients).Returns(clients.Object);

        await new NotificationPinger(hub.Object).PingAsync(new[] { BuyerA, BuyerA, BuyerB });

        Assert.Equal(new[] { $"user-{BuyerA}", $"user-{BuyerB}" }, groups);
        Assert.All(calls, c => Assert.Equal("NotificationSummaryUpdated", c.Method));
        var payload = Assert.Single(calls[0].Args)!;
        Assert.Equal(new[] { "timestamp", "type" }, payload.GetType().GetProperties().Select(p => p.Name).OrderBy(n => n));
        Assert.Equal("events", payload.GetType().GetProperty("type")!.GetValue(payload));
    }

    [Fact]
    public async Task AFailingPush_NeverBreaksTheNotification()
    {
        var hub = new Mock<IHubContext<MessagingHub>>();
        hub.SetupGet(h => h.Clients).Throws(new InvalidOperationException("hub down"));
        var s = await SeedAsync(nameof(AFailingPush_NeverBreaksTheNotification));
        await TicketAsync(s, BuyerA);
        await using var context = new TAGDBContext(s.Options);

        var created = await new EventNotifier(context, new NotificationPinger(hub.Object)).RunRemindersAsync(Before(TimeSpan.FromHours(2)));

        Assert.Equal(1, created);
        Assert.Single(await NotificationsAsync(s));
    }
}
