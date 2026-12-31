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

// Story #534: a bell notice when someone asks to be your friend, and when someone accepts your request.
public class FriendNotificationTests
{
    private const int Ann = 1;
    private const int Ben = 2;
    private const int Banned = 4;
    private const int Hidden = 5;

    private sealed class ThrowingNotifier : FriendNotifier
    {
        public ThrowingNotifier(TAGDBContext context)
            : base(context)
        {
        }

        public override Task RequestSentAsync(int friendshipId, int requesterUserId, int addresseeUserId) => throw new InvalidOperationException("boom");

        public override Task RequestAcceptedAsync(int friendshipId, int requesterUserId, int addresseeUserId) => throw new InvalidOperationException("boom");
    }

    private static FriendsController Api(TAGDBContext context, int? userId, FriendNotifier? notifier = null) => new(context, null, notifier)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    userId.HasValue ? new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) } : Array.Empty<Claim>(),
                    userId.HasValue ? "test" : null)),
            },
        },
    };

    private static async Task<DbContextOptions<TAGDBContext>> SeedAsync(string name)
    {
        var options = CreateOptions(name);
        await using var context = new TAGDBContext(options);
        context.Users.AddRange(
            new User { UserID = Ann, EmailOne = "ann@example.com", Username = "ann", PreferredName = "Ann A" },
            new User { UserID = Ben, EmailOne = "ben@example.com", Username = "ben", FirstName = "Ben" },
            new User { UserID = Banned, EmailOne = "banned@example.com", Username = "banned", MembershipBanned = true },
            new User { UserID = Hidden, EmailOne = "hidden@example.com", Username = "hidden", HideFromPublic = true });
        await context.SaveChangesAsync();
        return options;
    }

    private static async Task<int> StatusOf(Task<IActionResult> call) => (await call as IStatusCodeActionResult)?.StatusCode ?? 0;

    private static FriendTargetRequest To(int id) => new() { UserId = id };

    private static Task<List<UserNotification>> Notices(TAGDBContext context) =>
        context.UserNotifications.AsNoTracking().OrderBy(n => n.UserNotificationID).ToListAsync();

    [Fact]
    public async Task ARequestNotifiesTheMemberWhoWasAskedOnly()
    {
        var options = await SeedAsync(nameof(ARequestNotifiesTheMemberWhoWasAskedOnly));
        await using var context = new TAGDBContext(options);

        Assert.Equal(201, await StatusOf(Api(context, Ann).Request(To(Ben))));

        var notice = Assert.Single(await Notices(context));
        Assert.Equal((Ben, NotificationKinds.FriendRequestReceived), (notice.UserID, notice.Kind));
        Assert.Equal("New friend request", notice.Title);
        Assert.Equal("Ann A sent you a friend request.", notice.Body);
        Assert.Equal("/portal/user/friends", notice.Url);
        Assert.StartsWith("friend-request:", notice.DedupeKey);
    }

    [Fact]
    public async Task AcceptingNotifiesTheMemberWhoAsked()
    {
        var options = await SeedAsync(nameof(AcceptingNotifiesTheMemberWhoAsked));
        await using var context = new TAGDBContext(options);
        await Api(context, Ann).Request(To(Ben));

        Assert.Equal(200, await StatusOf(Api(context, Ben).Accept(To(Ann))));

        var notices = await Notices(context);
        Assert.Equal(2, notices.Count);
        var accepted = notices.Single(n => n.Kind == NotificationKinds.FriendRequestAccepted);
        Assert.Equal((Ann, "Friend request accepted", "Ben accepted your friend request."), (accepted.UserID, accepted.Title, accepted.Body));
        Assert.Equal("/portal/user/friends", accepted.Url);
        Assert.Single(notices, n => n.UserID == Ben);
    }

    [Fact]
    public async Task RejectCancelAndRemoveNotifyNobody()
    {
        var options = await SeedAsync(nameof(RejectCancelAndRemoveNotifyNobody));
        await using var context = new TAGDBContext(options);
        await Api(context, Ann).Request(To(Ben));
        var before = (await Notices(context)).Count;

        await Api(context, Ben).Reject(To(Ann));
        await Api(context, Ann).Request(To(Ben));
        await Api(context, Ann).Cancel(To(Ben));
        await Api(context, Ann).Request(To(Ben));
        await Api(context, Ben).Accept(To(Ann));
        var afterAccept = (await Notices(context)).Count;
        await Api(context, Ann).Remove(Ben);

        Assert.Equal(1, before);
        Assert.Equal((await Notices(context)).Count, afterAccept);
    }

    [Fact]
    public async Task SendingAgainAfterACancelNotifiesAgainButTheSameRequestOnlyOnce()
    {
        var options = await SeedAsync(nameof(SendingAgainAfterACancelNotifiesAgainButTheSameRequestOnlyOnce));
        await using var context = new TAGDBContext(options);
        var notifier = new FriendNotifier(context);

        await Api(context, Ann, notifier).Request(To(Ben));
        var first = await context.Friendships.SingleAsync();
        await notifier.RequestSentAsync(first.FriendshipID, Ann, Ben);
        Assert.Single(await Notices(context));

        await Api(context, Ann, notifier).Cancel(To(Ben));
        await Api(context, Ann, notifier).Request(To(Ben));
        Assert.Equal(2, (await Notices(context)).Count);
    }

    [Fact]
    public async Task BannedMembersAreNotNotified()
    {
        var options = await SeedAsync(nameof(BannedMembersAreNotNotified));
        await using var context = new TAGDBContext(options);
        context.Friendships.Add(new Friendship { RequesterUserID = Banned, AddresseeUserID = Ann, Status = Friendship.Pending });
        await context.SaveChangesAsync();
        var friendship = await context.Friendships.SingleAsync();

        await new FriendNotifier(context).RequestAcceptedAsync(friendship.FriendshipID, Banned, Ann);
        await new FriendNotifier(context).RequestSentAsync(friendship.FriendshipID, Ann, Banned);

        Assert.Empty(await Notices(context));
    }

    [Fact]
    public async Task ANotificationFailureNeverFailsTheFriendAction()
    {
        var options = await SeedAsync(nameof(ANotificationFailureNeverFailsTheFriendAction));
        await using var context = new TAGDBContext(options);
        var notifier = new ThrowingNotifier(context);

        Assert.Equal(201, await StatusOf(Api(context, Ann, notifier).Request(To(Ben))));
        Assert.Equal(200, await StatusOf(Api(context, Ben, notifier).Accept(To(Ann))));
        Assert.Equal(Friendship.Accepted, (await context.Friendships.SingleAsync()).Status);
    }

    [Fact]
    public async Task NamesInTheTextAreShortAndPlain()
    {
        var options = await SeedAsync(nameof(NamesInTheTextAreShortAndPlain));
        await using var context = new TAGDBContext(options);
        (await context.Users.FindAsync(Ann))!.PreferredName = "<b>" + new string('x', 200) + "</b>";
        await context.SaveChangesAsync();

        await Api(context, Ann).Request(To(Ben));

        var body = Assert.Single(await Notices(context)).Body;
        Assert.DoesNotContain("<", body);
        Assert.DoesNotContain(">", body);
        Assert.True(body.Length < 140);
    }

    [Fact]
    public async Task HiddenBannedAndBlockedMembersCannotSendRequests()
    {
        var options = await SeedAsync(nameof(HiddenBannedAndBlockedMembersCannotSendRequests));
        await using var context = new TAGDBContext(options);

        Assert.Equal(403, await StatusOf(Api(context, Hidden).Request(To(Ben))));
        Assert.Equal(403, await StatusOf(Api(context, Banned).Request(To(Ben))));
        Assert.Empty(await context.Friendships.ToListAsync());
        Assert.Empty(await Notices(context));
    }
}
