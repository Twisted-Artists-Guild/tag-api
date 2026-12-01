using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #426: checking tickets in at the door. The scan outcomes, the check-in window, who may scan, and the summary.
public class CheckInTests
{
    private const int StaffId = 1;
    private const int OwnerId = 10;
    private const int AdminId = 31;
    private const int EventStaffId = 32;
    private const int CheckInId = 33;
    private const int ReadOnlyId = 34;
    private const int StrangerId = 40;
    private const int BuyerId = 50;
    private const int VenueId = 1;

    // Aug 11 2027 in New York is UTC-4: doors 18:30 -> 22:30Z, start 19:00 -> 23:00Z, end 21:00 -> 01:00Z (Aug 12).
    private static readonly DateTime Start = new(2027, 8, 11, 19, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Doors = new(2027, 8, 11, 18, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2027, 8, 11, 21, 0, 0, DateTimeKind.Utc);

    private sealed class FakeTime : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FakeTime(DateTime utc) => _now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private static DateTime Utc(int day, int hour, int minute, int second = 0) => new(2027, 8, day, hour, minute, second, DateTimeKind.Utc);

    private static string Key(byte seed) => Convert.ToBase64String(Enumerable.Repeat(seed, 32).ToArray());

    private static TicketQrSigner Signer(byte seed = 1) =>
        new(Options.Create(new TicketQrOptions { ActiveKeyId = "k1", Keys = new() { ["k1"] = Key(seed) } }));

    private static TicketQrSigner NoSigner() => new(Options.Create(new TicketQrOptions()));

    private sealed record Setup(DbContextOptions<TAGDBContext> Options, int EventId, int[] Dates);

    private static async Task<Setup> SeedAsync(string name, string? zone = "America/New_York", int window = 60, bool recurring = false, EventStatus status = EventStatus.Published)
    {
        var options = CreateOptions($"checkin-{name}");
        await VenueTestSupport.SeedAsync(options, new Venue { VenueID = VenueId, Name = "Hall", AddressID = AddressId, IsPublished = true }, OwnerId, StaffId);
        await using var seed = new TAGDBContext(options);
        foreach (var id in new[] { OwnerId, AdminId, EventStaffId, CheckInId, ReadOnlyId, StrangerId, BuyerId })
        {
            seed.Users.Add(new User { UserID = id, EmailOne = $"u{id}@example.com", Username = $"user{id}" });
        }

        var @event = new Event
        {
            Title = "Class", Title_Plaintext = "Class", Description = "<p>x</p>", Description_Plaintext = "x", PointOfContact = "a@b.co",
            Path = "wednesday-class", VenueID = VenueId, StartTime = Start, EndTime = End, Doors = Doors, StatusID = status,
            TimeZoneId = zone, CheckInWindowMinutes = window, RecurrenceRule = recurring ? "{}" : null,
        };
        seed.Events.Add(@event);
        await seed.SaveChangesAsync();
        seed.EventTicketTypes.Add(new EventTicketType { EventID = @event.EventID, Name = "General", Quantity = 50 });
        seed.EventHosts.AddRange(
            new EventHost { EventID = @event.EventID, HostType = EventHost.UserType, HostID = AdminId, Role = EventRole.Admin },
            new EventHost { EventID = @event.EventID, HostType = EventHost.UserType, HostID = EventStaffId, Role = EventRole.Staff },
            new EventHost { EventID = @event.EventID, HostType = EventHost.UserType, HostID = CheckInId, Role = EventRole.CheckIn },
            new EventHost { EventID = @event.EventID, HostType = EventHost.UserType, HostID = ReadOnlyId, Role = EventRole.ReadOnly });

        var dates = new List<EventOccurrence>();
        if (recurring)
        {
            for (var i = 0; i < 2; i++)
            {
                dates.Add(new EventOccurrence
                {
                    EventID = @event.EventID, OriginalStart = Start.AddDays(7 * i), StartTime = Start.AddDays(7 * i), EndTime = End.AddDays(7 * i), Doors = Doors.AddDays(7 * i),
                });
            }

            seed.EventOccurrences.AddRange(dates);
        }

        await seed.SaveChangesAsync();
        return new Setup(options, @event.EventID, dates.Select(d => d.EventOccurrenceID).ToArray());
    }

    private static int _tokenCounter;

    // Adds a ticket and returns its id and the signed code a phone would show.
    private static async Task<(int Id, string Payload)> TicketAsync(Setup s, EventTicketStatus status = EventTicketStatus.Active, int? occurrenceId = null, byte keySeed = 1)
    {
        var token = Convert.ToHexString(BitConverter.GetBytes(Interlocked.Increment(ref _tokenCounter)).Concat(new byte[12]).ToArray()).ToLowerInvariant();
        await using var seed = new TAGDBContext(s.Options);
        var typeId = (await seed.EventTicketTypes.AsNoTracking().FirstAsync(t => t.EventID == s.EventId)).EventTicketTypeID;
        var start = occurrenceId.HasValue ? (await seed.EventOccurrences.AsNoTracking().FirstAsync(o => o.EventOccurrenceID == occurrenceId)).StartTime : Start;
        var ticket = new EventTicket
        {
            EventID = s.EventId, OccurrenceID = occurrenceId, EventTicketTypeID = typeId, OwnerUserID = BuyerId, TicketCode = token, Status = status,
            AttendeeName = "Alex Buyer", TicketIdentifier = TicketIdentity.Build(start, "wednesday-class", token),
        };
        seed.EventTickets.Add(ticket);
        await seed.SaveChangesAsync();
        return (ticket.EventTicketID, Signer(keySeed).Sign(s.EventId, ticket.TicketIdentifier!)!);
    }

    private static CheckInController Controller(TAGDBContext context, int? userId, DateTime now, TicketQrSigner? signer = null) =>
        new(context, signer ?? Signer(), new FakeTime(now))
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

    private sealed record Outcome(int Status, string? Result, bool Admitted, string? Message, object? Value);

    private static async Task<Outcome> ScanAsync(Setup s, string? payload, DateTime now, int user = CheckInId, int? occurrenceId = null, string? device = null, TicketQrSigner? signer = null)
    {
        await using var context = new TAGDBContext(s.Options);
        var result = await Controller(context, user, now, signer).Scan(s.EventId, new CheckInRequest { Code = payload, OccurrenceId = occurrenceId, DeviceInfo = device });
        var status = Status(result);
        return result is OkObjectResult ok
            ? new Outcome(status, (string?)Prop(ok.Value!, "Result"), (bool)Prop(ok.Value!, "Admitted")!, (string?)Prop(ok.Value!, "Message"), ok.Value)
            : new Outcome(status, null, false, null, null);
    }

    private static readonly DateTime DoorsOpen = Utc(11, 22, 30);
    private static readonly DateTime Midway = Utc(11, 23, 30);

    // ---- a good scan

    [Fact]
    public async Task AValidTicket_IsAdmitted_AndRecordedWithWhoWhenAndWhat()
    {
        var s = await SeedAsync(nameof(AValidTicket_IsAdmitted_AndRecordedWithWhoWhenAndWhat));
        var (id, payload) = await TicketAsync(s);

        var outcome = await ScanAsync(s, payload, Midway, CheckInId, device: "  Pixel 8 / Chrome\u0007  ");

        Assert.Equal(("Admitted", true, 200), (outcome.Result, outcome.Admitted, outcome.Status));
        Assert.Equal("Alex Buyer", Prop(Prop(outcome.Value!, "Ticket")!, "AttendeeName"));
        await using var check = new TAGDBContext(s.Options);
        var scan = await check.EventCheckIns.AsNoTracking().SingleAsync();
        Assert.Equal((id, CheckInId, s.EventId), (scan.EventTicketID, scan.StaffUserID, scan.EventID));
        Assert.Equal("Pixel 8 / Chrome", scan.DeviceInfo);
        Assert.Equal(Midway, scan.ScannedAt);
        Assert.Equal(EventTicketStatus.Used, (await check.EventTickets.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task ATicketCannotBeScannedTwice_AndTheSecondAnswerSaysWhenAndBy()
    {
        var s = await SeedAsync(nameof(ATicketCannotBeScannedTwice_AndTheSecondAnswerSaysWhenAndBy));
        var (_, payload) = await TicketAsync(s);
        await ScanAsync(s, payload, Midway, AdminId);

        var again = await ScanAsync(s, payload, Midway.AddMinutes(5), CheckInId);

        Assert.Equal(("AlreadyUsed", false), (again.Result, again.Admitted));
        Assert.Equal(Midway, Prop(again.Value!, "CheckedInAt"));
        Assert.Equal($"user{AdminId}", Prop(again.Value!, "CheckedInBy"));
        await using var check = new TAGDBContext(s.Options);
        Assert.Single(await check.EventCheckIns.ToListAsync());
    }

    [Fact]
    public async Task AUsedTicketIsReportedAsUsed_EvenAfterTheEventEnded()
    {
        var s = await SeedAsync(nameof(AUsedTicketIsReportedAsUsed_EvenAfterTheEventEnded));
        var (_, payload) = await TicketAsync(s);
        await ScanAsync(s, payload, Midway);

        Assert.Equal("AlreadyUsed", (await ScanAsync(s, payload, Utc(13, 12, 0))).Result);
    }

    // ---- turned away

    [Fact]
    public async Task AForgedOrAlteredCode_IsInvalid_AndNothingIsRecorded()
    {
        var s = await SeedAsync(nameof(AForgedOrAlteredCode_IsInvalid_AndNothingIsRecorded));
        var (_, payload) = await TicketAsync(s);
        var (_, forged) = await TicketAsync(s, keySeed: 9);
        var altered = payload[..^2] + (payload[^2] == 'A' ? "B" : "A") + payload[^1];

        foreach (var code in new[] { forged, altered, "hello", "", "   ", new string('x', 500), null })
        {
            var outcome = await ScanAsync(s, code, Midway);
            Assert.Equal(("Invalid", false), (outcome.Result, outcome.Admitted));
        }

        await using var check = new TAGDBContext(s.Options);
        Assert.Empty(await check.EventCheckIns.ToListAsync());
        Assert.All(await check.EventTickets.ToListAsync(), t => Assert.Equal(EventTicketStatus.Active, t.Status));
    }

    [Fact]
    public async Task ACodeForAnotherEvent_IsTurnedAway()
    {
        var s = await SeedAsync(nameof(ACodeForAnotherEvent_IsTurnedAway));
        var (_, payload) = await TicketAsync(s);
        var other = payload.Replace($"TAGT1.{s.EventId}.", $"TAGT1.{s.EventId + 1}.", StringComparison.Ordinal);
        var otherSigned = Signer().Sign(s.EventId + 1, payload.Split('.')[2])!;

        Assert.Equal("Invalid", (await ScanAsync(s, other, Midway)).Result);
        Assert.Equal("WrongEvent", (await ScanAsync(s, otherSigned, Midway)).Result);
    }

    [Fact]
    public async Task AValidlySignedCodeForATicketThatDoesNotExist_IsNotFound()
    {
        var s = await SeedAsync(nameof(AValidlySignedCodeForATicketThatDoesNotExist_IsNotFound));
        var (_, payload) = await TicketAsync(s);
        var identifier = payload.Split('.')[2];
        var unknown = Signer().Sign(s.EventId, identifier.Replace("_class_", "_class_ffff", StringComparison.Ordinal).Replace("ffff", "abcd", StringComparison.Ordinal))!;
        var mismatchedDate = Signer().Sign(s.EventId, identifier.Replace("20270811", "20270812", StringComparison.Ordinal))!;

        Assert.Equal("NotFound", (await ScanAsync(s, unknown, Midway)).Result);
        Assert.Equal("NotFound", (await ScanAsync(s, mismatchedDate, Midway)).Result);
    }

    [Theory]
    [InlineData(EventTicketStatus.Refunded)]
    [InlineData(EventTicketStatus.Cancelled)]
    public async Task ARefundedOrCancelledTicket_IsNotAdmitted(EventTicketStatus status)
    {
        var s = await SeedAsync($"{nameof(ARefundedOrCancelledTicket_IsNotAdmitted)}-{status}");
        var (_, payload) = await TicketAsync(s, status);

        var outcome = await ScanAsync(s, payload, Midway);

        Assert.Equal(("NotActive", false), (outcome.Result, outcome.Admitted));
        await using var check = new TAGDBContext(s.Options);
        Assert.Empty(await check.EventCheckIns.ToListAsync());
    }

    [Fact]
    public async Task ATicketMarkedUsedWithoutAScanRecord_IsStillUsed()
    {
        var s = await SeedAsync(nameof(ATicketMarkedUsedWithoutAScanRecord_IsStillUsed));
        var (_, payload) = await TicketAsync(s, EventTicketStatus.Used);

        Assert.Equal("AlreadyUsed", (await ScanAsync(s, payload, Midway)).Result);
    }

    [Fact]
    public async Task ACancelledEvent_AdmitsNobody()
    {
        var s = await SeedAsync(nameof(ACancelledEvent_AdmitsNobody), status: EventStatus.Cancelled);
        var (_, payload) = await TicketAsync(s);

        Assert.Equal("EventNotActive", (await ScanAsync(s, payload, Midway)).Result);
    }

    // ---- the check-in window

    [Theory]
    [InlineData(11, 21, 29, 59, "TooEarly")]
    [InlineData(11, 21, 30, 0, "Admitted")]
    [InlineData(11, 22, 30, 0, "Admitted")]
    [InlineData(12, 1, 0, 0, "Admitted")]
    [InlineData(12, 1, 0, 1, "Ended")]
    [InlineData(13, 12, 0, 0, "Ended")]
    public async Task TheDefaultWindow_OpensAnHourBeforeDoors_AndClosesWhenTheEventEnds(int day, int hour, int minute, int second, string expected)
    {
        var s = await SeedAsync($"{nameof(TheDefaultWindow_OpensAnHourBeforeDoors_AndClosesWhenTheEventEnds)}-{day}-{hour}-{minute}-{second}");
        var (_, payload) = await TicketAsync(s);

        var outcome = await ScanAsync(s, payload, Utc(day, hour, minute, second));

        Assert.Equal(expected, outcome.Result);
        if (expected == "TooEarly")
        {
            Assert.Equal(Utc(11, 21, 30), Prop(outcome.Value!, "OpensAtUtc"));
        }
    }

    [Theory]
    [InlineData(0, 22, 29, "TooEarly")]
    [InlineData(0, 22, 30, "Admitted")]
    [InlineData(360, 16, 29, "TooEarly")]
    [InlineData(360, 16, 30, "Admitted")]
    public async Task TheOrganizersWindow_Counts(int window, int hour, int minute, string expected)
    {
        var s = await SeedAsync($"{nameof(TheOrganizersWindow_Counts)}-{window}-{hour}-{minute}", window: window);
        var (_, payload) = await TicketAsync(s);

        Assert.Equal(expected, (await ScanAsync(s, payload, Utc(11, hour, minute))).Result);
    }

    [Theory]
    [InlineData(17, 29, "TooEarly")]
    [InlineData(17, 30, "Admitted")]
    public async Task WithoutATimeZone_TheClockTimesAreTakenAsUtc(int hour, int minute, string expected)
    {
        var s = await SeedAsync($"{nameof(WithoutATimeZone_TheClockTimesAreTakenAsUtc)}-{hour}-{minute}", zone: null);
        var (_, payload) = await TicketAsync(s);

        Assert.Equal(expected, (await ScanAsync(s, payload, Utc(11, hour, minute))).Result);
    }

    [Fact]
    public void TheWindowIsKeptWithinZeroAndSixHours()
    {
        var (opens, closes) = CheckInWindow.For(Doors, End, 9999, null);

        Assert.Equal(Doors.AddHours(-6), opens);
        Assert.Equal(End, closes);
        Assert.Equal(Doors, CheckInWindow.For(Doors, End, -5, null).Opens);
    }

    // ---- recurring events

    [Fact]
    public async Task ATicketIsOnlyGoodOnItsOwnDate()
    {
        var s = await SeedAsync(nameof(ATicketIsOnlyGoodOnItsOwnDate), recurring: true);
        var (_, second) = await TicketAsync(s, occurrenceId: s.Dates[1]);
        var (_, first) = await TicketAsync(s, occurrenceId: s.Dates[0]);

        var wrongDate = await ScanAsync(s, second, Midway, occurrenceId: s.Dates[0]);
        var tooEarly = await ScanAsync(s, second, Midway);
        var admitted = await ScanAsync(s, first, Midway, occurrenceId: s.Dates[0]);

        Assert.Equal("WrongDate", wrongDate.Result);
        Assert.Equal("TooEarly", tooEarly.Result);
        Assert.Equal("Admitted", admitted.Result);
    }

    [Fact]
    public async Task WithoutAChosenDate_TheTicketsOwnDateAndWindowApply()
    {
        var s = await SeedAsync(nameof(WithoutAChosenDate_TheTicketsOwnDateAndWindowApply), recurring: true);
        var (_, second) = await TicketAsync(s, occurrenceId: s.Dates[1]);

        var outcome = await ScanAsync(s, second, Midway.AddDays(7));

        Assert.Equal("Admitted", outcome.Result);
        await using var check = new TAGDBContext(s.Options);
        Assert.Equal(s.Dates[1], (await check.EventCheckIns.AsNoTracking().SingleAsync()).OccurrenceID);
    }

    [Fact]
    public async Task ACancelledDate_AdmitsNobody()
    {
        var s = await SeedAsync(nameof(ACancelledDate_AdmitsNobody), recurring: true);
        var (_, payload) = await TicketAsync(s, occurrenceId: s.Dates[0]);
        await using (var seed = new TAGDBContext(s.Options))
        {
            seed.EventOccurrences.Single(o => o.EventOccurrenceID == s.Dates[0]).Status = OccurrenceStatus.Cancelled;
            await seed.SaveChangesAsync();
        }

        Assert.Equal("EventNotActive", (await ScanAsync(s, payload, Midway)).Result);
    }

    // ---- who may scan

    [Theory]
    [InlineData(OwnerId, 200)]
    [InlineData(StaffId, 200)]
    [InlineData(AdminId, 200)]
    [InlineData(EventStaffId, 200)]
    [InlineData(CheckInId, 200)]
    [InlineData(ReadOnlyId, 403)]
    [InlineData(StrangerId, 404)]
    [InlineData(BuyerId, 404)]
    public async Task OnlyCheckInStaffAndAbove_CanScan(int userId, int expected)
    {
        var s = await SeedAsync($"{nameof(OnlyCheckInStaffAndAbove_CanScan)}-{userId}");
        var (_, payload) = await TicketAsync(s);

        var outcome = await ScanAsync(s, payload, Midway, userId);

        Assert.Equal(expected, outcome.Status);
        await using var check = new TAGDBContext(s.Options);
        Assert.Equal(expected == 200 ? 1 : 0, await check.EventCheckIns.CountAsync());
    }

    [Fact]
    public async Task AnonymousCallers_AreRefused_AndAnUnconfiguredServerSaysSo()
    {
        var s = await SeedAsync(nameof(AnonymousCallers_AreRefused_AndAnUnconfiguredServerSaysSo));
        var (_, payload) = await TicketAsync(s);
        await using var context = new TAGDBContext(s.Options);

        Assert.Equal(401, Status(await Controller(context, null, Midway).Scan(s.EventId, new CheckInRequest { Code = payload })));
        Assert.Equal(503, (await ScanAsync(s, payload, Midway, signer: NoSigner())).Status);
        Assert.Equal(404, Status(await Controller(context, CheckInId, Midway).Scan(99999, new CheckInRequest { Code = payload })));
    }

    [Fact]
    public async Task ABlankDeviceIsNotKept()
    {
        var s = await SeedAsync(nameof(ABlankDeviceIsNotKept));
        var (_, payload) = await TicketAsync(s);

        await ScanAsync(s, payload, Midway, device: "  \t ");

        await using var check = new TAGDBContext(s.Options);
        Assert.Null((await check.EventCheckIns.AsNoTracking().SingleAsync()).DeviceInfo);
    }

    // ---- the summary

    [Fact]
    public async Task TheSummary_CountsValidTickets_AndShowsTheLatestScans()
    {
        var s = await SeedAsync(nameof(TheSummary_CountsValidTickets_AndShowsTheLatestScans));
        var (_, one) = await TicketAsync(s);
        var (_, two) = await TicketAsync(s);
        await TicketAsync(s);
        await TicketAsync(s, EventTicketStatus.Cancelled);
        await ScanAsync(s, one, Midway);
        await ScanAsync(s, two, Midway.AddMinutes(1));
        await using var context = new TAGDBContext(s.Options);

        var ok = Assert.IsType<OkObjectResult>(await Controller(context, CheckInId, Midway).GetSummary(s.EventId));
        var recent = ((System.Collections.IEnumerable)Prop(ok.Value!, "Recent")!).Cast<object>().ToList();

        Assert.Equal(3, Prop(ok.Value!, "Total"));
        Assert.Equal(2, Prop(ok.Value!, "CheckedIn"));
        Assert.Equal(2, recent.Count);
        Assert.Equal(Midway.AddMinutes(1), Prop(recent[0], "ScannedAt"));
        Assert.Equal("Alex Buyer", Prop(recent[0], "AttendeeName"));
    }

    [Fact]
    public async Task TheSummary_CanBeForOneDate_AndNeedsTheSameRoles()
    {
        var s = await SeedAsync(nameof(TheSummary_CanBeForOneDate_AndNeedsTheSameRoles), recurring: true);
        var (_, first) = await TicketAsync(s, occurrenceId: s.Dates[0]);
        await TicketAsync(s, occurrenceId: s.Dates[1]);
        await ScanAsync(s, first, Midway);
        await using var context = new TAGDBContext(s.Options);

        var ok = Assert.IsType<OkObjectResult>(await Controller(context, CheckInId, Midway).GetSummary(s.EventId, s.Dates[0]));

        Assert.Equal((1, 1), ((int)Prop(ok.Value!, "Total")!, (int)Prop(ok.Value!, "CheckedIn")!));
        Assert.Equal(403, Status(await Controller(context, ReadOnlyId, Midway).GetSummary(s.EventId)));
        Assert.Equal(404, Status(await Controller(context, StrangerId, Midway).GetSummary(s.EventId)));
        Assert.Equal(401, Status(await Controller(context, null, Midway).GetSummary(s.EventId)));
    }
}
