using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #505: the moderator role is only granted through an audited endpoint, and only the right people can change user data.
public class ModeratorElevationTests
{
    private const int Moderator = 2;
    private const int OtherModerator = 3;
    private const int Ordinary = 6;
    private const int Another = 7;
    private const int Admin = 9;
    private const int ModeratorRoleId = 4;

    private static ControllerContext As(int? userId, bool admin = false)
    {
        var claims = new List<Claim>();
        if (userId.HasValue)
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()));
        }

        if (admin)
        {
            claims.Add(new Claim("roles", "admin"));
        }

        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, userId.HasValue ? "test" : null)) },
        };
    }

    private static UserDetailsController Users(TAGDBContext context, int? userId, bool admin = false) =>
        new(context, NullLogger<UserDetailsController>.Instance) { ControllerContext = As(userId, admin) };

    private static ModeratorsController Moderators(TAGDBContext context, int? userId, bool admin = false) =>
        new(context) { ControllerContext = As(userId, admin) };

    private static StaffController StaffApi(TAGDBContext context, int? userId) =>
        new(context) { ControllerContext = As(userId) };

    private static async Task<DbContextOptions<TAGDBContext>> SeedAsync(string name, bool secondModerator = true)
    {
        var options = CreateOptions(name);
        await using var seed = new TAGDBContext(options);
        seed.Users.AddRange(
            new User { UserID = Moderator, EmailOne = "mod@example.com", Username = "mod", Moderator = true },
            new User { UserID = Ordinary, EmailOne = "user@example.com", Username = "user", FirstName = "Old" },
            new User { UserID = Another, EmailOne = "other@example.com", Username = "other", FirstName = "Other" },
            new User { UserID = Admin, EmailOne = "admin@example.com", Username = "admin" });
        if (secondModerator)
        {
            seed.Users.Add(new User { UserID = OtherModerator, EmailOne = "mod2@example.com", Username = "mod2", Moderator = true });
        }

        seed.StaffRoles.Add(new StaffRole { StaffRoleID = ModeratorRoleId, Context = "tag", RoleName = "Moderator" });
        await seed.SaveChangesAsync();
        return options;
    }

    private static UserDetailsUpdateRequest Update(int id, string firstName = "New") => new()
    {
        UserID = id,
        EmailOne = $"u{id}@example.com",
        Username = $"user{id}",
        FirstName = firstName,
        Moderator = true,
        MembershipBanned = true,
        BoardValidated = true,
        IsModerationBlocked = true,
        ArtistInGoodStanding = true,
        BannedReason = "set by request",
        Joined = new DateTime(2020, 1, 1),
    };

    private static async Task<User> Reload(DbContextOptions<TAGDBContext> options, int id)
    {
        await using var check = new TAGDBContext(options);
        return await check.Users.AsNoTracking().SingleAsync(u => u.UserID == id);
    }

    [Fact]
    public async Task APersonCanEditTheirOwnProfileButNotTheirPrivilegedFields()
    {
        var options = await SeedAsync(nameof(APersonCanEditTheirOwnProfileButNotTheirPrivilegedFields));
        await using var context = new TAGDBContext(options);

        Assert.IsType<NoContentResult>(await Users(context, Ordinary).Update(Ordinary, Update(Ordinary)));

        var saved = await Reload(options, Ordinary);
        Assert.Equal("New", saved.FirstName);
        Assert.False(saved.Moderator);
        Assert.False(saved.MembershipBanned);
        Assert.False(saved.BoardValidated);
        Assert.False(saved.IsModerationBlocked);
        Assert.False(saved.ArtistInGoodStanding);
        Assert.Null(saved.BannedReason);
    }

    [Fact]
    public async Task NobodyElseCanEditAProfileAndAnonymousCallersAreRejected()
    {
        var options = await SeedAsync(nameof(NobodyElseCanEditAProfileAndAnonymousCallersAreRejected));
        await using var context = new TAGDBContext(options);

        Assert.IsType<ForbidResult>(await Users(context, Ordinary).Update(Another, Update(Another)));
        Assert.IsType<UnauthorizedResult>(await Users(context, null).Update(Another, Update(Another)));
        Assert.IsType<BadRequestResult>(await Users(context, Ordinary).Update(Ordinary, Update(Another)));
        Assert.Equal("Other", (await Reload(options, Another)).FirstName);
    }

    [Theory]
    [InlineData(Moderator, false)]
    [InlineData(Admin, true)]
    public async Task StaffCanSetMembershipFieldsButNeverTheModeratorRoleThroughTheProfile(int caller, bool admin)
    {
        var options = await SeedAsync(nameof(StaffCanSetMembershipFieldsButNeverTheModeratorRoleThroughTheProfile) + caller);
        await using var context = new TAGDBContext(options);

        Assert.IsType<NoContentResult>(await Users(context, caller, admin).Update(Another, Update(Another)));

        var saved = await Reload(options, Another);
        Assert.True(saved.MembershipBanned);
        Assert.True(saved.BoardValidated);
        Assert.Equal("set by request", saved.BannedReason);
        Assert.False(saved.Moderator);
    }

    [Fact]
    public async Task OnlyTheOwnerOrStaffCanDeleteAUser()
    {
        var options = await SeedAsync(nameof(OnlyTheOwnerOrStaffCanDeleteAUser));
        await using var context = new TAGDBContext(options);

        Assert.IsType<UnauthorizedResult>(await Users(context, null).Delete(Another));
        Assert.IsType<ForbidResult>(await Users(context, Ordinary).Delete(Another));
        Assert.NotNull(await Reload(options, Another));

        Assert.IsType<NoContentResult>(await Users(context, Another).Delete(Another));
        Assert.IsType<NoContentResult>(await Users(context, Moderator).Delete(Ordinary));
        Assert.Equal(new[] { Moderator, OtherModerator, Admin }.OrderBy(i => i), context.Users.Select(u => u.UserID).AsEnumerable().OrderBy(i => i));
    }

    [Fact]
    public async Task OnlyStaffCanCreateUsersAndTheyCannotCreateModerators()
    {
        var options = await SeedAsync(nameof(OnlyStaffCanCreateUsersAndTheyCannotCreateModerators));
        await using var context = new TAGDBContext(options);
        User Candidate(int id) => new() { UserID = id, EmailOne = $"n{id}@example.com", Username = $"n{id}", Moderator = true };

        Assert.IsType<UnauthorizedResult>((await Users(context, null).Create(Candidate(20))).Result);
        Assert.IsType<ForbidResult>((await Users(context, Ordinary).Create(Candidate(21))).Result);
        Assert.Empty(context.Users.Where(u => u.UserID >= 20));

        Assert.IsType<CreatedAtActionResult>((await Users(context, Moderator).Create(Candidate(22))).Result);
        Assert.False((await Reload(options, 22)).Moderator);
    }

    [Fact]
    public async Task TheUnpublishedListUsesTheCallerFromTheToken()
    {
        var options = await SeedAsync(nameof(TheUnpublishedListUsesTheCallerFromTheToken));
        await using var context = new TAGDBContext(options);

        Assert.IsType<UnauthorizedResult>((await Users(context, null).GetUnpublished()).Result);
        Assert.IsType<ForbidResult>((await Users(context, Ordinary).GetUnpublished()).Result);
        Assert.IsType<OkObjectResult>((await Users(context, Moderator).GetUnpublished()).Result);
        Assert.IsType<OkObjectResult>((await Users(context, Admin, admin: true).GetUnpublished()).Result);
    }

    [Fact]
    public async Task OnlyModeratorsAndAdminsCanSeeOrChangeModerators()
    {
        var options = await SeedAsync(nameof(OnlyModeratorsAndAdminsCanSeeOrChangeModerators));
        await using var context = new TAGDBContext(options);

        Assert.IsType<UnauthorizedResult>((await Moderators(context, null).List()).Result);
        Assert.IsType<UnauthorizedResult>((await Moderators(context, null).Grant(Ordinary)).Result);
        Assert.IsType<NotFoundResult>((await Moderators(context, Ordinary).List()).Result);
        Assert.IsType<NotFoundResult>((await Moderators(context, Ordinary).Grant(Ordinary)).Result);
        Assert.IsType<NotFoundResult>(await Moderators(context, Ordinary).Revoke(Moderator));
        Assert.False((await Reload(options, Ordinary)).Moderator);
        Assert.True((await Reload(options, Moderator)).Moderator);
        Assert.Empty(context.Set<Log>());
    }

    [Fact]
    public async Task GrantingMakesAModeratorWithAStaffRecordAndIsAudited()
    {
        var options = await SeedAsync(nameof(GrantingMakesAModeratorWithAStaffRecordAndIsAudited));
        await using var context = new TAGDBContext(options);

        var granted = await Moderators(context, Moderator).Grant(Ordinary);
        var dto = Assert.IsType<ModeratorDto>(Assert.IsType<OkObjectResult>(granted.Result).Value);
        Assert.True(dto.HasActiveStaffRecord);
        Assert.True((await Reload(options, Ordinary)).Moderator);
        var staff = await context.Staffs.SingleAsync(s => s.UserID == Ordinary);
        Assert.Equal((ModeratorRoleId, true), (staff.StaffRoleID, staff.Active));

        var entry = await context.Set<Log>().SingleAsync();
        Assert.Contains("operation=grant", entry.Tags);
        Assert.Contains($"actingUserId={Moderator}", entry.LoggedData);
        Assert.Contains($"targetUserId={Ordinary}", entry.LoggedData);
        Assert.True(entry.Critical);

        // Repeating changes nothing and adds no second audit row or staff record.
        Assert.IsType<OkObjectResult>((await Moderators(context, Moderator).Grant(Ordinary)).Result);
        Assert.Single(context.Set<Log>());
        Assert.Single(context.Staffs.Where(s => s.UserID == Ordinary));
        Assert.IsType<NotFoundResult>((await Moderators(context, Moderator).Grant(999)).Result);
    }

    [Fact]
    public async Task GrantingReusesOrReactivatesAnExistingStaffRecordAndAdminsCanGrant()
    {
        var options = await SeedAsync(nameof(GrantingReusesOrReactivatesAnExistingStaffRecordAndAdminsCanGrant));
        await using var context = new TAGDBContext(options);
        context.Staffs.AddRange(
            new Staff { StaffID = 30, UserID = Ordinary, Active = true, Note = string.Empty, StaffRoleID = 1 },
            new Staff { StaffID = 31, UserID = Another, Active = false, LeaveDate = DateTime.UtcNow.AddDays(-1), Note = string.Empty, StaffRoleID = 1 });
        await context.SaveChangesAsync();

        Assert.IsType<OkObjectResult>((await Moderators(context, Admin, admin: true).Grant(Ordinary)).Result);
        Assert.IsType<OkObjectResult>((await Moderators(context, Admin, admin: true).Grant(Another)).Result);

        Assert.Single(context.Staffs.Where(s => s.UserID == Ordinary));
        var reactivated = await context.Staffs.SingleAsync(s => s.StaffID == 31);
        Assert.True(reactivated.Active);
        Assert.Null(reactivated.LeaveDate);
        Assert.Equal(2, context.Set<Log>().Count());
    }

    [Fact]
    public async Task RevokingRemovesTheRoleIsAuditedAndNeverRemovesTheLastModerator()
    {
        var options = await SeedAsync(nameof(RevokingRemovesTheRoleIsAuditedAndNeverRemovesTheLastModerator));
        await using var context = new TAGDBContext(options);

        Assert.IsType<NoContentResult>(await Moderators(context, Moderator).Revoke(OtherModerator));
        Assert.False((await Reload(options, OtherModerator)).Moderator);
        Assert.Contains("operation=revoke", (await context.Set<Log>().SingleAsync()).Tags);
        Assert.IsType<NoContentResult>(await Moderators(context, Moderator).Revoke(OtherModerator));
        Assert.Single(context.Set<Log>());
        Assert.IsType<NotFoundResult>(await Moderators(context, Moderator).Revoke(999));

        var last = await Moderators(context, Moderator).Revoke(Moderator);
        Assert.IsType<ConflictObjectResult>(last);
        Assert.True((await Reload(options, Moderator)).Moderator);

        var list = Assert.IsAssignableFrom<IEnumerable<ModeratorDto>>(Assert.IsType<OkObjectResult>((await Moderators(context, Moderator).List()).Result).Value);
        Assert.Equal(new[] { Moderator }, list.Select(m => m.UserId));
    }

    [Fact]
    public async Task StaffRecordsCanOnlyBeChangedByModeratorsAndAdmins()
    {
        var options = await SeedAsync(nameof(StaffRecordsCanOnlyBeChangedByModeratorsAndAdmins));
        await using var context = new TAGDBContext(options);
        context.Staffs.Add(new Staff { StaffID = 40, UserID = Another, Active = true, Note = string.Empty, StaffRoleID = 1 });
        await context.SaveChangesAsync();
        Staff Record() => new() { StaffID = 40, UserID = Ordinary, Active = true, Note = string.Empty, StaffRoleID = 1 };

        Assert.IsType<UnauthorizedResult>((await StaffApi(context, null).PostStaff(Record())).Result);
        Assert.IsType<NotFoundResult>((await StaffApi(context, Ordinary).PostStaff(Record())).Result);
        Assert.IsType<NotFoundResult>(await StaffApi(context, Ordinary).PutStaff(40, Record()));
        Assert.IsType<NotFoundResult>(await StaffApi(context, Ordinary).DeleteStaff(40));
        Assert.Equal(Another, (await context.Staffs.AsNoTracking().SingleAsync()).UserID);

        Assert.IsType<NoContentResult>(await StaffApi(context, Moderator).DeleteStaff(40));
        Assert.Empty(context.Staffs);
    }

    [Fact]
    public void ElevationEndpointsRequireSignIn()
    {
        Assert.NotNull(typeof(ModeratorsController).GetCustomAttribute<AuthorizeAttribute>());
        Assert.All(
            typeof(ModeratorsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            method => Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>()));

        foreach (var action in new[] { nameof(UserDetailsController.Create), nameof(UserDetailsController.Update), nameof(UserDetailsController.Delete), nameof(UserDetailsController.GetUnpublished) })
        {
            var method = typeof(UserDetailsController).GetMethod(action)!;
            Assert.NotNull(method.GetCustomAttribute<AuthorizeAttribute>());
        }
    }
}
