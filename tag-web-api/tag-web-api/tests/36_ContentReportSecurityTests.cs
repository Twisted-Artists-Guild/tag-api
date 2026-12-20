using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #504: the content report API needs sign-in, takes identities from the token, and limits moderation to moderators.
public class ContentReportSecurityTests
{
    private const int Reporter = 3;
    private const int Moderator = 2;
    private const int ModeratorWithoutStaffRecord = 4;
    private const int Ordinary = 6;
    private const int StaffRecordOfModerator = 20;

    private static ContentReportController Controller(TAGDBContext context, int? userId)
    {
        var identity = userId.HasValue
            ? new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) }, "test")
            : new ClaimsIdentity();
        return new ContentReportController(context)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } },
        };
    }

    private static async Task<DbContextOptions<TAGDBContext>> SeedAsync(string name)
    {
        var options = CreateOptions(name);
        await using var seed = new TAGDBContext(options);
        seed.Users.AddRange(
            new User { UserID = Reporter, EmailOne = "reporter@example.com", Username = "reporter" },
            new User { UserID = Moderator, EmailOne = "mod@example.com", Username = "mod", Moderator = true },
            new User { UserID = ModeratorWithoutStaffRecord, EmailOne = "mod2@example.com", Username = "mod2", Moderator = true },
            new User { UserID = Ordinary, EmailOne = "user@example.com", Username = "user" });
        seed.Staffs.AddRange(
            new Staff { StaffID = StaffRecordOfModerator, UserID = Moderator, Active = true, Note = string.Empty, StaffRoleID = 1 },
            new Staff { StaffID = 21, UserID = Ordinary, Active = false, Note = string.Empty, StaffRoleID = 1 });
        seed.ContentWarningItems.Add(new ContentWarningItem { Id = 5, Label = "Spam" });
        await seed.SaveChangesAsync();
        return options;
    }

    private static CreateContentReportDTO Report(string type = "listing", int id = 9, string? url = "/listing/9", string? description = "  Looks wrong  ", params int[] labels) => new()
    {
        TargetType = type,
        TargetID = id,
        TargetURL = url,
        Description = description!,
        LabelIDs = labels.ToList(),
    };

    private static async Task<int> CreateReportAsync(TAGDBContext context)
    {
        var created = await Controller(context, Reporter).Create(Report());
        return Assert.IsType<ContentReportSummaryDTO>(Assert.IsType<CreatedAtActionResult>(created.Result).Value).ContentReportID;
    }

    [Fact]
    public async Task TheReporterIsTheSignedInUserAndTheReportIsNormalized()
    {
        var options = await SeedAsync(nameof(TheReporterIsTheSignedInUserAndTheReportIsNormalized));
        await using var context = new TAGDBContext(options);

        var result = await Controller(context, Reporter).Create(Report(labels: new[] { 5, 5, 999 }));

        var summary = Assert.IsType<ContentReportSummaryDTO>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
        Assert.Equal(Reporter, summary.ReporterUserID);
        Assert.Equal("Listing", summary.TargetType);
        Assert.Equal("Looks wrong", summary.Description);
        Assert.Equal("New", summary.Status);
        Assert.Single(summary.Labels);
        Assert.Equal(Reporter, (await context.ContentReports.SingleAsync()).ReporterUserID);
    }

    [Fact]
    public async Task AnonymousCallersCannotReportAndBadInputIsRejected()
    {
        var options = await SeedAsync(nameof(AnonymousCallersCannotReportAndBadInputIsRejected));
        await using var context = new TAGDBContext(options);

        Assert.IsType<UnauthorizedResult>((await Controller(context, null).Create(Report())).Result);

        var bad = new[]
        {
            Report(type: "Planet"),
            Report(id: 0),
            Report(description: new string('x', 2001)),
            Report(url: "https://evil.example/x"),
            Report(url: "//evil.example"),
            Report(url: "javascript:alert(1)"),
            Report(url: "/ok\\bad"),
            Report(labels: Enumerable.Range(1, 21).ToArray()),
        };
        foreach (var dto in bad)
        {
            Assert.IsType<BadRequestObjectResult>((await Controller(context, Reporter).Create(dto)).Result);
        }

        Assert.Empty(context.ContentReports);
        Assert.IsType<CreatedAtActionResult>((await Controller(context, Reporter).Create(Report(url: null, description: null))).Result);
    }

    [Fact]
    public async Task OnlyModeratorsCanReadOrChangeReportsAndAnonymousCallersAreRejected()
    {
        var options = await SeedAsync(nameof(OnlyModeratorsCanReadOrChangeReportsAndAnonymousCallersAreRejected));
        await using var context = new TAGDBContext(options);
        var id = await CreateReportAsync(context);

        var calls = new List<(string Name, Func<int?, Task<IActionResult>> Call)>
        {
            ("GetById", async u => Of(await Controller(context, u).GetById(id))),
            ("GetAll", async u => Of(await Controller(context, u).GetAll())),
            ("GetByTarget", async u => Of(await Controller(context, u).GetByTarget("Listing", 9))),
            ("UpdateStatus", async u => await Controller(context, u).UpdateStatus(id, new UpdateReportStatusDTO { Status = "Resolved" })),
            ("CreateAction", async u => Of(await Controller(context, u).CreateAction(new CreateModerationActionDTO { ContentReportID = id, ActionType = "Dismiss" }))),
        };

        foreach (var (name, call) in calls)
        {
            Assert.True(await call(null) is UnauthorizedResult, $"{name} must reject anonymous callers");
            Assert.True(await call(Ordinary) is NotFoundResult, $"{name} must return 404 to a user who is not a moderator");
            Assert.True(await call(Reporter) is NotFoundResult, $"{name} must not let the reporter read or change moderation data");
        }

        var unchanged = await context.ContentReports.AsNoTracking().SingleAsync();
        Assert.Equal("New", unchanged.Status);
        Assert.Empty(context.ModerationActions);
    }

    [Fact]
    public async Task ModeratorsCanListReadAndTheListIsPagedWithinLimits()
    {
        var options = await SeedAsync(nameof(ModeratorsCanListReadAndTheListIsPagedWithinLimits));
        await using var context = new TAGDBContext(options);
        var id = await CreateReportAsync(context);
        await CreateReportAsync(context);
        await CreateReportAsync(context);
        var moderator = Controller(context, Moderator);

        Assert.Equal(id, Assert.IsType<ContentReportSummaryDTO>(Assert.IsType<ContentReportSummaryDTO>(
            (await moderator.GetById(id)).Value)).ContentReportID);
        Assert.Equal(3, (await moderator.GetByTarget("listing", 9)).Value!.Count);

        var page = Assert.IsAssignableFrom<object>((await moderator.GetAll(pageSize: -5, page: -3)).Value);
        Assert.Equal(1, Prop(page, "pageSize"));
        Assert.Equal(1, Prop(page, "page"));
        Assert.Equal(3, Prop(page, "totalPages"));
        Assert.Equal(100, Prop((await moderator.GetAll(pageSize: 100000)).Value, "pageSize"));
    }

    [Fact]
    public async Task ActionsAreAttributedToTheCallersOwnStaffRecordAndNeedOne()
    {
        var options = await SeedAsync(nameof(ActionsAreAttributedToTheCallersOwnStaffRecordAndNeedOne));
        await using var context = new TAGDBContext(options);
        var id = await CreateReportAsync(context);

        var done = await Controller(context, Moderator).CreateAction(new CreateModerationActionDTO { ContentReportID = id, ActionType = " dismiss ", Note = "Not an issue" });
        Assert.IsType<ModerationActionDTO>(done.Value);
        var action = await context.ModerationActions.SingleAsync();
        Assert.Equal(StaffRecordOfModerator, action.StaffID);
        Assert.Equal("Dismiss", action.ActionType);
        Assert.Equal("Dismissed", (await context.ContentReports.SingleAsync()).Status);

        var noRecord = await Controller(context, ModeratorWithoutStaffRecord).CreateAction(new CreateModerationActionDTO { ContentReportID = id, ActionType = "Note" });
        Assert.IsType<ConflictObjectResult>(noRecord.Result);
        Assert.Single(context.ModerationActions);
    }

    [Fact]
    public async Task ActionInputIsValidated()
    {
        var options = await SeedAsync(nameof(ActionInputIsValidated));
        await using var context = new TAGDBContext(options);
        var id = await CreateReportAsync(context);
        var moderator = Controller(context, Moderator);

        Assert.IsType<BadRequestObjectResult>((await moderator.CreateAction(new CreateModerationActionDTO { ContentReportID = id, ActionType = "Explode" })).Result);
        Assert.IsType<BadRequestObjectResult>((await moderator.CreateAction(new CreateModerationActionDTO { ContentReportID = id, ActionType = "Note", Note = new string('x', 1001) })).Result);
        Assert.IsType<BadRequestObjectResult>((await moderator.CreateAction(new CreateModerationActionDTO { ContentReportID = id, ActionType = "Note", ActionMetadata = new string('x', 2001) })).Result);
        Assert.IsType<NotFoundObjectResult>((await moderator.CreateAction(new CreateModerationActionDTO { ContentReportID = 999, ActionType = "Note" })).Result);
        Assert.Empty(context.ModerationActions);
    }

    [Fact]
    public async Task StatusUpdatesAreValidatedAndNormalized()
    {
        var options = await SeedAsync(nameof(StatusUpdatesAreValidatedAndNormalized));
        await using var context = new TAGDBContext(options);
        var id = await CreateReportAsync(context);
        var moderator = Controller(context, Moderator);

        Assert.IsType<BadRequestObjectResult>(await moderator.UpdateStatus(id, new UpdateReportStatusDTO { Status = "Gone" }));
        Assert.IsType<BadRequestObjectResult>(await moderator.UpdateStatus(id, new UpdateReportStatusDTO { Priority = 9 }));
        Assert.IsType<BadRequestObjectResult>(await moderator.UpdateStatus(id, new UpdateReportStatusDTO { ResolutionNote = new string('x', 1001) }));
        Assert.IsType<BadRequestObjectResult>(await moderator.UpdateStatus(id, new UpdateReportStatusDTO { AssignedStaffID = 999 }));
        Assert.IsType<BadRequestObjectResult>(await moderator.UpdateStatus(id, new UpdateReportStatusDTO { AssignedStaffID = 21 }));
        Assert.IsType<NotFoundResult>(await moderator.UpdateStatus(999, new UpdateReportStatusDTO { Status = "Resolved" }));
        Assert.Equal("New", (await context.ContentReports.AsNoTracking().SingleAsync()).Status);

        Assert.IsType<NoContentResult>(await moderator.UpdateStatus(id, new UpdateReportStatusDTO { Status = "resolved", AssignedStaffID = StaffRecordOfModerator, Priority = 2, ResolutionNote = "Handled" }));
        var saved = await context.ContentReports.AsNoTracking().SingleAsync();
        Assert.Equal(("Resolved", StaffRecordOfModerator, 2, "Handled"), (saved.Status, saved.AssignedStaffID, saved.Priority, saved.ResolutionNote));
    }

    [Fact]
    public void TheControllerRequiresSignInAndNoActionOptsOut()
    {
        var type = typeof(ContentReportController);
        Assert.NotNull(type.GetCustomAttribute<AuthorizeAttribute>());
        Assert.Null(type.GetCustomAttribute<AllowAnonymousAttribute>());
        var actions = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.NotEmpty(actions);
        Assert.All(actions, method => Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>()));
    }

    [Theory]
    [InlineData("/listing/9", true)]
    [InlineData("/artist/band?tab=2", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("listing/9", false)]
    [InlineData("//evil.example", false)]
    [InlineData("https://evil.example", false)]
    [InlineData("/a\\b", false)]
    [InlineData("/a\nb", false)]
    public void OnlySitePathsAreAcceptedAsReportLinks(string? url, bool expected) =>
        Assert.Equal(expected, ContentReportRules.IsSitePath(url));

    // Reads the result of an action that returns ActionResult<T>.
    private static IActionResult Of<T>(ActionResult<T> result) => result.Result ?? new OkObjectResult(result.Value);
}
