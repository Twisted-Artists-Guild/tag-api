// <copyright file="EventNotifier.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Controllers
{
    using System.Globalization;
    using Microsoft.AspNetCore.SignalR;
    using Microsoft.EntityFrameworkCore;
    using TAGWEBAPI.Data;
    using TAGWEBAPI.Hubs;
    using TAGWEBAPI.Models;

    /// <summary>
    /// When to remind someone about an event: 24 hours, 2 hours and 30 minutes before it starts. Pure, so every edge is testable.
    /// </summary>
    public static class ReminderPlanner
    {
        // Smallest first, so the most urgent reminder that applies is the one chosen.
        public static readonly (TimeSpan Lead, string Kind)[] Leads =
        {
            (TimeSpan.FromMinutes(30), NotificationKinds.Reminder30m),
            (TimeSpan.FromHours(2), NotificationKinds.Reminder2h),
            (TimeSpan.FromHours(24), NotificationKinds.Reminder24h),
        };

        public static readonly TimeSpan Horizon = TimeSpan.FromHours(24);

        /// <summary>
        /// The reminder to send now for a ticket holder, or null. A reminder is due once its lead time has passed and the event
        /// has not started. It is skipped if the person only got their ticket after that moment (nobody needs "starts in 24
        /// hours" minutes after buying), and if the job was down, the one reminder that still makes sense is sent late, not every
        /// missed one.
        /// </summary>
        public static string? DueKind(DateTime nowUtc, DateTime startUtc, DateTime ticketCreatedUtc)
        {
            if (nowUtc >= startUtc)
            {
                return null;
            }

            foreach (var (lead, kind) in Leads)
            {
                var due = startUtc - lead;
                if (due <= nowUtc && ticketCreatedUtc <= due)
                {
                    return kind;
                }
            }

            return null;
        }

        public static string Until(TimeSpan span)
        {
            if (span.TotalMinutes < 1.5)
            {
                return "in a minute";
            }

            if (span.TotalMinutes < 90)
            {
                return $"in {(int)Math.Round(span.TotalMinutes)} minutes";
            }

            if (span.TotalHours < 36)
            {
                var hours = (int)Math.Round(span.TotalHours);
                return hours <= 1 ? "in about an hour" : $"in about {hours} hours";
            }

            return $"in about {(int)Math.Round(span.TotalDays)} days";
        }
    }

    /// <summary>Tells the signed-in browser that it has something new, without saying what (the content is fetched with its own sign-in).</summary>
    public class NotificationPinger
    {
        private readonly IHubContext<MessagingHub> _hub;

        public NotificationPinger(IHubContext<MessagingHub> hub)
        {
            _hub = hub;
        }

        public async Task PingAsync(IEnumerable<int> userIds)
        {
            foreach (var userId in userIds.Distinct())
            {
                try
                {
                    await _hub.Clients.Group($"user-{userId}").SendAsync("NotificationSummaryUpdated", new { type = "events", timestamp = DateTime.UtcNow }).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A push is a courtesy; the notification is already saved.
                }
            }
        }
    }

    /// <summary>
    /// Creates the event notifications. Every method is best effort: a notification must never make a purchase, a cancellation
    /// or an edit fail, so problems are swallowed here and the caller's change stands.
    /// </summary>
    public class EventNotifier
    {
        private const int MaxTitle = 200;
        private const int MaxBody = 1000;
        private static readonly TimeSpan UpdateCoalesce = TimeSpan.FromMinutes(30);

        private readonly TAGDBContext _context;
        private readonly NotificationPinger? _pinger;

        public EventNotifier(TAGDBContext context, NotificationPinger? pinger = null)
        {
            _context = context;
            _pinger = pinger;
        }

        private sealed record EventInfo(Event Event, string Title, string? VenueName, string? DirectionsUrl);

        /// <summary>Someone bought tickets for one event date.</summary>
        public Task PurchasedAsync(int userId, int orderId, int eventId, int? occurrenceId, IReadOnlyList<int> ticketIds) =>
            Safe(async () =>
            {
                if (ticketIds.Count == 0)
                {
                    return;
                }

                var where = await LoadAsync(eventId);
                var when = await StartOfAsync(where.Event, occurrenceId);
                var count = ticketIds.Count;
                await SaveAsync(new[]
                {
                    Draft(userId, NotificationKinds.TicketPurchased, where, occurrenceId, ticketIds[0],
                        $"Tickets confirmed: {where.Title}",
                        $"{count} ticket{(count == 1 ? string.Empty : "s")} for {When(when)}{At(where.VenueName)}. Open your ticket to show the QR code at the door.",
                        $"purchased:{orderId}:{eventId}:{occurrenceId ?? 0}", priority: 0, pinnedUntil: null),
                });
            });

        /// <summary>An event was cancelled: everyone holding a valid ticket is told.</summary>
        public Task CancelledEventAsync(int eventId) => Safe(async () =>
        {
            var where = await LoadAsync(eventId);
            var holders = await HoldersAsync(eventId, null, anyDate: true);
            await SaveAsync(holders.Select(h => Draft(h.UserId, NotificationKinds.EventCancelled, where, null, h.FirstTicketId,
                $"Event cancelled: {where.Title}",
                $"{where.Title}{At(where.VenueName)} was cancelled, so your ticket no longer gets you in. Contact the organizer about a refund.",
                $"cancelled:{eventId}:0:{h.UserId}", priority: 1, pinnedUntil: null)));
        });

        /// <summary>One date of a recurring event was cancelled: the people with tickets for that date are told.</summary>
        public Task CancelledDateAsync(int eventId, int occurrenceId) => Safe(async () =>
        {
            var where = await LoadAsync(eventId);
            var when = await StartOfAsync(where.Event, occurrenceId);
            var holders = await HoldersAsync(eventId, occurrenceId, anyDate: false);
            await SaveAsync(holders.Select(h => Draft(h.UserId, NotificationKinds.EventCancelled, where, occurrenceId, h.FirstTicketId,
                $"Date cancelled: {where.Title}",
                $"{where.Title} on {When(when)}{At(where.VenueName)} was cancelled, so your ticket for that date no longer gets you in. Contact the organizer about a refund.",
                $"cancelled:{eventId}:{occurrenceId}:{h.UserId}", priority: 1, pinnedUntil: null)));
        });

        /// <summary>Something that matters changed on a published event (its name, date or time zone). Ticket holders are told once, not once per edit.</summary>
        public Task UpdatedAsync(int eventId, IReadOnlyList<string> changes) => Safe(async () =>
        {
            if (changes.Count == 0)
            {
                return;
            }

            var where = await LoadAsync(eventId);
            var holders = await HoldersAsync(eventId, null, anyDate: true);
            var now = DateTime.UtcNow;
            var body = Trim($"{where.Title}: {string.Join(" and ", changes)} changed. Check the latest details before you go.", MaxBody);
            var title = Trim($"Event updated: {where.Title}", MaxTitle);
            var pinged = new List<int>();
            foreach (var holder in holders)
            {
                // An unread update from the last half hour is refreshed instead of piling up another one.
                var recent = await _context.UserNotifications.FirstOrDefaultAsync(n =>
                    n.UserID == holder.UserId && n.EventID == eventId && n.Kind == NotificationKinds.EventUpdated && n.ReadAt == null && n.CreatedAt > now - UpdateCoalesce);
                if (recent != null)
                {
                    recent.Title = title;
                    recent.Body = body;
                    recent.CreatedAt = now;
                }
                else
                {
                    _context.UserNotifications.Add(Draft(holder.UserId, NotificationKinds.EventUpdated, where, null, holder.FirstTicketId, title, body, null, priority: 0, pinnedUntil: null, trim: false));
                }

                pinged.Add(holder.UserId);
            }

            await _context.SaveChangesAsync();
            await PingAsync(pinged);
        });

        /// <summary>An event went live: the people who run it and its venue are told.</summary>
        public Task PublishedAsync(int eventId, int actingUserId) => Safe(async () =>
        {
            var where = await LoadAsync(eventId);
            var recipients = await ManagersAsync(where.Event);
            recipients.Remove(actingUserId);
            var when = where.Event.StartTime;
            var draft = recipients.Select(userId => Draft(userId, NotificationKinds.EventPublished, where, null, null,
                $"Event published: {where.Title}",
                $"{where.Title} is now public: {When(when)}{At(where.VenueName)}.",
                $"published:{eventId}:{userId}", priority: 0, pinnedUntil: null, url: $"/events/{where.Event.Path}"));
            await SaveAsync(draft);
        });

        /// <summary>The reminder job: creates every reminder that is due now. Returns how many were created.</summary>
        public async Task<int> RunRemindersAsync(DateTime nowUtc)
        {
            var created = 0;
            try
            {
                foreach (var slot in await SlotsAsync(nowUtc))
                {
                    created += await RemindSlotAsync(slot, nowUtc);
                }
            }
            catch (Exception)
            {
                // Try again at the next run.
            }

            return created;
        }

        private sealed record Slot(Event Event, int? OccurrenceId, DateTime StartUtc, DateTime EndUtc, string Title);

        // The dates that start in the next 24 hours. Wall-clock times are pre-filtered loosely (the furthest time zone is 14 hours
        // away), then converted exactly.
        private async Task<List<Slot>> SlotsAsync(DateTime nowUtc)
        {
            var floor = nowUtc.AddHours(-14);
            var ceiling = nowUtc + ReminderPlanner.Horizon + TimeSpan.FromHours(14);
            var slots = new List<Slot>();

            var singles = await _context.Events.AsNoTracking()
                .Where(e => e.StatusID == EventStatus.Published && e.StartTime >= floor && e.StartTime <= ceiling
                            && !_context.EventOccurrences.Any(o => o.EventID == e.EventID))
                .ToListAsync();
            slots.AddRange(singles.Select(e => new Slot(e, null, CheckInWindow.ToUtc(e.StartTime, e.TimeZoneId), CheckInWindow.ToUtc(e.EndTime, e.TimeZoneId), TitleOf(e))));

            var dated = await (from o in _context.EventOccurrences.AsNoTracking()
                               join e in _context.Events.AsNoTracking() on o.EventID equals e.EventID
                               where e.StatusID == EventStatus.Published && o.Status == OccurrenceStatus.Scheduled && o.StartTime >= floor && o.StartTime <= ceiling
                               select new { e, o }).ToListAsync();
            slots.AddRange(dated.Select(x => new Slot(x.e, x.o.EventOccurrenceID, CheckInWindow.ToUtc(x.o.StartTime, x.e.TimeZoneId), CheckInWindow.ToUtc(x.o.EndTime, x.e.TimeZoneId), TitleOf(x.e))));

            return slots.Where(s => s.StartUtc > nowUtc && s.StartUtc <= nowUtc + ReminderPlanner.Horizon).ToList();
        }

        private async Task<int> RemindSlotAsync(Slot slot, DateTime nowUtc)
        {
            var holders = await _context.EventTickets.AsNoTracking()
                .Where(t => t.EventID == slot.Event.EventID && t.OccurrenceID == slot.OccurrenceId && t.Status == EventTicketStatus.Active)
                .GroupBy(t => t.OwnerUserID)
                .Select(g => new { UserId = g.Key, Count = g.Count(), Earliest = g.Min(t => t.CreatedAt), FirstTicketId = g.Min(t => t.EventTicketID) })
                .ToListAsync();

            var due = holders
                .Select(h => (Holder: h, Kind: ReminderPlanner.DueKind(nowUtc, slot.StartUtc, h.Earliest)))
                .Where(x => x.Kind != null)
                .Select(x => (x.Holder, Kind: x.Kind!, Key: $"reminder:{x.Holder.UserId}:{slot.Event.EventID}:{slot.OccurrenceId ?? 0}:{x.Kind}"))
                .ToList();
            if (due.Count == 0)
            {
                return 0;
            }

            var keys = due.Select(d => d.Key).ToList();
            var already = (await _context.UserNotifications.AsNoTracking().Where(n => n.DedupeKey != null && keys.Contains(n.DedupeKey)).Select(n => n.DedupeKey!).ToListAsync()).ToHashSet();
            var fresh = due.Where(d => !already.Contains(d.Key)).ToList();
            if (fresh.Count == 0)
            {
                return 0;
            }

            var where = await LoadAsync(slot.Event.EventID);
            var wall = await StartOfAsync(where.Event, slot.OccurrenceId);
            var untilText = ReminderPlanner.Until(slot.StartUtc - nowUtc);
            var drafts = fresh.Select(d => Draft(d.Holder.UserId, d.Kind, where, slot.OccurrenceId, d.Holder.FirstTicketId,
                $"Starting soon: {slot.Title}",
                $"{slot.Title} starts {untilText} ({When(wall)}){At(where.VenueName)}. You have {d.Holder.Count} ticket{(d.Holder.Count == 1 ? string.Empty : "s")}. Open your ticket for the QR code.",
                d.Key, priority: 1, pinnedUntil: slot.EndUtc));
            return await SaveAsync(drafts);
        }

        // Everyone who runs the event or its venue: the owner side, the venue's owners and every host, as people.
        private async Task<HashSet<int>> ManagersAsync(Event @event)
        {
            var users = new HashSet<int>();
            var venueOwners = await _context.Set<Linker_UserToVenue>().AsNoTracking().Where(l => l.VenueID == @event.VenueID).Select(l => l.UserID).ToListAsync();
            users.UnionWith(venueOwners);
            if (@event.ArtistID is int artistId)
            {
                users.UnionWith(await _context.Set<Linker_UserToArtist>().AsNoTracking().Where(l => l.ArtistID == artistId).Select(l => l.UserID).ToListAsync());
            }

            foreach (var host in await _context.EventHosts.AsNoTracking().Where(h => h.EventID == @event.EventID).ToListAsync())
            {
                switch (host.HostType)
                {
                    case EventHost.UserType:
                        users.Add(host.HostID);
                        break;
                    case EventHost.ArtistType:
                        users.UnionWith(await _context.Set<Linker_UserToArtist>().AsNoTracking().Where(l => l.ArtistID == host.HostID).Select(l => l.UserID).ToListAsync());
                        break;
                    case EventHost.VenueType:
                        users.UnionWith(await _context.Set<Linker_UserToVenue>().AsNoTracking().Where(l => l.VenueID == host.HostID).Select(l => l.UserID).ToListAsync());
                        break;
                }
            }

            return users;
        }

        private sealed record Holder(int UserId, int FirstTicketId);

        private async Task<List<Holder>> HoldersAsync(int eventId, int? occurrenceId, bool anyDate)
        {
            var query = _context.EventTickets.AsNoTracking().Where(t => t.EventID == eventId && t.Status == EventTicketStatus.Active);
            if (!anyDate)
            {
                query = query.Where(t => t.OccurrenceID == occurrenceId);
            }

            return await query.GroupBy(t => t.OwnerUserID).Select(g => new Holder(g.Key, g.Min(t => t.EventTicketID))).ToListAsync();
        }

        private async Task<EventInfo> LoadAsync(int eventId)
        {
            var @event = await _context.Events.AsNoTracking().Include(e => e.Venue).ThenInclude(v => v!.Address).FirstAsync(e => e.EventID == eventId);
            var venue = @event.Venue;
            return new EventInfo(@event, TitleOf(@event), venue?.Name, DirectionsUrl(venue?.Name, venue?.Address));
        }

        private async Task<DateTime> StartOfAsync(Event @event, int? occurrenceId) =>
            occurrenceId.HasValue
                ? (await _context.EventOccurrences.AsNoTracking().Where(o => o.EventOccurrenceID == occurrenceId).Select(o => (DateTime?)o.StartTime).FirstOrDefaultAsync()) ?? @event.StartTime
                : @event.StartTime;

        private static string TitleOf(Event @event) => string.IsNullOrWhiteSpace(@event.Title_Plaintext) ? @event.Title : @event.Title_Plaintext;

        private static string When(DateTime wallClock) => wallClock.ToString("ddd, MMM d 'at' h:mm tt", CultureInfo.InvariantCulture);

        private static string At(string? venueName) => string.IsNullOrWhiteSpace(venueName) ? string.Empty : $" at {venueName}";

        private static string Trim(string value, int max) => value.Length <= max ? value : value[..max];

        /// <summary>A Google Maps search link for the venue, or null when there is no address to search for.</summary>
        public static string? DirectionsUrl(string? venueName, Address? address)
        {
            var parts = new[] { venueName, address?.AddressLine1, address?.City, address?.State, address?.ZipCode }
                .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()).ToList();
            if (address == null || parts.Count < 2)
            {
                return null;
            }

            var url = "https://www.google.com/maps/search/?api=1&query=" + Uri.EscapeDataString(string.Join(", ", parts));
            return url.Length <= 500 ? url : null;
        }

        private static UserNotification Draft(int userId, string kind, EventInfo where, int? occurrenceId, int? ticketId, string title, string body, string? dedupeKey, int priority, DateTime? pinnedUntil, string? url = null, bool trim = true) => new()
        {
            UserID = userId,
            Kind = kind,
            EventID = where.Event.EventID,
            OccurrenceID = occurrenceId,
            EventTicketID = ticketId,
            Title = trim ? Trim(title, MaxTitle) : title,
            Body = trim ? Trim(body, MaxBody) : body,
            Url = url ?? (ticketId.HasValue ? $"/tickets/{ticketId}" : $"/events/{where.Event.Path}"),
            DirectionsUrl = where.DirectionsUrl,
            Priority = priority,
            PinnedUntil = pinnedUntil,
            DedupeKey = dedupeKey,
            CreatedAt = DateTime.UtcNow,
        };

        // Saves the notifications, tolerating a duplicate made at the same moment by another server (the unique key refuses it).
        private async Task<int> SaveAsync(IEnumerable<UserNotification> items)
        {
            var list = items.ToList();

            // Anything already made under the same key is skipped. The unique index is the backstop for two servers at once.
            var keys = list.Where(n => n.DedupeKey != null).Select(n => n.DedupeKey!).ToList();
            if (keys.Count > 0)
            {
                var existing = (await _context.UserNotifications.AsNoTracking().Where(n => n.DedupeKey != null && keys.Contains(n.DedupeKey)).Select(n => n.DedupeKey!).ToListAsync()).ToHashSet();
                list = list.Where(n => n.DedupeKey == null || !existing.Contains(n.DedupeKey)).ToList();
            }

            if (list.Count == 0)
            {
                return 0;
            }

            _context.UserNotifications.AddRange(list);
            var saved = new List<UserNotification>();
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

            await PingAsync(saved.Select(n => n.UserID));
            return saved.Count;
        }

        private Task PingAsync(IEnumerable<int> userIds) => _pinger == null ? Task.CompletedTask : _pinger.PingAsync(userIds);

        private static async Task Safe(Func<Task> work)
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A notification never breaks the change that caused it.
            }
        }
    }
}
