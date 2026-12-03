// <copyright file="NotificationController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers
{
    /// <summary>
    /// The signed-in user's event notifications. The user always comes from the token, so nobody can read or change another
    /// person's. Pinned notifications (reminders until the event ends) are listed first.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("api/notifications")]
    public class NotificationController : ControllerBase
    {
        private const int MaxLimit = 50;
        private const int MaxMarkAtOnce = 500;

        private readonly TAGDBContext _context;
        private readonly TimeProvider _time;

        public NotificationController(TAGDBContext context, TimeProvider? time = null)
        {
            _context = context;
            _time = time ?? TimeProvider.System;
        }

        [HttpGet]
        public async Task<IActionResult> GetMine([FromQuery] bool unreadOnly = false, [FromQuery] int limit = 20)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            var now = _time.GetUtcNow().UtcDateTime;
            var mine = _context.UserNotifications.AsNoTracking().Where(n => n.UserID == userId.Value);
            var unread = await mine.CountAsync(n => n.ReadAt == null);
            var query = unreadOnly ? mine.Where(n => n.ReadAt == null) : mine;
            var rows = await query
                .OrderByDescending(n => n.PinnedUntil != null && n.PinnedUntil > now)
                .ThenByDescending(n => n.CreatedAt)
                .Take(Math.Clamp(limit, 1, MaxLimit))
                .ToListAsync();

            return Ok(new
            {
                UnreadCount = unread,
                Items = rows.Select(n => new
                {
                    n.UserNotificationID,
                    n.Kind,
                    n.Title,
                    n.Body,
                    n.Url,
                    n.DirectionsUrl,
                    n.EventID,
                    n.EventTicketID,
                    HighPriority = n.Priority > 0,
                    Pinned = n.PinnedUntil != null && n.PinnedUntil > now,
                    n.PinnedUntil,
                    n.CreatedAt,
                    Read = n.ReadAt != null,
                }),
            });
        }

        [HttpPost("{id:int}/read")]
        public async Task<IActionResult> MarkRead(int id)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            var notification = await _context.UserNotifications.FirstOrDefaultAsync(n => n.UserNotificationID == id && n.UserID == userId.Value);
            if (notification == null)
            {
                return NotFound();
            }

            notification.ReadAt ??= _time.GetUtcNow().UtcDateTime;
            await _context.SaveChangesAsync();
            return NoContent();
        }

        [HttpPost("read-all")]
        public async Task<IActionResult> MarkAllRead()
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            var now = _time.GetUtcNow().UtcDateTime;
            var unread = await _context.UserNotifications.Where(n => n.UserID == userId.Value && n.ReadAt == null).Take(MaxMarkAtOnce).ToListAsync();
            foreach (var notification in unread)
            {
                notification.ReadAt = now;
            }

            await _context.SaveChangesAsync();
            return Ok(new { Marked = unread.Count });
        }
    }
}
