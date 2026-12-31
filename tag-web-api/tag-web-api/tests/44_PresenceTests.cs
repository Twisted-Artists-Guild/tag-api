using System.Security.Claims;
using System.Text.Json;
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

// Story #535: last seen and online status, written by the member's own heartbeat and readable only by accepted friends.
public class PresenceTests
{
    private const int Ann = 1;
    private const int Ben = 2;
    private const int Cat = 3;
    private const int Dan = 4;
    private const int Eve = 5;
    private const int Banned = 6;
    private const int Hidden = 7;

    private static ControllerContext As(int? userId) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                userId.HasValue ? new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) } : Array.Empty<Claim>(),
                userId.HasValue ? "test" : null)),
        },
    };

    private static PresenceController Presence(TAGDBContext context, int? userId) => new(context) { ControllerContext = As(userId) };

    private static FriendsController Friends(TAGDBContext context, int? userId) => new(context) { ControllerContext = As(userId) };

    private static async Task<DbContextOptions<TAGDBContext>> SeedAsync(string name)
    {
        var options = CreateOptions(name);
        await using var context = new TAGDBContext(options);
        var now = DateTime.UtcNow;
        context.Users.AddRange(
            new User { UserID = Ann, EmailOne = "ann@example.com", Username = "ann" },
            new User { UserID = Ben, EmailOne = "ben@example.com", Username = "ben", PreferredName = "Ben B", LastSeenAt = now.AddMinutes(-1) },
            new User { UserID = Cat, EmailOne = "cat@example.com", Username = "cat", LastSeenAt = now.AddMinutes(-10) },
            new User { UserID = Dan, EmailOne = "dan@example.com", Username = "dan" },
            new User { UserID = Eve, EmailOne = "eve@example.com", Username = "eve", LastSeenAt = now },
            new User { UserID = Banned, EmailOne = "banned@example.com", Username = "banned", MembershipBanned = true, LastSeenAt = now },
            new User { UserID = Hidden, EmailOne = "hidden@example.com", Username = "hidden", HideFromPublic = true, LastSeenAt = now });
        foreach (var friend in new[] { Ben, Cat, Dan, Banned, Hidden })
        {
            context.Friendships.Add(new Friendship { RequesterUserID = Ann, AddresseeUserID = friend, Status = Friendship.Accepted, CreatedAt = now.AddDays(-1) });
        }

        await context.SaveChangesAsync();
        return options;
    }

    private static async Task<int> StatusOf(Task<IActionResult> call) => (await call as IStatusCodeActionResult)?.StatusCode ?? 0;

    [Fact]
    public async Task SignedOutIsRefused()
    {
        var options = await SeedAsync(nameof(SignedOutIsRefused));
        await using var context = new TAGDBContext(options);

        Assert.Equal(401, await StatusOf(Presence(context, null).Heartbeat()));
        Assert.Equal(401, await StatusOf(Friends(context, null).Presence()));
    }

    [Fact]
    public async Task AHeartbeatIsWrittenAtMostOncePerMinute()
    {
        var options = await SeedAsync(nameof(AHeartbeatIsWrittenAtMostOncePerMinute));
        await using var context = new TAGDBContext(options);

        var first = Assert.IsType<OkObjectResult>(await Presence(context, Ann).Heartbeat());
        Assert.Equal(true, Prop(first.Value, "recorded"));
        var stored = (await context.Users.AsNoTracking().SingleAsync(u => u.UserID == Ann)).LastSeenAt;
        Assert.NotNull(stored);

        var second = Assert.IsType<OkObjectResult>(await Presence(context, Ann).Heartbeat());
        Assert.Equal(false, Prop(second.Value, "recorded"));
        Assert.Equal(stored, (await context.Users.AsNoTracking().SingleAsync(u => u.UserID == Ann)).LastSeenAt);

        (await context.Users.FindAsync(Ann))!.LastSeenAt = DateTime.UtcNow.AddMinutes(-2);
        await context.SaveChangesAsync();
        var third = Assert.IsType<OkObjectResult>(await Presence(context, Ann).Heartbeat());
        Assert.Equal(true, Prop(third.Value, "recorded"));
    }

    [Fact]
    public async Task OnlyTheCallersOwnTimeIsWrittenAndBannedMembersAreRefused()
    {
        var options = await SeedAsync(nameof(OnlyTheCallersOwnTimeIsWrittenAndBannedMembersAreRefused));
        await using var context = new TAGDBContext(options);
        var benBefore = (await context.Users.AsNoTracking().SingleAsync(u => u.UserID == Ben)).LastSeenAt;

        await Presence(context, Ann).Heartbeat();

        Assert.Equal(benBefore, (await context.Users.AsNoTracking().SingleAsync(u => u.UserID == Ben)).LastSeenAt);
        Assert.Equal(404, await StatusOf(Presence(context, Banned).Heartbeat()));
        Assert.Equal(404, await StatusOf(Presence(context, 999).Heartbeat()));
    }

    [Fact]
    public async Task FriendsSeeOnlineFirstAndStrangersAreNeverListed()
    {
        var options = await SeedAsync(nameof(FriendsSeeOnlineFirstAndStrangersAreNeverListed));
        await using var context = new TAGDBContext(options);

        var result = Assert.IsType<OkObjectResult>(await Friends(context, Ann).Presence());
        var list = Assert.IsType<List<FriendPresenceDto>>(result.Value);

        Assert.Equal(new[] { Ben, Cat, Dan }, list.Select(i => i.UserId).ToArray());
        Assert.Equal(new[] { true, false, false }, list.Select(i => i.Online).ToArray());
        Assert.Equal("Ben B", list[0].DisplayName);
        Assert.Null(list[2].LastSeenAt);
        Assert.DoesNotContain(list, i => i.UserId is Eve or Banned or Hidden);

        var stranger = Assert.IsType<OkObjectResult>(await Friends(context, Eve).Presence());
        Assert.Empty(Assert.IsType<List<FriendPresenceDto>>(stranger.Value));
    }

    [Fact]
    public async Task ThePresenceListHonoursItsLimit()
    {
        var options = await SeedAsync(nameof(ThePresenceListHonoursItsLimit));
        await using var context = new TAGDBContext(options);

        var one = Assert.IsType<OkObjectResult>(await Friends(context, Ann).Presence(limit: 1));
        Assert.Equal(Ben, Assert.Single(Assert.IsType<List<FriendPresenceDto>>(one.Value)).UserId);
    }

    [Fact]
    public async Task OnlyTheFriendsListCarriesPresenceNotTheRequestLists()
    {
        var options = await SeedAsync(nameof(OnlyTheFriendsListCarriesPresenceNotTheRequestLists));
        await using var context = new TAGDBContext(options);
        context.Friendships.Add(new Friendship { RequesterUserID = Eve, AddresseeUserID = Ann, Status = Friendship.Pending });
        await context.SaveChangesAsync();

        var friends = Assert.IsType<FriendPage>(Assert.IsType<OkObjectResult>(await Friends(context, Ann).List()).Value);
        var ben = friends.Items.Single(i => i.UserId == Ben);
        Assert.True(ben.Online);
        Assert.NotNull(ben.LastSeenAt);

        var incoming = Assert.IsType<FriendPage>(Assert.IsType<OkObjectResult>(await Friends(context, Ann).Incoming()).Value);
        var eve = Assert.Single(incoming.Items);
        Assert.Equal(Eve, eve.UserId);
        Assert.Null(eve.Online);
        Assert.Null(eve.LastSeenAt);
    }

    [Fact]
    public void OnlineMeansSeenWithinFiveMinutes()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(PresenceRules.IsOnline(now, now));
        Assert.True(PresenceRules.IsOnline(now.AddMinutes(-5), now));
        Assert.False(PresenceRules.IsOnline(now.AddMinutes(-5).AddSeconds(-1), now));
        Assert.False(PresenceRules.IsOnline(null, now));
        Assert.False(PresenceRules.IsOnline(now.AddHours(1), now));
    }

    [Fact]
    public void LastSeenIsNeverSerializedWithAUser()
    {
        var json = JsonSerializer.Serialize(new User { UserID = 1, EmailOne = "a@example.com", LastSeenAt = DateTime.UtcNow });

        Assert.DoesNotContain("LastSeenAt", json, StringComparison.OrdinalIgnoreCase);
    }
}
