// <copyright file="ModerationNotifier.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers;

/// <summary>
/// Tells moderators when there is something to review. It uses the same notifications as events, so they show up in the header bell.
/// Every method is best effort: a notification must never make filing or handling a report fail, so problems are swallowed here and
/// the caller's change stands.
/// </summary>
public class ModerationNotifier
{
    public const string PortalUrl = "/portal/staff/moderation";

    private readonly TAGDBContext _context;
    private readonly NotificationPinger? _pinger;

    public ModerationNotifier(TAGDBContext context, NotificationPinger? pinger = null)
    {
        _context = context;
        _pinger = pinger;
    }

    /// <summary>
    /// A report was filed: every moderator except the reporter is told there is new activity to review. There is no on-shift flag, so
    /// all moderators are told. Moderators whose membership is banned are skipped. Safe to call twice for the same report.
    /// </summary>
    public virtual async Task ReportCreatedAsync(int reportId, int reporterUserId, string targetType)
    {
        try
        {
            var moderatorIds = await _context.Users.AsNoTracking()
                .Where(u => u.Moderator && !u.MembershipBanned && u.UserID != reporterUserId)
                .Select(u => u.UserID)
                .ToListAsync();

            var now = DateTime.UtcNow;
            await SaveAsync(moderatorIds.Select(userId => new UserNotification
            {
                UserID = userId,
                Kind = NotificationKinds.ContentReportNew,
                Title = "New content report to review",
                Body = $"New {Clean(targetType)} report. Open the moderation portal to review it.",
                Url = PortalUrl,
                Priority = 0,
                DedupeKey = $"content-report-new:{reportId}:{userId}",
                CreatedAt = now,
            }));
        }
        catch (Exception)
        {
            // The report is already saved; the moderators will still see it in the portal.
        }
    }

    // Only a known short word is put into the text, never anything the reporter typed.
    private static string Clean(string targetType) =>
        ContentReportRules.NormalizeTargetType(targetType) ?? "item";

    // Saves the notifications, skipping any already made under the same key and tolerating a duplicate made at the same moment.
    private async Task SaveAsync(IEnumerable<UserNotification> items)
    {
        var list = items.ToList();
        var keys = list.Select(n => n.DedupeKey!).ToList();
        var existing = (await _context.UserNotifications.AsNoTracking()
            .Where(n => n.DedupeKey != null && keys.Contains(n.DedupeKey))
            .Select(n => n.DedupeKey!)
            .ToListAsync()).ToHashSet();
        list = list.Where(n => !existing.Contains(n.DedupeKey!)).ToList();
        if (list.Count == 0)
        {
            return;
        }

        var saved = new List<UserNotification>();
        _context.UserNotifications.AddRange(list);
        try
        {
            await _context.SaveChangesAsync();
            saved = list;
        }
        catch (DbUpdateException)
        {
            foreach (var entry in _context.ChangeTracker.Entries<UserNotification>().Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
            }

            foreach (var item in list)
            {
                try
                {
                    _context.UserNotifications.Add(item);
                    await _context.SaveChangesAsync();
                    saved.Add(item);
                }
                catch (DbUpdateException)
                {
                    _context.Entry(item).State = EntityState.Detached;
                }
            }
        }

        if (_pinger != null)
        {
            await _pinger.PingAsync(saved.Select(n => n.UserID));
        }
    }
}
