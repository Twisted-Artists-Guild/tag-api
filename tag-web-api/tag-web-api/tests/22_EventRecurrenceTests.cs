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

// Story #422: recurring events. The recurrence engine (pure) and the occurrence endpoints.
public class EventRecurrenceTests
{
    private const int OwnerId = 10;
    private const int ReadOnlyId = 11;
    private const int StrangerId = 12;
    private const int VenueId = 1;

    private static DateTime At(int y, int m, int d, int h = 18) => new(y, m, d, h, 0, 0, DateTimeKind.Utc);

    private static List<DateTime> Starts(DateTime start, RecurrenceRule rule) =>
        RecurrenceEngine.Generate(start, start.AddHours(2), start.AddMinutes(-30), rule).Select(s => s.Start).ToList();

    // ---- the engine

    [Fact]
    public void EveryWednesday_At6Pm()
    {
        var starts = Starts(At(2026, 8, 12), new RecurrenceRule { Count = 4 });

        Assert.Equal(new[] { At(2026, 8, 12), At(2026, 8, 19), At(2026, 8, 26), At(2026, 9, 2) }, starts);
    }

    [Fact]
    public void EveryOtherTuesday()
    {
        var starts = Starts(At(2026, 8, 11), new RecurrenceRule { Interval = 2, Count = 3 });

        Assert.Equal(new[] { At(2026, 8, 11), At(2026, 8, 25), At(2026, 9, 8) }, starts);
    }

    [Fact]
    public void EverySaturdayAndSunday_InWeekOrder()
    {
        var starts = Starts(At(2026, 8, 15), new RecurrenceRule { DaysOfWeek = new() { "Sunday", "Saturday" }, Count = 5 });

        Assert.Equal(new[] { At(2026, 8, 15), At(2026, 8, 16), At(2026, 8, 22), At(2026, 8, 23), At(2026, 8, 29) }, starts);
    }

    [Fact]
    public void ThirdFridayOfEveryMonth()
    {
        var starts = Starts(At(2026, 8, 21), new RecurrenceRule { Frequency = "Monthly", NthWeekday = 3, Count = 3 });

        Assert.Equal(new[] { At(2026, 8, 21), At(2026, 9, 18), At(2026, 10, 16) }, starts);
    }

    [Fact]
    public void LastFridayOfTheMonth()
    {
        var starts = Starts(At(2026, 8, 28), new RecurrenceRule { Frequency = "Monthly", NthWeekday = -1, Count = 3 });

        Assert.Equal(new[] { At(2026, 8, 28), At(2026, 9, 25), At(2026, 10, 30) }, starts);
    }

    [Fact]
    public void Monthly_OnThe31st_SkipsShortMonths()
    {
        var starts = Starts(At(2026, 7, 31), new RecurrenceRule { Frequency = "Monthly", Count = 3 });

        Assert.Equal(new[] { At(2026, 7, 31), At(2026, 8, 31), At(2026, 10, 31) }, starts);
    }

    [Fact]
    public void UntilIsInclusive_AndWithoutAnEndItStopsAtAYear()
    {
        Assert.Equal(3, Starts(At(2026, 8, 12), new RecurrenceRule { Until = At(2026, 8, 26, 0) }).Count);

        var open = Starts(At(2026, 8, 12), new RecurrenceRule());
        Assert.InRange(open.Count, 52, 53);
    }

    [Fact]
    public void TheTimeOfDayStaysTheSame_AcrossDaylightSavingChanges()
    {
        // The clocks change in the US on 2026-11-01. Wall-clock times do not move.
        var slots = RecurrenceEngine.Generate(At(2026, 10, 28), At(2026, 10, 28, 20), At(2026, 10, 28, 17), new RecurrenceRule { Count = 3 });

        Assert.All(slots, s => Assert.Equal(18, s.Start.Hour));
        Assert.All(slots, s => Assert.Equal(TimeSpan.FromHours(2), s.End - s.Start));
        Assert.All(slots, s => Assert.Equal(TimeSpan.FromHours(1), s.Start - s.Doors));
    }

    [Fact]
    public void TheUtcMoment_FollowsTheZone_ThroughDaylightSaving()
    {
        var summer = RecurrenceEngine.ToUtcInZone(At(2026, 7, 1), "America/New_York");
        var winter = RecurrenceEngine.ToUtcInZone(At(2026, 12, 2), "America/New_York");

        Assert.Equal(22, summer!.Value.Hour);
        Assert.Equal(23, winter!.Value.Hour);
        Assert.Null(RecurrenceEngine.ToUtcInZone(At(2026, 7, 1), null));
        Assert.Null(RecurrenceEngine.ToUtcInZone(At(2026, 7, 1), "Not/AZone"));
    }

