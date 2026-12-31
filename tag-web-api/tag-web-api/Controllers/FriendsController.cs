// <copyright file="FriendsController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers;

public class FriendTargetRequest
{
    public int UserId { get; set; }
}

public record FriendDto(int UserId, string? Username, string? DisplayName, DateTime Since, bool? Online = null, DateTime? LastSeenAt = null);

public record FriendPresenceDto(int UserId, string? Username, string? DisplayName, bool Online, DateTime? LastSeenAt);

public record FriendPage(List<FriendDto> Items, int Total, int Page, int PageSize);

/// <summary>
/// Friend requests and friendships. The member always comes from the token; the other member's id in a request only says who the
/// action is about. Rejecting or cancelling a request, and removing a friend, delete the row so the request can be sent again.
/// Banned, moderation-blocked and hidden members cannot be asked and do not show in lists.
/// </summary>
[ApiController]
[Route("api/friends")]
[Authorize]
public class FriendsController : ControllerBase
{
    public const int MaxPendingOutgoing = 100;
    public const int DefaultPageSize = 25;
    public const int MaxPageSize = 100;

    private readonly TAGDBContext context;
    private readonly FriendNotifier notifier;

    public FriendsController(TAGDBContext context, NotificationPinger? pinger = null, FriendNotifier? notifier = null)
    {
        this.context = context;
        this.notifier = notifier ?? new FriendNotifier(context, pinger);
    }

    private class FriendRow
    {
        public int OtherId { get; set; }

        public DateTime When { get; set; }
    }

