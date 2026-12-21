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

// Story #508: when a report is handled, the reporter is told it was reviewed and the other moderators are told it was handled.
public class ContentReportResolutionNotificationTests
{
    private const int Reporter = 3;
    private const int Moderator = 2;
    private const int OtherModerator = 4;
    private const int BannedModerator = 5;
    private const int Ordinary = 6;
    private const int ReportId = 50;

    private static ControllerContext As(int userId) => new()
    {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "test")) },
    };

    private static async Task<DbContextOptions<TAGDBContext>> SeedAsync(string name, int reporter = Reporter, string status = "New")
    {
        var options = CreateOptions(name);
        await using var seed = new TAGDBContext(options);
        seed.Users.AddRange(
            new User { UserID = Reporter, EmailOne = "reporter@example.com", Username = "reporter", PreferredName = "Rita Reporter" },
            new User { UserID = Moderator, EmailOne = "mod@example.com", Username = "mod", PreferredName = "Mona Moderator", Moderator = true },
            new User { UserID = OtherModerator, EmailOne = "mod2@example.com", Username = "mod2", Moderator = true },
            new User { UserID = BannedModerator, EmailOne = "mod3@example.com", Username = "mod3", Moderator = true, MembershipBanned = true },
            new User { UserID = Ordinary, EmailOne = "user@example.com", Username = "user" });
        seed.Staffs.Add(new Staff { StaffID = 20, UserID = Moderator, Active = true, Note = string.Empty, StaffRoleID = 1 });
        seed.ContentReports.Add(new ContentReport { ContentReportID = ReportId, ReporterUserID = reporter, TargetType = "Listing", TargetID = 9, Description = "Looks wrong", Status = status });
        await seed.SaveChangesAsync();
        return options;
    }

    private static ContentReportController Controller(TAGDBContext context, int userId) =>
        new(context) { ControllerContext = As(userId) };

    private static Task<ActionResult<ModerationActionDTO>> Act(ContentReportController controller, string type, string? note = null) =>
        controller.CreateAction(new CreateModerationActionDTO { ContentReportID = ReportId, ActionType = type, Note = note });

    private sealed class FailingNotifier(TAGDBContext context) : ModerationNotifier(context)
    {
        public override Task ReportHandledAsync(int reportId, int reporterUserId, int actingUserId, string targetType, string finalStatus, long stamp) =>
            throw new InvalidOperationException("boom");
    }

    private static List<UserNotification> Made(TAGDBContext context, string kind) =>
        context.UserNotifications.AsNoTracking().Where(n => n.Kind == kind).OrderBy(n => n.UserID).ToList();

    [Fact]
    public async Task DismissingAReportTellsTheReporterItWasReviewedAndTheOtherModeratorsItWasHandled()
    {
        var options = await SeedAsync(nameof(DismissingAReportTellsTheReporterItWasReviewedAndTheOtherModeratorsItWasHandled));
        await using var context = new TAGDBContext(options);

        Assert.NotNull((await Act(Controller(context, Moderator), "dismiss", "secret internal note")).Value);

        var reviewed = Assert.Single(Made(context, NotificationKinds.ContentReportReviewed));
        Assert.Equal(Reporter, reviewed.UserID);
        Assert.Equal("Your report was reviewed", reviewed.Title);
        Assert.Equal("/portal/user", reviewed.Url);

        var handled = Assert.Single(Made(context, NotificationKinds.ContentReportHandled));
        Assert.Equal(OtherModerator, handled.UserID);
        Assert.Equal("A Listing report was dismissed. See the moderation portal for details.", handled.Body);
        Assert.Equal("/portal/staff/moderation", handled.Url);

        // Nothing the moderator wrote or who they are reaches anyone.
        Assert.All(context.UserNotifications, n =>
        {
            Assert.DoesNotContain("secret", n.Title + n.Body);
            Assert.DoesNotContain("Mona", n.Title + n.Body);
            Assert.DoesNotContain("Looks wrong", n.Title + n.Body);
        });
        Assert.DoesNotContain(context.UserNotifications, n => n.UserID is Moderator or BannedModerator or Ordinary);
    }

    [Fact]
    public async Task ChangingTheStatusToResolvedNotifiesOnceAndOnlyWhenItMovesFromOpenToFinished()
    {
        var options = await SeedAsync(nameof(ChangingTheStatusToResolvedNotifiesOnceAndOnlyWhenItMovesFromOpenToFinished));
        await using var context = new TAGDBContext(options);
        var moderator = Controller(context, Moderator);

        Assert.IsType<NoContentResult>(await moderator.UpdateStatus(ReportId, new UpdateReportStatusDTO { Status = "UnderReview" }));
        Assert.Empty(context.UserNotifications);

        Assert.IsType<NoContentResult>(await moderator.UpdateStatus(ReportId, new UpdateReportStatusDTO { Status = "Resolved", ResolutionNote = "Handled" }));
        Assert.Single(Made(context, NotificationKinds.ContentReportReviewed));
        Assert.Equal("A Listing report was resolved. See the moderation portal for details.", Assert.Single(Made(context, NotificationKinds.ContentReportHandled)).Body);

        // Already finished: changing the note or priority, or repeating the status, tells nobody again.
        Assert.IsType<NoContentResult>(await moderator.UpdateStatus(ReportId, new UpdateReportStatusDTO { Status = "Resolved", Priority = 2 }));
        Assert.Equal(2, await context.UserNotifications.CountAsync());
    }

    [Fact]
    public async Task NotesAndEscalationsAreNotAHandOver()
    {
        var options = await SeedAsync(nameof(NotesAndEscalationsAreNotAHandOver));
        await using var context = new TAGDBContext(options);
        var moderator = Controller(context, Moderator);

        await Act(moderator, "Note", "thinking about it");
        await Act(moderator, "Escalate");

        Assert.Empty(context.UserNotifications);
    }

    [Fact]
    public async Task AReportThatIsReopenedAndHandledAgainNotifiesAgain()
    {
        var options = await SeedAsync(nameof(AReportThatIsReopenedAndHandledAgainNotifiesAgain));
        await using var context = new TAGDBContext(options);
        var moderator = Controller(context, Moderator);

        await Act(moderator, "Dismiss");
        await Task.Delay(5);
        await moderator.UpdateStatus(ReportId, new UpdateReportStatusDTO { Status = "UnderReview" });
        await Task.Delay(5);
        await moderator.UpdateStatus(ReportId, new UpdateReportStatusDTO { Status = "Resolved" });

        Assert.Equal(2, Made(context, NotificationKinds.ContentReportReviewed).Count);
        Assert.Equal(2, Made(context, NotificationKinds.ContentReportHandled).Count);
    }

    [Fact]
    public async Task ANotifierCalledTwiceForTheSameHandOverMakesNoDuplicates()
    {
        var options = await SeedAsync(nameof(ANotifierCalledTwiceForTheSameHandOverMakesNoDuplicates));
        await using var context = new TAGDBContext(options);
        var notifier = new ModerationNotifier(context);

        await notifier.ReportHandledAsync(ReportId, Reporter, Moderator, "Artist", "Resolved", 123);
        await notifier.ReportHandledAsync(ReportId, Reporter, Moderator, "Artist", "Resolved", 123);

        Assert.Equal(2, await context.UserNotifications.CountAsync());
    }

    [Fact]
    public async Task AModeratorWhoReportedGetsTheReviewedNoticeButNotTheHandledOne()
    {
        var options = await SeedAsync(nameof(AModeratorWhoReportedGetsTheReviewedNoticeButNotTheHandledOne), reporter: OtherModerator);
        await using var context = new TAGDBContext(options);

        await Act(Controller(context, Moderator), "Dismiss");

        Assert.Equal(OtherModerator, Assert.Single(Made(context, NotificationKinds.ContentReportReviewed)).UserID);
        Assert.Empty(Made(context, NotificationKinds.ContentReportHandled));
    }

    [Fact]
    public async Task AModeratorHandlingTheirOwnReportIsNotToldAboutIt()
    {
        var options = await SeedAsync(nameof(AModeratorHandlingTheirOwnReportIsNotToldAboutIt), reporter: Moderator);
        await using var context = new TAGDBContext(options);

        await Act(Controller(context, Moderator), "Dismiss");

        Assert.Empty(Made(context, NotificationKinds.ContentReportReviewed));
        Assert.Equal(OtherModerator, Assert.Single(Made(context, NotificationKinds.ContentReportHandled)).UserID);
    }

    [Fact]
    public async Task AReporterWhoNoLongerExistsIsSkippedWithoutAnError()
    {
        var options = await SeedAsync(nameof(AReporterWhoNoLongerExistsIsSkippedWithoutAnError), reporter: 999);
        await using var context = new TAGDBContext(options);

        Assert.NotNull((await Act(Controller(context, Moderator), "Dismiss")).Value);

        Assert.Empty(Made(context, NotificationKinds.ContentReportReviewed));
        Assert.Single(Made(context, NotificationKinds.ContentReportHandled));
    }

    [Fact]
    public async Task AFailingNotificationNeverStopsTheModerationChange()
    {
        var options = await SeedAsync(nameof(AFailingNotificationNeverStopsTheModerationChange));
        await using var context = new TAGDBContext(options);
        var controller = new ContentReportController(context, notifier: new FailingNotifier(context)) { ControllerContext = As(Moderator) };

        Assert.NotNull((await Act(controller, "Dismiss")).Value);
        Assert.IsType<NoContentResult>(await controller.UpdateStatus(ReportId, new UpdateReportStatusDTO { Status = "UnderReview" }));
        Assert.IsType<NoContentResult>(await controller.UpdateStatus(ReportId, new UpdateReportStatusDTO { Status = "Resolved" }));

        Assert.Equal("Resolved", (await context.ContentReports.AsNoTracking().SingleAsync()).Status);
        Assert.Single(context.ModerationActions);
        Assert.Empty(context.UserNotifications);
    }

    [Fact]
    public async Task TheReporterSeesTheNoticeInTheirNotifications()
    {
        var options = await SeedAsync(nameof(TheReporterSeesTheNoticeInTheirNotifications));
        await using var context = new TAGDBContext(options);
        await Act(Controller(context, Moderator), "Dismiss");

        var response = await new NotificationController(context) { ControllerContext = As(Reporter) }.GetMine();
        var value = Assert.IsType<OkObjectResult>(response).Value;
        var items = ((System.Collections.IEnumerable)Prop(value, "Items")!).Cast<object>().ToList();

        Assert.Equal(1, (int)Prop(value, "UnreadCount")!);
        Assert.Equal(NotificationKinds.ContentReportReviewed, Prop(Assert.Single(items), "Kind"));
    }
}
