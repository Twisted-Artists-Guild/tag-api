// <copyright file="PresenceController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;

namespace TAGWEBAPI.Controllers;

public static class PresenceRules
{
    /// <summary>A member is online when their last heartbeat is no older than this.</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromMinutes(5);

    /// <summary>A heartbeat inside this interval of the previous one is accepted but not written.</summary>
    public static readonly TimeSpan MinWriteInterval = TimeSpan.FromMinutes(1);

    public static bool IsOnline(DateTime? lastSeenAt, DateTime now) =>
        lastSeenAt.HasValue && now - lastSeenAt.Value <= OnlineWindow && lastSeenAt.Value <= now.AddMinutes(1);
}

/// <summary>
/// Records that the signed-in member is active. The member always comes from the token. The site sends a heartbeat while a member is
/// signed in and the tab is visible; this stores the time at most once a minute so the database is not written on every call.
/// Only accepted friends can read it (api/friends).
/// </summary>
[ApiController]
[Route("api/presence")]
[Authorize]
public class PresenceController : ControllerBase
{
    private readonly TAGDBContext context;

    public PresenceController(TAGDBContext context)
    {
        this.context = context;
    }

    [HttpPost("heartbeat")]
    public async Task<IActionResult> Heartbeat()
    {
        var me = VenueAccess.GetUserId(this.User);
        if (me == null)
        {
            return this.Unauthorized();
        }

        var user = await this.context.Users.FirstOrDefaultAsync(u => u.UserID == me.Value && !u.MembershipBanned).ConfigureAwait(false);
        if (user == null)
        {
            return this.NotFound();
        }

        var now = DateTime.UtcNow;
        if (user.LastSeenAt.HasValue && now - user.LastSeenAt.Value < PresenceRules.MinWriteInterval)
        {
            return this.Ok(new { recorded = false });
        }

        user.LastSeenAt = now;
        await this.context.SaveChangesAsync().ConfigureAwait(false);
        return this.Ok(new { recorded = true });
    }
}
