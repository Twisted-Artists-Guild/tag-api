using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #507: when content is reported, every moderator (except the reporter) is told there is something to review.
public class ContentReportNotificationTests
{
    private const int Reporter = 3;
    private const int Moderator = 2;
    private const int OtherModerator = 4;
    private const int BannedModerator = 5;
    private const int Ordinary = 6;

    private static ControllerContext As(int userId) => new()
    {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "test")) },
    };

    private static async Task<DbContextOptions<TAGDBContext>> SeedAsync(string name, bool reporterIsModerator = false)
    {
        var options = CreateOptions(name);
        await using var seed = new TAGDBContext(options);
        seed.Users.AddRange(
            new User { UserID = Reporter, EmailOne = "reporter@example.com", Username = "reporter", Moderator = reporterIsModerator },
            new User { UserID = Moderator, EmailOne = "mod@example.com", Username = "mod", Moderator = true },
            new User { UserID = OtherModerator, EmailOne = "mod2@example.com", Username = "mod2", Moderator = true },
            new User { UserID = BannedModerator, EmailOne = "mod3@example.com", Username = "mod3", Moderator = true, MembershipBanned = true },
            new User { UserID = Ordinary, EmailOne = "user@example.com", Username = "user" });
        await seed.SaveChangesAsync();
        return options;
    }

    private static CreateContentReportDTO Report(string type = "listing") => new() { TargetType = type, TargetID = 9, Description = "Looks wrong", TargetURL = "/listing/9" };

    private sealed class FailingNotifier(TAGDBContext context) : ModerationNotifier(context)
    {
        public override Task ReportCreatedAsync(int reportId, int reporterUserId, string targetType) =>
            throw new InvalidOperationException("boom");
    }

    [Fact]
    public async Task FilingAReportNotifiesEveryModeratorExceptTheReporterAndBannedOnes()
    {
        var options = await SeedAsync(nameof(FilingAReportNotifiesEveryModeratorExceptTheReporterAndBannedOnes));
        await using var context = new TAGDBContext(options);

        var result = await new ContentReportController(context) { ControllerContext = As(Reporter) }.Create(Report());
        var reportId = Assert.IsType<ContentReportSummaryDTO>(Assert.IsType<CreatedAtActionResult>(result.Result).Value).ContentReportID;

        var notifications = await context.UserNotifications.OrderBy(n => n.UserID).ToListAsync();
        Assert.Equal(new[] { Moderator, OtherModerator }, notifications.Select(n => n.UserID));
        Assert.All(notifications, n =>
        {
            Assert.Equal(NotificationKinds.ContentReportNew, n.Kind);
            Assert.Equal("New content report to review", n.Title);
            Assert.Equal("New Listing report. Open the moderation portal to review it.", n.Body);
            Assert.Equal("/portal/staff/moderation", n.Url);
            Assert.Null(n.EventID);
            Assert.Null(n.ReadAt);
            Assert.Equal($"content-report-new:{reportId}:{n.UserID}", n.DedupeKey);
        });
    }

    [Fact]
    public async Task AModeratorWhoReportsIsNotNotifiedOfTheirOwnReport()
    {
        var options = await SeedAsync(nameof(AModeratorWhoReportsIsNotNotifiedOfTheirOwnReport), reporterIsModerator: true);
        await using var context = new TAGDBContext(options);

        await new ContentReportController(context) { ControllerContext = As(Reporter) }.Create(Report());

        Assert.DoesNotContain(context.UserNotifications, n => n.UserID == Reporter);
        Assert.Equal(2, await context.UserNotifications.CountAsync());
    }

    [Fact]
    public async Task NotifyingTwiceForTheSameReportCreatesNoDuplicates()
    {
        var options = await SeedAsync(nameof(NotifyingTwiceForTheSameReportCreatesNoDuplicates));
        await using var context = new TAGDBContext(options);
        var notifier = new ModerationNotifier(context);

        await notifier.ReportCreatedAsync(7, Reporter, "Artist");
        await notifier.ReportCreatedAsync(7, Reporter, "Artist");
        await notifier.ReportCreatedAsync(8, Reporter, "Artist");

        Assert.Equal(4, await context.UserNotifications.CountAsync());
        Assert.Equal(4, await context.UserNotifications.Select(n => n.DedupeKey).Distinct().CountAsync());
    }

    [Fact]
    public async Task OnlyAKnownTargetTypeIsPutIntoTheText()
    {
        var options = await SeedAsync(nameof(OnlyAKnownTargetTypeIsPutIntoTheText));
        await using var context = new TAGDBContext(options);

        await new ModerationNotifier(context).ReportCreatedAsync(1, Reporter, "<script>alert(1)</script>");

        Assert.All(context.UserNotifications, n => Assert.Equal("New item report. Open the moderation portal to review it.", n.Body));
    }

    [Fact]
    public async Task AFailingNotificationNeverStopsTheReportFromBeingSaved()
    {
        var options = await SeedAsync(nameof(AFailingNotificationNeverStopsTheReportFromBeingSaved));
        await using var context = new TAGDBContext(options);
        var controller = new ContentReportController(context, notifier: new FailingNotifier(context)) { ControllerContext = As(Reporter) };

        var result = await controller.Create(Report());

        Assert.IsType<CreatedAtActionResult>(result.Result);
        Assert.Single(context.ContentReports);
        Assert.Empty(context.UserNotifications);
    }

    [Fact]
    public async Task ModeratorsSeeTheNoticeInTheirNotificationsAndOthersDoNot()
    {
        var options = await SeedAsync(nameof(ModeratorsSeeTheNoticeInTheirNotificationsAndOthersDoNot));
        await using var context = new TAGDBContext(options);
        await new ContentReportController(context) { ControllerContext = As(Reporter) }.Create(Report());

        async Task<(int Unread, string?[] Kinds)> Mine(int userId)
        {
            var response = await new NotificationController(context) { ControllerContext = As(userId) }.GetMine();
            var value = Assert.IsType<OkObjectResult>(response).Value;
            var items = ((System.Collections.IEnumerable)Prop(value, "Items")!).Cast<object>();
            return ((int)Prop(value, "UnreadCount")!, items.Select(item => (string?)Prop(item, "Kind")).ToArray());
        }

        var moderator = await Mine(Moderator);
        Assert.Equal(1, moderator.Unread);
        Assert.Equal(new[] { NotificationKinds.ContentReportNew }, moderator.Kinds);
        Assert.Equal(0, (await Mine(Ordinary)).Unread);
        Assert.Equal(0, (await Mine(Reporter)).Unread);
    }
}
