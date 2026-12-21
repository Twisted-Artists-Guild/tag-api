// <copyright file="ModeratorsController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers;

/// <summary>
/// Who may administer moderators and other privileged user data: users flagged Moderator, and anyone holding the admin role in
/// their token. The caller always comes from the token.
/// </summary>
public static class ModeratorAccess
{
    public const string ModeratorStaffRoleName = "Moderator";

    public static bool IsAdmin(ClaimsPrincipal? user) =>
        user != null && (user.IsInRole("admin") || user.HasClaim("roles", "admin"));

    public static async Task<bool> CanAdministerAsync(TAGDBContext context, ClaimsPrincipal? user, int userId) =>
        IsAdmin(user) || await VenueAccess.IsStaffAsync(context, userId).ConfigureAwait(false);

    /// <summary>
    /// Whether a signed-in user may see or change another user's private data (details, privacy settings): that user themselves, an
    /// admin, a moderator, or an active staff member. <paramref name="viewerUserId"/> must come from the token, never the request.
    /// </summary>
    public static async Task<bool> CanAccessUserDataAsync(TAGDBContext context, ClaimsPrincipal? user, int viewerUserId, int targetUserId)
    {
        if (viewerUserId <= 0)
        {
            return false;
        }

        if (viewerUserId == targetUserId || IsAdmin(user) || await VenueAccess.IsStaffAsync(context, viewerUserId).ConfigureAwait(false))
        {
            return true;
        }

        var now = DateTime.UtcNow;
        return await context.Staffs.AsNoTracking()
            .AnyAsync(s => s.UserID == viewerUserId && s.Active && (!s.LeaveDate.HasValue || s.LeaveDate.Value > now))
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Grants and revokes the moderator role. This is the only way the role changes: it is audited, and granting also makes sure the
/// person has an active staff record, which moderation actions need. Callers who may not administer moderators get 404.
/// </summary>
[ApiController]
[Route("api/moderators")]
[Authorize]
public class ModeratorsController : ControllerBase
{
    private readonly TAGDBContext context;

    public ModeratorsController(TAGDBContext context)
    {
        this.context = context;
    }

    /// <summary>The current moderators, and whether each has an active staff record.</summary>
    [HttpGet]
    public async Task<ActionResult<IEnumerable<ModeratorDto>>> List()
    {
        if (await this.DenyAsync() is { } denied)
        {
            return denied;
        }

        var moderators = await this.context.Users.AsNoTracking()
            .Where(u => u.Moderator)
            .OrderBy(u => u.Username)
            .Select(u => new ModeratorDto(
                u.UserID,
                u.Username,
                u.PreferredName,
                this.context.Staffs.Any(s => s.UserID == u.UserID && s.Active)))
            .ToListAsync();
        return this.Ok(moderators);
    }

    /// <summary>Makes a user a moderator. Safe to repeat.</summary>
    [HttpPut("{userId:int}")]
    public async Task<ActionResult<ModeratorDto>> Grant(int userId)
    {
        if (await this.DenyAsync() is { } denied)
        {
            return denied;
        }

        var user = await this.context.Users.FirstOrDefaultAsync(u => u.UserID == userId);
        if (user == null)
        {
            return this.NotFound();
        }

        var staff = await this.context.Staffs.FirstOrDefaultAsync(s => s.UserID == userId && s.Active)
            ?? await this.context.Staffs.FirstOrDefaultAsync(s => s.UserID == userId);
        var staffAction = "existing";
        if (staff == null || !staff.Active)
        {
            var roleId = await this.context.Set<StaffRole>().AsNoTracking()
                .Where(r => r.RoleName == ModeratorAccess.ModeratorStaffRoleName)
                .Select(r => (int?)r.StaffRoleID)
                .FirstOrDefaultAsync();
            if (roleId == null)
            {
                staffAction = "none";
            }
            else if (staff == null)
            {
                this.context.Staffs.Add(new Staff { UserID = userId, StaffRoleID = roleId.Value, Active = true, Note = string.Empty, StartDate = DateTime.UtcNow });
                staffAction = "created";
            }
            else
            {
                staff.Active = true;
                staff.LeaveDate = null;
                staffAction = "reactivated";
            }
        }

        var changed = !user.Moderator || staffAction is "created" or "reactivated";
        user.Moderator = true;
        if (changed)
        {
            this.AddAudit("Moderator role granted", "grant", userId, $"staffRecord={staffAction}");
            await this.context.SaveChangesAsync();
        }

        return this.Ok(await this.DescribeAsync(userId));
    }

    /// <summary>Removes the moderator role. The last moderator cannot be removed. The staff record is left as it is.</summary>
    [HttpDelete("{userId:int}")]
    public async Task<IActionResult> Revoke(int userId)
    {
        if (await this.DenyAsync() is { } denied)
        {
            return denied;
        }

        var user = await this.context.Users.FirstOrDefaultAsync(u => u.UserID == userId);
        if (user == null)
        {
            return this.NotFound();
        }

        if (!user.Moderator)
        {
            return this.NoContent();
        }

        if (await this.context.Users.CountAsync(u => u.Moderator) <= 1)
        {
            return this.Conflict(new { message = "The last moderator cannot be removed. Make someone else a moderator first." });
        }

        user.Moderator = false;
        this.AddAudit("Moderator role revoked", "revoke", userId, null);
        await this.context.SaveChangesAsync();
        return this.NoContent();
    }

    private async Task<ActionResult?> DenyAsync()
    {
        var callerId = VenueAccess.GetUserId(this.User);
        if (callerId == null)
        {
            return this.Unauthorized();
        }

        return await ModeratorAccess.CanAdministerAsync(this.context, this.User, callerId.Value) ? null : this.NotFound();
    }

    private async Task<ModeratorDto> DescribeAsync(int userId) =>
        await this.context.Users.AsNoTracking()
            .Where(u => u.UserID == userId)
            .Select(u => new ModeratorDto(u.UserID, u.Username, u.PreferredName, this.context.Staffs.Any(s => s.UserID == u.UserID && s.Active)))
            .FirstAsync();

    // Added to the same save as the change, so a role change is never recorded without its audit row or the other way round.
    private void AddAudit(string shortText, string operation, int targetUserId, string? extra)
    {
        this.context.Set<Log>().Add(new Log
        {
            ShortText = shortText,
            Tags = $"scope=audit;entity=user;event=moderator;operation={operation};result=success;channel=db",
            Critical = true,
            LoggedData = $"actingUserId={VenueAccess.GetUserId(this.User)};targetUserId={targetUserId}" + (extra == null ? string.Empty : $";{extra}"),
            UserID = targetUserId,
            LogTimestamp = DateTime.UtcNow,
        });
    }
}

public record ModeratorDto(int UserId, string? Username, string? PreferredName, bool HasActiveStaffRecord);