    /// <summary>My accepted friends, newest first.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int page = 1, [FromQuery] int pageSize = DefaultPageSize)
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        var rows = this.context.Friendships.AsNoTracking()
            .Where(f => f.Status == Friendship.Accepted && (f.RequesterUserID == me.Value || f.AddresseeUserID == me.Value))
            .Select(f => new FriendRow { OtherId = f.RequesterUserID == me.Value ? f.AddresseeUserID : f.RequesterUserID, When = f.RespondedAt ?? f.CreatedAt });
        return this.Ok(await this.ToPageAsync(rows, page, pageSize, includePresence: true).ConfigureAwait(false));
    }

    /// <summary>
    /// My accepted friends with their presence, most recently seen first, so friends who are online come first. At most
    /// <paramref name="limit"/> (default 50, up to 100). Only accepted friends are ever included.
    /// </summary>
    [HttpGet("presence")]
    public async Task<IActionResult> Presence([FromQuery] int limit = 50)
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        limit = limit < 1 ? 50 : Math.Min(limit, MaxPageSize);
        var rows = this.context.Friendships.AsNoTracking()
            .Where(f => f.Status == Friendship.Accepted && (f.RequesterUserID == me.Value || f.AddresseeUserID == me.Value))
            .Select(f => new FriendRow { OtherId = f.RequesterUserID == me.Value ? f.AddresseeUserID : f.RequesterUserID, When = f.CreatedAt });

        var friends = await (from r in rows
                             join u in this.context.Users.AsNoTracking() on r.OtherId equals u.UserID
                             where !u.MembershipBanned && !u.IsModerationBlocked && !u.HideFromPublic
                             select new { u.UserID, u.Username, u.PreferredName, u.FirstName, u.LastSeenAt })
            .OrderByDescending(v => v.LastSeenAt.HasValue)
            .ThenByDescending(v => v.LastSeenAt)
            .ThenBy(v => v.UserID)
            .Take(limit)
            .ToListAsync()
            .ConfigureAwait(false);

        var now = DateTime.UtcNow;
        return this.Ok(friends.Select(v => new FriendPresenceDto(
            v.UserID,
            v.Username,
            v.PreferredName ?? v.FirstName ?? v.Username,
            PresenceRules.IsOnline(v.LastSeenAt, now),
            v.LastSeenAt)).ToList());
    }

    /// <summary>Requests other members sent me that I have not answered, newest first.</summary>
    [HttpGet("requests/incoming")]
    public async Task<IActionResult> Incoming([FromQuery] int page = 1, [FromQuery] int pageSize = DefaultPageSize)
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        var rows = this.context.Friendships.AsNoTracking()
            .Where(f => f.Status == Friendship.Pending && f.AddresseeUserID == me.Value)
            .Select(f => new FriendRow { OtherId = f.RequesterUserID, When = f.CreatedAt });
        return this.Ok(await this.ToPageAsync(rows, page, pageSize).ConfigureAwait(false));
    }

    /// <summary>Requests I sent that have not been answered, newest first.</summary>
    [HttpGet("requests/outgoing")]
    public async Task<IActionResult> Outgoing([FromQuery] int page = 1, [FromQuery] int pageSize = DefaultPageSize)
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        var rows = this.context.Friendships.AsNoTracking()
            .Where(f => f.Status == Friendship.Pending && f.RequesterUserID == me.Value)
            .Select(f => new FriendRow { OtherId = f.AddresseeUserID, When = f.CreatedAt });
        return this.Ok(await this.ToPageAsync(rows, page, pageSize).ConfigureAwait(false));
    }

    /// <summary>How I am connected to one member: Self, None, Friends, RequestSent or RequestReceived.</summary>
    [HttpGet("status/{userId:int}")]
    public async Task<IActionResult> Status(int userId)
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        if (userId == me.Value)
        {
            return this.Ok(new { userId, status = "Self" });
        }

        var friendship = await this.FindPairAsync(me.Value, userId, asTracking: false).ConfigureAwait(false);
        var status = friendship == null
            ? "None"
            : friendship.Status == Friendship.Accepted
                ? "Friends"
                : friendship.RequesterUserID == me.Value ? "RequestSent" : "RequestReceived";
        return this.Ok(new { userId, status });
    }

    /// <summary>Sends a friend request.</summary>
    [HttpPost("request")]
    public async Task<IActionResult> Request([FromBody] FriendTargetRequest request)
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        if (request == null || request.UserId <= 0)
        {
            return this.BadRequest(new { message = "A member is required." });
        }

        if (request.UserId == me.Value)
        {
            return this.BadRequest(new { message = "You cannot send a friend request to yourself." });
        }

        var canAsk = await this.context.Users.AsNoTracking()
            .AnyAsync(u => u.UserID == me.Value && !u.MembershipBanned && !u.IsModerationBlocked && !u.HideFromPublic)
            .ConfigureAwait(false);
        if (!canAsk)
        {
            // Hidden members do not show in anyone's lists, so a request from them could never be answered.
            return this.StatusCode(StatusCodes.Status403Forbidden, new { message = "Your profile must be visible to send friend requests." });
        }

        var target = await this.context.Users.AsNoTracking()
            .Where(u => u.UserID == request.UserId && !u.MembershipBanned && !u.IsModerationBlocked && !u.HideFromPublic)
            .Select(u => u.UserID)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);
        if (target == 0)
        {
            return this.NotFound(new { message = "That member was not found." });
        }

        var existing = await this.FindPairAsync(me.Value, request.UserId, asTracking: false).ConfigureAwait(false);
        if (existing != null)
        {
            return this.Conflict(new
            {
                message = existing.Status == Friendship.Accepted
                    ? "You are already friends."
                    : existing.RequesterUserID == me.Value
                        ? "You already sent this member a request."
                        : "This member already sent you a request. Accept it instead.",
            });
        }

        var pending = await this.context.Friendships.CountAsync(f => f.RequesterUserID == me.Value && f.Status == Friendship.Pending).ConfigureAwait(false);
        if (pending >= MaxPendingOutgoing)
        {
            return this.Conflict(new { message = $"You have {MaxPendingOutgoing} requests waiting for an answer. Cancel some before sending more." });
        }

        var friendship = new Friendship { RequesterUserID = me.Value, AddresseeUserID = request.UserId, Status = Friendship.Pending, CreatedAt = DateTime.UtcNow };
        this.context.Friendships.Add(friendship);
        try
        {
            await this.context.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // A request between the two members was saved at the same moment.
            return this.Conflict(new { message = "A request between you and this member already exists." });
        }

        await this.NotifyAsync(() => this.notifier.RequestSentAsync(friendship.FriendshipID, me.Value, request.UserId)).ConfigureAwait(false);
        return this.StatusCode(StatusCodes.Status201Created, new { userId = request.UserId, status = "RequestSent" });
    }

    /// <summary>Accepts a request that member <c>userId</c> sent me.</summary>
    [HttpPost("accept")]
    public async Task<IActionResult> Accept([FromBody] FriendTargetRequest request)
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        var friendship = await this.FindPendingAsync(requester: request?.UserId ?? 0, addressee: me.Value).ConfigureAwait(false);
        if (friendship == null)
        {
            return this.NotFound(new { message = "There is no request from that member to accept." });
        }

        friendship.Status = Friendship.Accepted;
        friendship.RespondedAt = DateTime.UtcNow;
        await this.context.SaveChangesAsync().ConfigureAwait(false);
        await this.NotifyAsync(() => this.notifier.RequestAcceptedAsync(friendship.FriendshipID, friendship.RequesterUserID, me.Value)).ConfigureAwait(false);
        return this.Ok(new { userId = friendship.RequesterUserID, status = "Friends" });
    }

    /// <summary>Rejects a request that member <c>userId</c> sent me. The request is deleted.</summary>
    [HttpPost("reject")]
    public async Task<IActionResult> Reject([FromBody] FriendTargetRequest request)
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        var friendship = await this.FindPendingAsync(requester: request?.UserId ?? 0, addressee: me.Value).ConfigureAwait(false);
        if (friendship == null)
        {
            return this.NotFound(new { message = "There is no request from that member to reject." });
        }

        this.context.Friendships.Remove(friendship);
        await this.context.SaveChangesAsync().ConfigureAwait(false);
        return this.NoContent();
    }

    /// <summary>Cancels a request I sent to member <c>userId</c>. The request is deleted.</summary>
    [HttpPost("cancel")]
    public async Task<IActionResult> Cancel([FromBody] FriendTargetRequest request)
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        var friendship = await this.FindPendingAsync(requester: me.Value, addressee: request?.UserId ?? 0).ConfigureAwait(false);
        if (friendship == null)
        {
            return this.NotFound(new { message = "There is no request to that member to cancel." });
        }

        this.context.Friendships.Remove(friendship);
        await this.context.SaveChangesAsync().ConfigureAwait(false);
        return this.NoContent();
    }

    /// <summary>Removes a friend. Either side can do it. Removing someone who is not a friend is harmless.</summary>
    [HttpDelete("{userId:int}")]
    public async Task<IActionResult> Remove(int userId)
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        var friendship = await this.FindPairAsync(me.Value, userId, asTracking: true).ConfigureAwait(false);
        if (friendship != null && friendship.Status == Friendship.Accepted)
        {
            this.context.Friendships.Remove(friendship);
            await this.context.SaveChangesAsync().ConfigureAwait(false);
        }

        return this.NoContent();
    }

    // A notification must never make the friend action fail: the change is already saved.
    private async Task NotifyAsync(Func<Task> send)
    {
        try
        {
            await send().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The member will still see the request on the Friends page.
        }
    }

    private Task<Friendship?> FindPairAsync(int me, int other, bool asTracking)
    {
        var query = asTracking ? this.context.Friendships.AsQueryable() : this.context.Friendships.AsNoTracking();
        return query.FirstOrDefaultAsync(f =>
            (f.RequesterUserID == me && f.AddresseeUserID == other) || (f.RequesterUserID == other && f.AddresseeUserID == me));
    }

    private Task<Friendship?> FindPendingAsync(int requester, int addressee) =>
        this.context.Friendships.FirstOrDefaultAsync(f =>
            f.Status == Friendship.Pending && f.RequesterUserID == requester && f.AddresseeUserID == addressee);

    // Joins the other member's name and leaves out banned, blocked and hidden members. Presence is only filled in for friends.
    private async Task<FriendPage> ToPageAsync(IQueryable<FriendRow> rows, int page, int pageSize, bool includePresence = false)
    {
        page = Math.Max(page, 1);
        pageSize = pageSize < 1 ? DefaultPageSize : Math.Min(pageSize, MaxPageSize);

        var visible = from r in rows
                      join u in this.context.Users.AsNoTracking() on r.OtherId equals u.UserID
                      where !u.MembershipBanned && !u.IsModerationBlocked && !u.HideFromPublic
                      select new { r.When, u.UserID, u.Username, u.PreferredName, u.FirstName, u.LastSeenAt };

        var total = await visible.CountAsync().ConfigureAwait(false);
        var items = await visible
            .OrderByDescending(v => v.When)
            .ThenBy(v => v.UserID)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync()
            .ConfigureAwait(false);

        var now = DateTime.UtcNow;
        return new FriendPage(
            items.Select(v => new FriendDto(
                v.UserID,
                v.Username,
                v.PreferredName ?? v.FirstName ?? v.Username,
                v.When,
                includePresence ? PresenceRules.IsOnline(v.LastSeenAt, now) : null,
                includePresence ? v.LastSeenAt : null)).ToList(),
            total,
            page,
            pageSize);
    }
}
