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

    // Where the person who reported something is sent from their notification: their own portal, since the content may be gone.
    public const string ReporterUrl = "/portal/user";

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

    /// <summary>
    /// A report moved from open to Resolved or Dismissed. The person who reported it is told it was reviewed (nothing about the
    /// outcome, the moderator or any notes), and every other moderator is told it was handled. The moderator who did it is not told.
    /// <paramref name="stamp"/> identifies this hand-over, so a report that is reopened and handled again notifies again, but calling
    /// twice for the same hand-over does not.
    /// </summary>
    public virtual async Task ReportHandledAsync(int reportId, int reporterUserId, int actingUserId, string targetType, string finalStatus, long stamp)
    {
        try
        {
            var now = DateTime.UtcNow;
            var drafts = new List<UserNotification>();

            if (reporterUserId != actingUserId && await _context.Users.AsNoTracking().AnyAsync(u => u.UserID == reporterUserId))
            {
                drafts.Add(new UserNotification
                {
                    UserID = reporterUserId,
                    Kind = NotificationKinds.ContentReportReviewed,
                    Title = "Your report was reviewed",
                    Body = "Thank you for helping keep TAG safe. A moderator has reviewed your report.",
                    Url = ReporterUrl,
                    Priority = 0,
                    DedupeKey = $"content-report-reviewed:{reportId}:{stamp}",
                    CreatedAt = now,
                });
            }

            var outcome = string.Equals(finalStatus, "Dismissed", StringComparison.OrdinalIgnoreCase) ? "dismissed" : "resolved";
            var moderatorIds = await _context.Users.AsNoTracking()
                .Where(u => u.Moderator && !u.MembershipBanned && u.UserID != actingUserId && u.UserID != reporterUserId)
                .Select(u => u.UserID)
                .ToListAsync();
            drafts.AddRange(moderatorIds.Select(userId => new UserNotification
            {
                UserID = userId,
                Kind = NotificationKinds.ContentReportHandled,
                Title = "Content report handled",
                Body = $"A {Clean(targetType)} report was {outcome}. See the moderation portal for details.",
                Url = PortalUrl,
                Priority = 0,
                DedupeKey = $"content-report-handled:{reportId}:{stamp}:{userId}",
                CreatedAt = now,
            }));

            await SaveAsync(drafts);
        }
        catch (Exception)
        {
            // The moderation change is already saved.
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
