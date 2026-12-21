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

// Story #509: private user data and usernames are for the owner (and moderators, admins and active staff); the caller always comes
// from the token, never from a user id in the request.
public class PrivateUserDataSecurityTests
{
    private const int Subject = 6;
    private const int Viewer = 7;
    private const int Moderator = 2;
    private const int StaffMember = 8;
    private const int FormerStaff = 10;
    private const int AdminUser = 9;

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

        return new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, userId.HasValue ? "test" : null)) } };
    }

    private static UserDetailsController Details(TAGDBContext context, int? userId, bool admin = false) =>
        new(context, NullLogger<UserDetailsController>.Instance) { ControllerContext = As(userId, admin) };

    private static UserPrivacyController Privacy(TAGDBContext context, int? userId, bool admin = false) =>
        new(context) { ControllerContext = As(userId, admin) };

    private static async Task<DbContextOptions<TAGDBContext>> SeedAsync(string name)
    {
        var options = CreateOptions(name);
        await using var seed = new TAGDBContext(options);
        seed.Users.AddRange(
            new User { UserID = Subject, EmailOne = "subject@example.com", Username = "subject", FirstName = "Sue" },
            new User { UserID = Viewer, EmailOne = "viewer@example.com", Username = "viewer" },
            new User { UserID = Moderator, EmailOne = "mod@example.com", Username = "mod", Moderator = true },
            new User { UserID = StaffMember, EmailOne = "staff@example.com", Username = "staffer" },
            new User { UserID = FormerStaff, EmailOne = "former@example.com", Username = "former" },
            new User { UserID = AdminUser, EmailOne = "admin@example.com", Username = "theadmin" });
        seed.Staffs.AddRange(
            new Staff { StaffID = 30, UserID = StaffMember, Active = true, Note = string.Empty, StaffRoleID = 1 },
            new Staff { StaffID = 31, UserID = FormerStaff, Active = true, LeaveDate = DateTime.UtcNow.AddDays(-3), Note = string.Empty, StaffRoleID = 1 });
        seed.NextAuthUsers.AddRange(
            new NextAuthUser { Id = Subject, Name = "Sue", Email = "subject@example.com" },
            new NextAuthUser { Id = Viewer, Name = "Vic", Email = "viewer@example.com" });
        seed.Set<UserPrivacy>().Add(new UserPrivacy { UserPrivacyID = 1, UserID = Subject, HidingFrom_NameAndDescription = string.Empty });
        await seed.SaveChangesAsync();
        return options;
    }

    private static string Outcome<T>(ActionResult<T> result) => result.Result is null ? "ok" : Outcome(result.Result);

    private static string Outcome(IActionResult result) => result switch
    {
        UnauthorizedResult => "401",
        ForbidResult => "403",
        NotFoundResult or NotFoundObjectResult => "404",
        BadRequestResult or BadRequestObjectResult => "400",
        NoContentResult or OkObjectResult or CreatedAtActionResult => "ok",
        var other => other.GetType().Name,
    };

    [Fact]
    public async Task PrivateDetailsAreForTheOwnerModeratorsAdminsAndActiveStaffOnly()
    {
        var options = await SeedAsync(nameof(PrivateDetailsAreForTheOwnerModeratorsAdminsAndActiveStaffOnly));
        await using var context = new TAGDBContext(options);

        string ById(int? caller, bool admin = false) => Outcome(Details(context, caller, admin).GetPrivate(Subject).Result);
        string ByName(int? caller, bool admin = false) => Outcome(Details(context, caller, admin).GetPrivateByUsername("subject").Result);

        foreach (var read in new Func<int?, bool, string>[] { ById, ByName })
        {
            Assert.Equal("401", read(null, false));
            Assert.Equal("403", read(Viewer, false));
            Assert.Equal("403", read(FormerStaff, false));
            Assert.Equal("ok", read(Subject, false));
            Assert.Equal("ok", read(Moderator, false));
            Assert.Equal("ok", read(StaffMember, false));
            Assert.Equal("ok", read(AdminUser, true));
        }

        Assert.Equal("404", Outcome(Details(context, Viewer).GetPrivate(999).Result));
        Assert.Equal("404", Outcome(Details(context, Viewer).GetPrivateByUsername("nobody").Result));
    }

    [Fact]
    public async Task PrivacySettingsFollowTheSameRulesOnEveryEndpoint()
    {
        var options = await SeedAsync(nameof(PrivacySettingsFollowTheSameRulesOnEveryEndpoint));

        // Every call gets its own context, like a separate request would.
        async Task<string> Run(int? caller, Func<UserPrivacyController, Task<string>> call, bool admin = false)
        {
            await using var context = new TAGDBContext(options);
            return await call(Privacy(context, caller, admin));
        }

        var calls = new (string Name, Func<UserPrivacyController, Task<string>> Call)[]
        {
            ("Get", async c => Outcome(await c.GetUserPrivacy(1))),
            ("ByUser", async c => Outcome(await c.GetUserPrivacyByUserId(Subject))),
            ("Put", async c => Outcome(await c.PutUserPrivacy(1, new UserPrivacy { UserPrivacyID = 1, UserID = Subject, HidingFrom_NameAndDescription = "x", HideProfileFromPublic = true }))),
            ("Post", async c => Outcome(await c.PostUserPrivacy(new UserPrivacy { UserID = Subject, HidingFrom_NameAndDescription = string.Empty }))),
        };

        foreach (var (name, call) in calls)
        {
            Assert.True("401" == await Run(null, call), $"{name} must reject anonymous callers");
            Assert.True("403" == await Run(Viewer, call), $"{name} must refuse other users");
            Assert.True("403" == await Run(FormerStaff, call), $"{name} must refuse former staff");
        }

        await using (var check = new TAGDBContext(options))
        {
            Assert.Equal(1, await check.Set<UserPrivacy>().CountAsync());
            Assert.False((await check.Set<UserPrivacy>().AsNoTracking().SingleAsync()).HideProfileFromPublic);
        }

        Assert.Equal("ok", await Run(Subject, calls[0].Call));
        Assert.Equal("ok", await Run(Moderator, calls[1].Call));
        Assert.Equal("ok", await Run(AdminUser, calls[1].Call, admin: true));
        Assert.Equal("ok", await Run(StaffMember, calls[2].Call));
        await using var after = new TAGDBContext(options);
        Assert.True((await after.Set<UserPrivacy>().AsNoTracking().SingleAsync(p => p.UserPrivacyID == 1)).HideProfileFromPublic);
    }

    [Fact]
    public async Task OnlyTheOwnerOrStaffCanDeleteAndOnlyModeratorsAndAdminsCanListPrivacySettings()
    {
        var options = await SeedAsync(nameof(OnlyTheOwnerOrStaffCanDeleteAndOnlyModeratorsAndAdminsCanListPrivacySettings));
        await using var context = new TAGDBContext(options);

        Assert.Equal("401", Outcome(await Privacy(context, null).DeleteUserPrivacy(1)));
        Assert.Equal("403", Outcome(await Privacy(context, Viewer).DeleteUserPrivacy(1)));
        Assert.Equal(1, await context.Set<UserPrivacy>().CountAsync());

        Assert.Equal("401", Outcome(await Privacy(context, null).GetUserPrivacies()));
        Assert.Equal("403", Outcome(await Privacy(context, Subject).GetUserPrivacies()));
        Assert.Equal("403", Outcome(await Privacy(context, StaffMember).GetUserPrivacies()));
        Assert.Equal("ok", Outcome(await Privacy(context, Moderator).GetUserPrivacies()));
        Assert.Equal("ok", Outcome(await Privacy(context, AdminUser, admin: true).GetUserPrivacies()));

        Assert.Equal("ok", Outcome(await Privacy(context, Subject).DeleteUserPrivacy(1)));
        Assert.Empty(context.Set<UserPrivacy>());
    }

    [Fact]
    public async Task ReservingAUsernameOnlyWorksOnYourOwnAccount()
    {
        var options = await SeedAsync(nameof(ReservingAUsernameOnlyWorksOnYourOwnAccount));
        await using var context = new TAGDBContext(options);
        UserUsernameReservationRequest Request(string email, string username = "fresh-name") => new() { Username = username, Email = email, Title = "Vic" };

        Assert.Equal("401", Outcome((await Details(context, null).ReserveUsername(Request("viewer@example.com"))).Result));
        Assert.Equal("403", Outcome((await Details(context, Subject).ReserveUsername(Request("viewer@example.com"))).Result));
        Assert.Equal("400", Outcome((await Details(context, Viewer).ReserveUsername(Request("nobody@example.com"))).Result));
        Assert.Equal("viewer", (await context.Users.AsNoTracking().SingleAsync(u => u.UserID == Viewer)).Username);

        Assert.Equal("ok", Outcome((await Details(context, Viewer).ReserveUsername(Request("viewer@example.com"))).Result));
        Assert.Equal("fresh-name", (await context.Users.AsNoTracking().SingleAsync(u => u.UserID == Viewer)).Username);
        Assert.Equal("subject", (await context.Users.AsNoTracking().SingleAsync(u => u.UserID == Subject)).Username);
    }

    [Fact]
    public async Task ARegistrationForABrandNewAccountStillWorks()
    {
        var options = await SeedAsync(nameof(ARegistrationForABrandNewAccountStillWorks));
        await using var context = new TAGDBContext(options);
        context.NextAuthUsers.Add(new NextAuthUser { Id = 40, Name = "New", Email = "new@example.com" });
        await context.SaveChangesAsync();

        var result = await Details(context, 40).ReserveUsername(new UserUsernameReservationRequest { Username = "brand-new", Email = "new@example.com", Title = "New" });

        Assert.Equal("ok", Outcome(result.Result));
        Assert.Equal("brand-new", (await context.Users.AsNoTracking().SingleAsync(u => u.UserID == 40)).Username);
    }

    [Fact]
    public async Task ChangingAUsernameNeedsTheOwnerOrAModeratorOrAdmin()
    {
        var options = await SeedAsync(nameof(ChangingAUsernameNeedsTheOwnerOrAModeratorOrAdmin));
        await using var context = new TAGDBContext(options);
        UserUsernameUpdateRequest Request(string name) => new() { Username = name };

        Assert.Equal("401", Outcome((await Details(context, null).UpdateUsername(Subject, Request("renamed"))).Result));
        Assert.Equal("403", Outcome((await Details(context, Viewer).UpdateUsername(Subject, Request("renamed"))).Result));
        Assert.Equal("subject", (await context.Users.AsNoTracking().SingleAsync(u => u.UserID == Subject)).Username);

        Assert.Equal("ok", Outcome((await Details(context, Subject).UpdateUsername(Subject, Request("renamed-by-me"))).Result));
        Assert.Equal("ok", Outcome((await Details(context, Moderator).UpdateUsername(Subject, Request("renamed-by-mod"))).Result));
        Assert.Equal("ok", Outcome((await Details(context, AdminUser, admin: true).UpdateUsername(Subject, Request("renamed-by-admin"))).Result));
        Assert.Equal("renamed-by-admin", (await context.Users.AsNoTracking().SingleAsync(u => u.UserID == Subject)).Username);
    }

    [Fact]
    public async Task TheUnpublishedListsOfArtistsListingsAndVendorsUseTheCallerFromTheToken()
    {
        var options = await SeedAsync(nameof(TheUnpublishedListsOfArtistsListingsAndVendorsUseTheCallerFromTheToken));
        await using var context = new TAGDBContext(options);

        string Artists(int? u, bool a = false) => Outcome(new ArtistController(context, NullLogger<ArtistController>.Instance) { ControllerContext = As(u, a) }.GetUnpublished().Result);
        string Listings(int? u, bool a = false) => Outcome(new ListingController(context, NullLogger<ListingController>.Instance) { ControllerContext = As(u, a) }.GetUnpublished().Result);
        string Vendors(int? u, bool a = false) => Outcome(new VendorController(context, NullLogger<VendorController>.Instance) { ControllerContext = As(u, a) }.GetUnpublishedVendors().Result);

        foreach (var list in new Func<int?, bool, string>[] { Artists, Listings, Vendors })
        {
            Assert.Equal("401", list(null, false));
            Assert.Equal("403", list(Viewer, false));
            Assert.Equal("403", list(StaffMember, false));
            Assert.Equal("ok", list(Moderator, false));
            Assert.Equal("ok", list(AdminUser, true));
        }
    }

    [Fact]
    public void NoUserDataEndpointAsksTheRequestWhoIsCalling()
    {
        var controllers = new[]
        {
            typeof(UserDetailsController), typeof(UserPrivacyController), typeof(ArtistController), typeof(ListingController), typeof(VendorController),
        };
        var banned = new[] { "viewerUserId", "moderatorUserId" };

        foreach (var type in controllers)
        {
            var offenders = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .SelectMany(method => method.GetParameters().Select(p => $"{type.Name}.{method.Name}({p.Name})"))
                .Where(text => banned.Any(name => text.EndsWith($"({name})", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            Assert.Empty(offenders);
        }

        Assert.NotNull(typeof(UserPrivacyController).GetCustomAttribute<AuthorizeAttribute>());
        foreach (var action in new[] { nameof(UserDetailsController.GetPrivate), nameof(UserDetailsController.GetPrivateByUsername), nameof(UserDetailsController.ReserveUsername), nameof(UserDetailsController.UpdateUsername) })
        {
            Assert.NotNull(typeof(UserDetailsController).GetMethod(action)!.GetCustomAttribute<AuthorizeAttribute>());
        }
    }
}