    [Fact]
    public void NeverMoreThanTheCap()
    {
        var starts = Starts(At(2026, 1, 5), new RecurrenceRule { Until = At(2100, 1, 1, 0) });

        Assert.Equal(RecurrenceRule.MaxOccurrences, starts.Count);
    }

    [Theory]
    [InlineData("Daily", 1, null, null)]
    [InlineData("Weekly", 0, null, null)]
    [InlineData("Weekly", 13, null, null)]
    [InlineData("Weekly", 1, "Funday", null)]
    [InlineData("Weekly", 1, "Monday", null)]
    [InlineData("Monthly", 1, null, 5)]
    [InlineData("Monthly", 1, null, 0)]
    public void ABadRule_IsRejected(string frequency, int interval, string? day, int? nth)
    {
        var rule = new RecurrenceRule { Frequency = frequency, Interval = interval, NthWeekday = nth, DaysOfWeek = day == null ? null : new() { day } };

        // 2026-08-12 is a Wednesday, so "Monday" alone does not include the first date.
        Assert.NotNull(RecurrenceEngine.Validate(rule, At(2026, 8, 12)));
    }

    [Fact]
    public void ARuleCountOrEndThatMakesNoSense_IsRejected()
    {
        Assert.NotNull(RecurrenceEngine.Validate(new RecurrenceRule { Count = 0 }, At(2026, 8, 12)));
        Assert.NotNull(RecurrenceEngine.Validate(new RecurrenceRule { Count = 1000 }, At(2026, 8, 12)));
        Assert.NotNull(RecurrenceEngine.Validate(new RecurrenceRule { Until = At(2026, 8, 1) }, At(2026, 8, 12)));
        Assert.Null(RecurrenceEngine.Validate(new RecurrenceRule { Count = 5 }, At(2026, 8, 12)));
    }

    // ---- the endpoints

    private static async Task<(DbContextOptions<TAGDBContext> Options, int EventId)> SeedAsync(string name, EventStatus status = EventStatus.Draft, string? zone = "America/New_York")
    {
        var options = CreateOptions($"eventrecur-{name}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = VenueId, Name = "Hall", AddressID = AddressId, IsPublished = true }, OwnerId);
        await using var seed = new TAGDBContext(options);
        foreach (var id in new[] { OwnerId, ReadOnlyId, StrangerId })
        {
            seed.Users.Add(new User { UserID = id, EmailOne = $"u{id}@example.com", Username = $"user{id}" });
        }

        var start = At(2027, 8, 11);
        var @event = new Event
        {
            Title = "Class", Title_Plaintext = "Class", Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co",
            Path = $"class-{Guid.NewGuid():N}", VenueID = VenueId, StartTime = start, EndTime = start.AddHours(2), Doors = start.AddMinutes(-30),
            StatusID = status, TimeZoneId = zone, MaxOccupancy = 20,
        };
        seed.Events.Add(@event);
        seed.EventHosts.Add(new EventHost { HostType = EventHost.UserType, HostID = ReadOnlyId, Role = EventRole.ReadOnly, Event = @event });
        await seed.SaveChangesAsync();
        return (options, @event.EventID);
    }

    private static EventOccurrenceController Controller(TAGDBContext context, int? userId) => new(context)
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

    private static async Task<List<EventOccurrence>> RowsAsync(DbContextOptions<TAGDBContext> options, int eventId)
    {
        await using var context = new TAGDBContext(options);
        return await context.EventOccurrences.AsNoTracking().Where(o => o.EventID == eventId).OrderBy(o => o.StartTime).ToListAsync();
    }

    [Fact]
    public async Task SettingARule_CreatesTheDates_IncludingTheFirst()
    {
        var (options, id) = await SeedAsync(nameof(SettingARule_CreatesTheDates_IncludingTheFirst));
        await using var context = new TAGDBContext(options);

        var result = await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Count = 4 });

