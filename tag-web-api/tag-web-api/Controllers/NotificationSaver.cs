// <copyright file="NotificationSaver.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers;

/// <summary>
/// Saves notifications for the header bell. Every notification needs a <c>DedupeKey</c>: one that already exists is skipped, and a
/// duplicate made at the same moment is tolerated, so the same event never notifies twice. Recipients are pinged so the bell updates.
/// </summary>
public class NotificationSaver
{
    private readonly TAGDBContext _context;
    private readonly NotificationPinger? _pinger;

    public NotificationSaver(TAGDBContext context, NotificationPinger? pinger = null)
    {
        _context = context;
        _pinger = pinger;
    }

    public async Task SaveAsync(IEnumerable<UserNotification> items)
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
