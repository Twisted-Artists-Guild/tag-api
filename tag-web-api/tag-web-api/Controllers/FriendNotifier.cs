// <copyright file="FriendNotifier.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers;

/// <summary>
/// Tells members about friend requests in the header bell. A new request notifies the member who was asked; an accepted request
/// notifies the member who asked. Rejecting, cancelling and removing notify nobody. Every method is best effort: a notification must
/// never make the friend action fail, so problems are swallowed here and the caller's change stands.
/// </summary>
public class FriendNotifier
{
    public const string FriendsUrl = "/portal/user/friends";
    public const int MaxNameLength = 80;

    private readonly TAGDBContext _context;
    private readonly NotificationSaver _saver;

    public FriendNotifier(TAGDBContext context, NotificationPinger? pinger = null)
    {
        _context = context;
        _saver = new NotificationSaver(context, pinger);
    }

    /// <summary>Member <paramref name="requesterUserId"/> asked member <paramref name="addresseeUserId"/>. Safe to call twice.</summary>
    public virtual async Task RequestSentAsync(int friendshipId, int requesterUserId, int addresseeUserId)
    {
        try
        {
            if (!await IsActiveAsync(addresseeUserId))
            {
                return;
            }

            var name = await NameOfAsync(requesterUserId);
            await _saver.SaveAsync(new[]
            {
                new UserNotification
                {
                    UserID = addresseeUserId,
                    Kind = NotificationKinds.FriendRequestReceived,
                    Title = "New friend request",
                    Body = $"{name} sent you a friend request.",
                    Url = FriendsUrl,
                    Priority = 0,
                    DedupeKey = $"friend-request:{friendshipId}",
                    CreatedAt = DateTime.UtcNow,
                },
            });
        }
        catch (Exception)
        {
            // The request is already saved; the member will still see it on the Friends page.
        }
    }

    /// <summary>Member <paramref name="addresseeUserId"/> accepted the request of member <paramref name="requesterUserId"/>.</summary>
    public virtual async Task RequestAcceptedAsync(int friendshipId, int requesterUserId, int addresseeUserId)
    {
        try
        {
            if (!await IsActiveAsync(requesterUserId))
            {
                return;
            }

            var name = await NameOfAsync(addresseeUserId);
            await _saver.SaveAsync(new[]
            {
                new UserNotification
                {
                    UserID = requesterUserId,
                    Kind = NotificationKinds.FriendRequestAccepted,
                    Title = "Friend request accepted",
                    Body = $"{name} accepted your friend request.",
                    Url = FriendsUrl,
                    Priority = 0,
                    DedupeKey = $"friend-accepted:{friendshipId}",
                    CreatedAt = DateTime.UtcNow,
                },
            });
        }
        catch (Exception)
        {
            // The friendship is already saved.
        }
    }

    // Banned members are not notified.
    private Task<bool> IsActiveAsync(int userId) =>
        _context.Users.AsNoTracking().AnyAsync(u => u.UserID == userId && !u.MembershipBanned);

    // The member's display name, short and on one line. Shown as plain text by the bell.
    private async Task<string> NameOfAsync(int userId)
    {
        var user = await _context.Users.AsNoTracking()
            .Where(u => u.UserID == userId)
            .Select(u => new { u.PreferredName, u.FirstName, u.Username })
            .FirstOrDefaultAsync();
        var raw = user?.PreferredName ?? user?.FirstName ?? user?.Username ?? string.Empty;
        var clean = string.Join(' ', raw.Replace('<', ' ').Replace('>', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length == 0)
        {
            return "A member";
        }

        return clean.Length > MaxNameLength ? clean[..MaxNameLength].TrimEnd() + "…" : clean;
    }
}
