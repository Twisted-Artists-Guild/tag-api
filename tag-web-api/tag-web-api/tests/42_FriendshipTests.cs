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

// Story #531: friend requests and friendships, always for the signed-in member.
public class FriendshipTests
{
    private const int Ann = 1;
    private const int Ben = 2;
    private const int Cat = 3;
    private const int Banned = 4;
    private const int Hidden = 5;

    private static FriendsController Api(TAGDBContext context, int? userId) => new(context)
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
            new User { UserID = Cat, EmailOne = "cat@example.com", Username = "cat" },
            new User { UserID = Banned, EmailOne = "banned@example.com", Username = "banned", MembershipBanned = true },
            new User { UserID = Hidden, EmailOne = "hidden@example.com", Username = "hidden", HideFromPublic = true });
        await context.SaveChangesAsync();
        return options;
    }

    private static async Task<int> StatusOf(Task<IActionResult> call) => (await call as IStatusCodeActionResult)?.StatusCode ?? 0;

    private static async Task<string?> StatusText(FriendsController api, int other)
    {
        var ok = Assert.IsType<OkObjectResult>(await api.Status(other));
        return Prop(ok.Value, "status") as string;
    }

    private static async Task<FriendPage> PageOf(Task<IActionResult> call) => Assert.IsType<FriendPage>(Assert.IsType<OkObjectResult>(await call).Value);

    private static FriendTargetRequest To(int id) => new() { UserId = id };

    [Fact]
    public async Task SignedOutIsRefusedEverywhere()
    {
        var options = await SeedAsync(nameof(SignedOutIsRefusedEverywhere));
        await using var context = new TAGDBContext(options);
        var api = Api(context, null);

        Assert.Equal(401, await StatusOf(api.List()));
        Assert.Equal(401, await StatusOf(api.Incoming()));
        Assert.Equal(401, await StatusOf(api.Outgoing()));
        Assert.Equal(401, await StatusOf(api.Status(Ben)));
        Assert.Equal(401, await StatusOf(api.Request(To(Ben))));
        Assert.Equal(401, await StatusOf(api.Accept(To(Ben))));
        Assert.Equal(401, await StatusOf(api.Reject(To(Ben))));
        Assert.Equal(401, await StatusOf(api.Cancel(To(Ben))));
        Assert.Equal(401, await StatusOf(api.Remove(Ben)));
    }

    [Fact]
    public async Task RequestCreatesAPendingFriendshipFromTheCaller()
    {
        var options = await SeedAsync(nameof(RequestCreatesAPendingFriendshipFromTheCaller));
        await using var context = new TAGDBContext(options);

        Assert.Equal(201, await StatusOf(Api(context, Ann).Request(To(Ben))));

        var row = Assert.Single(await context.Friendships.ToListAsync());
        Assert.Equal((Ann, Ben, Friendship.Pending), (row.RequesterUserID, row.AddresseeUserID, row.Status));
        Assert.Equal("RequestSent", await StatusText(Api(context, Ann), Ben));
        Assert.Equal("RequestReceived", await StatusText(Api(context, Ben), Ann));
        Assert.Equal("None", await StatusText(Api(context, Cat), Ann));
        Assert.Equal("Self", await StatusText(Api(context, Ann), Ann));
    }

    [Fact]
    public async Task InvalidRequestsAreRefused()
    {
        var options = await SeedAsync(nameof(InvalidRequestsAreRefused));
        await using var context = new TAGDBContext(options);
        var api = Api(context, Ann);

        Assert.Equal(400, await StatusOf(api.Request(To(Ann))));
        Assert.Equal(400, await StatusOf(api.Request(To(0))));
        Assert.Equal(400, await StatusOf(api.Request(null!)));
        Assert.Equal(404, await StatusOf(api.Request(To(99))));
        Assert.Equal(404, await StatusOf(api.Request(To(Banned))));
        Assert.Equal(404, await StatusOf(api.Request(To(Hidden))));
        Assert.Empty(await context.Friendships.ToListAsync());
    }

    [Fact]
    public async Task DuplicateAndCrossRequestsAreRefused()
    {
        var options = await SeedAsync(nameof(DuplicateAndCrossRequestsAreRefused));
        await using var context = new TAGDBContext(options);

        await Api(context, Ann).Request(To(Ben));
        Assert.Equal(409, await StatusOf(Api(context, Ann).Request(To(Ben))));
        Assert.Equal(409, await StatusOf(Api(context, Ben).Request(To(Ann))));

        await Api(context, Ben).Accept(To(Ann));
        Assert.Equal(409, await StatusOf(Api(context, Ann).Request(To(Ben))));
        Assert.Equal(409, await StatusOf(Api(context, Ben).Request(To(Ann))));
        Assert.Single(await context.Friendships.ToListAsync());
    }

    [Fact]
    public async Task OnlyTheAddresseeCanAcceptOrReject()
    {
        var options = await SeedAsync(nameof(OnlyTheAddresseeCanAcceptOrReject));
        await using var context = new TAGDBContext(options);
        await Api(context, Ann).Request(To(Ben));

        Assert.Equal(404, await StatusOf(Api(context, Ann).Accept(To(Ben))));
        Assert.Equal(404, await StatusOf(Api(context, Cat).Accept(To(Ann))));
        Assert.Equal(404, await StatusOf(Api(context, Ann).Reject(To(Ben))));
        Assert.Equal(Friendship.Pending, (await context.Friendships.SingleAsync()).Status);

        Assert.Equal(200, await StatusOf(Api(context, Ben).Accept(To(Ann))));
        var row = await context.Friendships.SingleAsync();
        Assert.Equal(Friendship.Accepted, row.Status);
        Assert.NotNull(row.RespondedAt);
        Assert.Equal("Friends", await StatusText(Api(context, Ann), Ben));
        Assert.Equal("Friends", await StatusText(Api(context, Ben), Ann));
        Assert.Equal(404, await StatusOf(Api(context, Ben).Accept(To(Ann))));
    }

    [Fact]
    public async Task RejectDeletesTheRequestSoItCanBeSentAgain()
    {
        var options = await SeedAsync(nameof(RejectDeletesTheRequestSoItCanBeSentAgain));
        await using var context = new TAGDBContext(options);
        await Api(context, Ann).Request(To(Ben));

        Assert.Equal(204, await StatusOf(Api(context, Ben).Reject(To(Ann))));
        Assert.Empty(await context.Friendships.ToListAsync());
        Assert.Equal(201, await StatusOf(Api(context, Ann).Request(To(Ben))));
    }

    [Fact]
    public async Task OnlyTheRequesterCanCancel()
    {
        var options = await SeedAsync(nameof(OnlyTheRequesterCanCancel));
        await using var context = new TAGDBContext(options);
        await Api(context, Ann).Request(To(Ben));

        Assert.Equal(404, await StatusOf(Api(context, Ben).Cancel(To(Ann))));
        Assert.Equal(404, await StatusOf(Api(context, Cat).Cancel(To(Ben))));
        Assert.Single(await context.Friendships.ToListAsync());

        Assert.Equal(204, await StatusOf(Api(context, Ann).Cancel(To(Ben))));
        Assert.Empty(await context.Friendships.ToListAsync());
    }

    [Fact]
    public async Task EitherSideCanRemoveAFriendAndPendingRequestsAreUntouched()
    {
        var options = await SeedAsync(nameof(EitherSideCanRemoveAFriendAndPendingRequestsAreUntouched));
        await using var context = new TAGDBContext(options);
        await Api(context, Ann).Request(To(Ben));

        Assert.Equal(204, await StatusOf(Api(context, Ann).Remove(Ben)));
        Assert.Single(await context.Friendships.ToListAsync());

        await Api(context, Ben).Accept(To(Ann));
        Assert.Equal(204, await StatusOf(Api(context, Ben).Remove(Ann)));
        Assert.Empty(await context.Friendships.ToListAsync());
        Assert.Equal(204, await StatusOf(Api(context, Ben).Remove(Ann)));

        await Api(context, Cat).Request(To(Ann));
        await Api(context, Ann).Accept(To(Cat));
        Assert.Equal(204, await StatusOf(Api(context, Cat).Remove(Ann)));
        Assert.Empty(await context.Friendships.ToListAsync());
    }

    [Fact]
    public async Task ListsShowOnlyMyOwnConnectionsWithNames()
    {
        var options = await SeedAsync(nameof(ListsShowOnlyMyOwnConnectionsWithNames));
        await using var context = new TAGDBContext(options);
        await Api(context, Ann).Request(To(Ben));
        await Api(context, Ben).Accept(To(Ann));
        await Api(context, Cat).Request(To(Ann));

        var friends = await PageOf(Api(context, Ann).List());
        var friend = Assert.Single(friends.Items);
        Assert.Equal((Ben, "ben", "Ben"), (friend.UserId, friend.Username, friend.DisplayName));

        var incoming = await PageOf(Api(context, Ann).Incoming());
        Assert.Equal(Cat, Assert.Single(incoming.Items).UserId);
        Assert.Empty((await PageOf(Api(context, Ann).Outgoing())).Items);

        await Api(context, Ann).Remove(Ben);
        await Api(context, Ben).Request(To(Cat));
        var outgoing = await PageOf(Api(context, Ben).Outgoing());
        Assert.Equal(Cat, Assert.Single(outgoing.Items).UserId);
        Assert.Empty((await PageOf(Api(context, Cat).List())).Items);
        Assert.Equal("Ann A", (await PageOf(Api(context, Cat).Outgoing())).Items.Single(i => i.UserId == Ann).DisplayName);
        Assert.Equal(Ben, Assert.Single((await PageOf(Api(context, Cat).Incoming())).Items).UserId);
    }

    [Fact]
    public async Task ListsLeaveOutBannedMembersAndPage()
    {
        var options = await SeedAsync(nameof(ListsLeaveOutBannedMembersAndPage));
        await using var context = new TAGDBContext(options);
        context.Friendships.AddRange(
            new Friendship { RequesterUserID = Ann, AddresseeUserID = Ben, Status = Friendship.Accepted, CreatedAt = DateTime.UtcNow.AddDays(-3) },
            new Friendship { RequesterUserID = Cat, AddresseeUserID = Ann, Status = Friendship.Accepted, CreatedAt = DateTime.UtcNow.AddDays(-2) },
            new Friendship { RequesterUserID = Ann, AddresseeUserID = Banned, Status = Friendship.Accepted, CreatedAt = DateTime.UtcNow.AddDays(-1) });
        await context.SaveChangesAsync();

        var all = await PageOf(Api(context, Ann).List());
        Assert.Equal(2, all.Total);
        Assert.Equal(new[] { Cat, Ben }, all.Items.Select(i => i.UserId).ToArray());

        var second = await PageOf(Api(context, Ann).List(page: 2, pageSize: 1));
        Assert.Equal((2, 1, Ben), (second.Total, second.PageSize, Assert.Single(second.Items).UserId));
        Assert.Equal(FriendsController.MaxPageSize, (await PageOf(Api(context, Ann).List(pageSize: 5000))).PageSize);
    }

    [Fact]
    public async Task TheNumberOfWaitingRequestsIsCapped()
    {
        var options = await SeedAsync(nameof(TheNumberOfWaitingRequestsIsCapped));
        await using var context = new TAGDBContext(options);
        for (var i = 0; i < FriendsController.MaxPendingOutgoing; i++)
        {
            context.Friendships.Add(new Friendship { RequesterUserID = Ann, AddresseeUserID = 1000 + i, Status = Friendship.Pending });
        }

        await context.SaveChangesAsync();

        Assert.Equal(409, await StatusOf(Api(context, Ann).Request(To(Ben))));
    }
}