        Assert.Equal(200, Status(result));
        var rows = await RowsAsync(options, id);
        Assert.Equal(4, rows.Count);
        Assert.Equal(At(2027, 8, 11), rows[0].StartTime);
        Assert.NotNull(rows[0].StartUtc);
        Assert.Equal(TimeSpan.FromMinutes(30), rows[0].StartTime - rows[0].Doors);
    }

    [Fact]
    public async Task WithoutATimeZone_TheUtcMomentIsLeftEmpty()
    {
        var (options, id) = await SeedAsync(nameof(WithoutATimeZone_TheUtcMomentIsLeftEmpty), zone: null);
        await using var context = new TAGDBContext(options);

        await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Count = 2 });

        Assert.All(await RowsAsync(options, id), r => Assert.Null(r.StartUtc));
    }

    [Fact]
    public async Task ChangingTheRule_KeepsDatesEditedByHand_AndFollowsTheRuleForTheRest()
    {
        var (options, id) = await SeedAsync(nameof(ChangingTheRule_KeepsDatesEditedByHand_AndFollowsTheRuleForTheRest), zone: null);
        await using (var context = new TAGDBContext(options))
        {
            await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Count = 4 });
        }

        int second = (await RowsAsync(options, id))[1].EventOccurrenceID;
        await using (var context = new TAGDBContext(options))
        {
            Assert.Equal(200, Status(await Controller(context, OwnerId).CancelOccurrence(id, second)));
        }

        await using (var context = new TAGDBContext(options))
        {
            await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Interval = 2, Count = 3 });
        }

        var rows = await RowsAsync(options, id);
        Assert.Contains(rows, r => r.EventOccurrenceID == second && r.Status == OccurrenceStatus.Cancelled);
        Assert.Contains(rows, r => r.StartTime == At(2027, 8, 25) && !r.IsModified);
        Assert.DoesNotContain(rows, r => r.StartTime == At(2027, 9, 1));
    }

    [Fact]
    public async Task ReSettingTheSameRule_DoesNotDuplicateDates()
    {
        var (options, id) = await SeedAsync(nameof(ReSettingTheSameRule_DoesNotDuplicateDates));
        for (var i = 0; i < 2; i++)
        {
            await using var context = new TAGDBContext(options);
            await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Count = 4 });
        }

        Assert.Equal(4, (await RowsAsync(options, id)).Count);
    }

    [Fact]
    public async Task EditingOneDate_MovesItOnly_AndMarksIt()
    {
        var (options, id) = await SeedAsync(nameof(EditingOneDate_MovesItOnly_AndMarksIt));
        await using (var context = new TAGDBContext(options))
        {
            await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Count = 3 });
        }

        var target = (await RowsAsync(options, id))[1];
        await using (var context = new TAGDBContext(options))
        {
            var moved = await Controller(context, OwnerId).UpdateOccurrence(id, target.EventOccurrenceID, new OccurrenceUpdateRequest { StartTime = At(2027, 8, 19, 19), EndTime = At(2027, 8, 19, 21), CapacityOverride = 10 });
            Assert.Equal(200, Status(moved));
        }

        var rows = await RowsAsync(options, id);
        var changed = rows.Single(r => r.EventOccurrenceID == target.EventOccurrenceID);
        Assert.Equal(At(2027, 8, 19, 19), changed.StartTime);
        Assert.Equal(target.OriginalStart, changed.OriginalStart);
        Assert.True(changed.IsModified);
        Assert.Equal(10, changed.CapacityOverride);
        Assert.Equal(1, rows.Count(r => r.IsModified));
    }

    [Theory]
    [InlineData(25, 400)]
    [InlineData(-1, 400)]
    [InlineData(20, 200)]
    public async Task ACapacityOverride_CannotExceedTheEventsCapacity(int capacity, int expected)
    {
        var (options, id) = await SeedAsync($"{nameof(ACapacityOverride_CannotExceedTheEventsCapacity)}-{capacity}");
        await using (var context = new TAGDBContext(options))
        {
            await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Count = 2 });
        }

        var row = (await RowsAsync(options, id))[0];
        await using var update = new TAGDBContext(options);

        var result = await Controller(update, OwnerId).UpdateOccurrence(id, row.EventOccurrenceID, new OccurrenceUpdateRequest { CapacityOverride = capacity });

        Assert.Equal(expected, Status(result));
    }

    [Fact]
    public async Task ADateCannotMoveOntoAnotherDate_OrEndBeforeItStarts()
    {
        var (options, id) = await SeedAsync(nameof(ADateCannotMoveOntoAnotherDate_OrEndBeforeItStarts));
        await using (var context = new TAGDBContext(options))
        {
            await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Count = 3 });
        }

        var rows = await RowsAsync(options, id);
        await using var update = new TAGDBContext(options);
        var controller = Controller(update, OwnerId);

        Assert.Equal(409, Status(await controller.UpdateOccurrence(id, rows[1].EventOccurrenceID, new OccurrenceUpdateRequest { StartTime = rows[2].StartTime, EndTime = rows[2].EndTime })));
        Assert.Equal(400, Status(await controller.UpdateOccurrence(id, rows[1].EventOccurrenceID, new OccurrenceUpdateRequest { EndTime = rows[1].StartTime.AddHours(-1) })));
    }

    [Fact]
    public async Task ClearingTheRule_RemovesUntouchedDates_AndKeepsEditedOnes()
    {
        var (options, id) = await SeedAsync(nameof(ClearingTheRule_RemovesUntouchedDates_AndKeepsEditedOnes));
        await using (var context = new TAGDBContext(options))
        {
            await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Count = 3 });
        }

        var second = (await RowsAsync(options, id))[1];
        await using (var context = new TAGDBContext(options))
        {
            await Controller(context, OwnerId).CancelOccurrence(id, second.EventOccurrenceID);
            Assert.Equal(204, Status(await Controller(context, OwnerId).ClearRecurrence(id)));
        }

        var rows = await RowsAsync(options, id);
        Assert.Single(rows);
        Assert.Equal(second.EventOccurrenceID, rows[0].EventOccurrenceID);
        await using var check = new TAGDBContext(options);
        Assert.Null((await check.Events.AsNoTracking().SingleAsync()).RecurrenceRule);
    }

    [Theory]
    [InlineData(OwnerId, 200)]
    [InlineData(ReadOnlyId, 403)]
    [InlineData(StrangerId, 404)]
    public async Task OnlyAdminsAndAbove_CanSetTheRule(int userId, int expected)
    {
        var (options, id) = await SeedAsync($"{nameof(OnlyAdminsAndAbove_CanSetTheRule)}-{userId}");
        await using var context = new TAGDBContext(options);

        Assert.Equal(expected, Status(await Controller(context, userId).SetRecurrence(id, new RecurrenceRule { Count = 2 })));
        Assert.Equal(expected == 200 ? 2 : 0, (await RowsAsync(options, id)).Count);
    }

    [Fact]
    public async Task AnonymousVisitors_CannotChangeTheRule()
    {
        var (options, id) = await SeedAsync(nameof(AnonymousVisitors_CannotChangeTheRule));
        await using var context = new TAGDBContext(options);

        Assert.Equal(401, Status(await Controller(context, null).SetRecurrence(id, new RecurrenceRule { Count = 2 })));
    }

    [Fact]
    public async Task ABadRule_IsRefusedWithAReason_AndNothingIsSaved()
    {
        var (options, id) = await SeedAsync(nameof(ABadRule_IsRefusedWithAReason_AndNothingIsSaved));
        await using var context = new TAGDBContext(options);

        var result = await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Frequency = "Daily" });

        Assert.Equal(400, Status(result));
        Assert.Empty(await RowsAsync(options, id));
    }

    [Fact]
    public async Task ADraftsDates_AreOnlyListedToThePeopleInvolved_AndAPublishedEventsToEveryone()
    {
        var (options, id) = await SeedAsync(nameof(ADraftsDates_AreOnlyListedToThePeopleInvolved_AndAPublishedEventsToEveryone));
        await using (var context = new TAGDBContext(options))
        {
            await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Count = 2 });
        }

        await using (var context = new TAGDBContext(options))
        {
            Assert.Equal(404, Status(await Controller(context, null).GetOccurrences(id)));
            Assert.Equal(404, Status(await Controller(context, StrangerId).GetOccurrences(id)));
            Assert.Equal(200, Status(await Controller(context, ReadOnlyId).GetOccurrences(id)));
            context.Events.Single().StatusID = EventStatus.Published;
            await context.SaveChangesAsync();
        }

        await using var published = new TAGDBContext(options);
        var ok = Assert.IsType<OkObjectResult>(await Controller(published, null).GetOccurrences(id));
        Assert.Equal(false, Prop(ok.Value!, "CanManage"));
        Assert.Equal(2, ((System.Collections.IEnumerable)Prop(ok.Value!, "Occurrences")!).Cast<object>().Count());
    }

    [Fact]
    public async Task ACancelledEvent_CannotHaveItsDatesChangedByAnOwner()
    {
        var (options, id) = await SeedAsync(nameof(ACancelledEvent_CannotHaveItsDatesChangedByAnOwner), EventStatus.Cancelled);
        await using var context = new TAGDBContext(options);

        Assert.Equal(409, Status(await Controller(context, OwnerId).SetRecurrence(id, new RecurrenceRule { Count = 2 })));
    }
}
