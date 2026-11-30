// <copyright file="TicketInventory.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Controllers
{
    using Microsoft.EntityFrameworkCore;
    using TAGWEBAPI.Data;
    using TAGWEBAPI.Models;

    /// <summary>One line of a ticket order: a ticket type, the date for a recurring event, and how many.</summary>
    public readonly record struct TicketLine(int TicketTypeId, int? OccurrenceId, int Quantity);

    /// <summary>Why a ticket action can't go ahead, with the HTTP status to answer with.</summary>
    public sealed record TicketProblem(int Status, string Message);

    /// <summary>A ticket line together with the records it refers to.</summary>
    public sealed record TicketLineContext(TicketLine Line, EventTicketType Type, Event Event, EventOccurrence? Occurrence);

    /// <summary>What may be bought: the rules every ticket line must pass before it goes in a cart or is sold.</summary>
    public static class TicketRules
    {
        // Event times are wall-clock, so allow for the furthest time zone before calling an event over.
        private static readonly TimeSpan EndedSlack = TimeSpan.FromHours(14);

        public static async Task<(TicketLineContext? Context, TicketProblem? Problem)> CheckLineAsync(TAGDBContext context, TicketLine line, DateTime now)
        {
            if (line.Quantity < 1)
            {
                return (null, new TicketProblem(400, "Choose at least one ticket."));
            }

            var type = await context.EventTicketTypes.FirstOrDefaultAsync(t => t.EventTicketTypeID == line.TicketTypeId);
            if (type == null)
            {
                return (null, new TicketProblem(404, "That ticket type does not exist."));
            }

            var @event = await context.Events.Include(e => e.Venue).FirstOrDefaultAsync(e => e.EventID == type.EventID);
            if (@event == null
                || @event.StatusID != EventStatus.Published
                || @event.Venue == null || !@event.Venue.IsPublished || @event.Venue.IsModerationBlocked
                || type.Visibility != TicketVisibility.Public)
            {
                return (null, new TicketProblem(404, "That ticket type does not exist."));
            }

            if (!TicketCapacity.IsOnSale(type, @event, now))
            {
                return (null, new TicketProblem(409, $"{type.Name} is not on sale right now."));
            }

            if (line.Quantity > type.MaxPerOrder)
            {
                return (null, new TicketProblem(400, $"You can buy at most {type.MaxPerOrder} {type.Name} tickets in one order."));
            }

            var dated = @event.RecurrenceRule != null || await context.EventOccurrences.AnyAsync(o => o.EventID == @event.EventID);
            EventOccurrence? occurrence = null;
            if (dated)
            {
                if (line.OccurrenceId == null)
                {
                    return (null, new TicketProblem(400, "Choose a date."));
                }

                occurrence = await context.EventOccurrences.FirstOrDefaultAsync(o => o.EventOccurrenceID == line.OccurrenceId && o.EventID == @event.EventID);
                if (occurrence == null)
                {
                    return (null, new TicketProblem(404, "That date does not exist."));
                }

                if (occurrence.Status == OccurrenceStatus.Cancelled)
                {
                    return (null, new TicketProblem(409, "That date was cancelled."));
                }

                if (occurrence.EndTime < now - EndedSlack)
                {
                    return (null, new TicketProblem(409, "That date has already happened."));
                }
            }
            else
            {
                if (line.OccurrenceId != null)
                {
                    return (null, new TicketProblem(400, "This event has no dates to choose from."));
                }

                if (@event.EndTime < now - EndedSlack)
                {
                    return (null, new TicketProblem(409, "This event has already happened."));
                }
            }

            return (new TicketLineContext(line, type, @event, occurrence), null);
        }
    }

    /// <summary>
    /// Counts sold and held tickets per ticket type and date, and never lets them pass the limit. All changes for an event
    /// run under a per-event database lock, so two buyers can't both take the last ticket. A hold keeps tickets for a buyer
    /// while they check out (15 minutes) and is given back when it expires.
    /// </summary>
    public class TicketInventory
    {
        public static readonly TimeSpan HoldDuration = TimeSpan.FromMinutes(15);

        private readonly TAGDBContext _context;

        public TicketInventory(TAGDBContext context)
        {
            _context = context;
        }

        /// <summary>Runs the work with the events locked (on PostgreSQL), in one transaction.</summary>
        public async Task<T> RunLockedAsync<T>(IEnumerable<int> eventIds, Func<Task<T>> work)
        {
            if (!_context.Database.IsRelational())
            {
                return await work().ConfigureAwait(false);
            }

            await using var transaction = await _context.Database.BeginTransactionAsync().ConfigureAwait(false);
            foreach (var id in eventIds.Distinct().OrderBy(i => i))
            {
                var key = 424_000_000_000L + id;
                await _context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})").ConfigureAwait(false);
            }

            var result = await work().ConfigureAwait(false);
            await transaction.CommitAsync().ConfigureAwait(false);
            return result;
        }

        /// <summary>The events to lock for a buyer's order: the ones in the lines and the ones they already hold tickets for.</summary>
        public async Task<List<int>> EventIdsToLockAsync(int userId, IEnumerable<TicketLineContext> lines) =>
            lines.Select(l => l.Event.EventID).Concat(await HeldEventIdsAsync(userId).ConfigureAwait(false)).Distinct().ToList();

        /// <summary>Reserves the tickets for the buyer for 15 minutes, replacing any hold they had.</summary>
        public async Task<(DateTime? ExpiresAt, TicketProblem? Problem)> ReserveAsync(int userId, IReadOnlyList<TicketLineContext> lines, DateTime now)
        {
            var eventIds = await EventIdsToLockAsync(userId, lines).ConfigureAwait(false);
            return await RunLockedAsync(eventIds, async () =>
            {
                await ReleaseExpiredAsync(now, eventIds).ConfigureAwait(false);
                await ReleaseUserHoldsAsync(userId, now, consumed: false).ConfigureAwait(false);

                var expires = now + HoldDuration;
                foreach (var line in lines)
                {
                    var problem = await TakeAsync(line, sell: false).ConfigureAwait(false);
                    if (problem != null)
                    {
                        _context.ChangeTracker.Clear();
                        return (null, problem);
                    }

                    _context.EventTicketHolds.Add(new EventTicketHold
                    {
                        UserID = userId,
                        EventTicketTypeID = line.Type.EventTicketTypeID,
                        OccurrenceID = line.Occurrence?.EventOccurrenceID,
                        Quantity = line.Line.Quantity,
                        ExpiresAt = expires,
                        CreatedAt = now,
                    });
                }

                await _context.SaveChangesAsync().ConfigureAwait(false);
                return ((DateTime?)expires, (TicketProblem?)null);
            }).ConfigureAwait(false);
        }

        /// <summary>Gives back the buyer's holds, for example when they leave checkout.</summary>
        public async Task ReleaseHoldsAsync(int userId, DateTime now)
        {
            var eventIds = await HeldEventIdsAsync(userId).ConfigureAwait(false);
            await RunLockedAsync(eventIds, async () =>
            {
                await ReleaseUserHoldsAsync(userId, now, consumed: false).ConfigureAwait(false);
                await _context.SaveChangesAsync().ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Turns the buyer's holds into sold tickets. Call inside RunLockedAsync (locking EventIdsToLockAsync), then save. Any
        /// hold is dropped first and the tickets are checked again, so an expired hold still works while tickets remain.
        /// </summary>
        public async Task<TicketProblem?> SellAsync(int userId, IReadOnlyList<TicketLineContext> lines, IReadOnlyCollection<int> lockedEventIds, DateTime now)
        {
            await ReleaseExpiredAsync(now, lockedEventIds).ConfigureAwait(false);
            await ReleaseUserHoldsAsync(userId, now, consumed: true).ConfigureAwait(false);
            foreach (var line in lines)
            {
                var problem = await TakeAsync(line, sell: true).ConfigureAwait(false);
                if (problem != null)
                {
                    return problem;
                }
            }

            return null;
        }

        /// <summary>Puts one sold ticket back on sale. Call inside RunLockedAsync, then save.</summary>
        public async Task GiveBackAsync(EventTicket ticket)
        {
            var inventory = await FindInventoryAsync(ticket.EventTicketTypeID, ticket.OccurrenceID).ConfigureAwait(false);
            if (inventory != null)
            {
                inventory.Sold = Math.Max(inventory.Sold - 1, 0);
            }

            var type = await _context.EventTicketTypes.FirstOrDefaultAsync(t => t.EventTicketTypeID == ticket.EventTicketTypeID).ConfigureAwait(false);
            if (type != null)
            {
                type.Sold = Math.Max(type.Sold - 1, 0);
            }
        }

        // Adds the line to Held or Sold if the tier and the date still have room.
        private async Task<TicketProblem?> TakeAsync(TicketLineContext line, bool sell)
        {
            var quantity = line.Line.Quantity;
            var capacity = line.Event.MaxOccupancy;
            var inventory = await GetOrCreateInventoryAsync(line.Type.EventTicketTypeID, line.Occurrence?.EventOccurrenceID).ConfigureAwait(false);

            var allocation = TicketCapacity.Allocation(line.Type, capacity);
            var free = allocation - inventory.Sold - inventory.Held;
            if (quantity > free)
            {
                return new TicketProblem(409, free <= 0 ? $"{line.Type.Name} is sold out." : $"Only {free} {line.Type.Name} tickets are left.");
            }

            // A date can have a smaller capacity than the event, shared by all of its ticket types.
            var dateCapacity = line.Occurrence?.CapacityOverride ?? (capacity > 0 ? capacity : (int?)null);
            if (dateCapacity.HasValue)
            {
                var total = await DateTotalAsync(line.Event.EventID, line.Occurrence?.EventOccurrenceID).ConfigureAwait(false);
                if (total + quantity > dateCapacity.Value)
                {
                    var left = Math.Max(dateCapacity.Value - total, 0);
                    return new TicketProblem(409, left == 0 ? "This date is sold out." : $"Only {left} tickets are left for this date.");
                }
            }

            if (sell)
            {
                inventory.Sold += quantity;
                line.Type.Sold += quantity;
            }
            else
            {
                inventory.Held += quantity;
            }

            return null;
        }

        private async Task<int> DateTotalAsync(int eventId, int? occurrenceId)
        {
            var typeIds = await _context.EventTicketTypes.Where(t => t.EventID == eventId).Select(t => t.EventTicketTypeID).ToListAsync().ConfigureAwait(false);
            var rows = await _context.EventTicketInventory.Where(i => typeIds.Contains(i.EventTicketTypeID) && i.OccurrenceID == occurrenceId).ToListAsync().ConfigureAwait(false);
            var pending = _context.EventTicketInventory.Local
                .Where(i => i.EventTicketInventoryID == 0 && typeIds.Contains(i.EventTicketTypeID) && i.OccurrenceID == occurrenceId && !rows.Contains(i));
            return rows.Concat(pending).Sum(i => i.Sold + i.Held);
        }

        private async Task<EventTicketInventory?> FindInventoryAsync(int typeId, int? occurrenceId)
        {
            var local = _context.EventTicketInventory.Local.FirstOrDefault(i => i.EventTicketTypeID == typeId && i.OccurrenceID == occurrenceId);
            return local ?? await _context.EventTicketInventory.FirstOrDefaultAsync(i => i.EventTicketTypeID == typeId && i.OccurrenceID == occurrenceId).ConfigureAwait(false);
        }

        private async Task<EventTicketInventory> GetOrCreateInventoryAsync(int typeId, int? occurrenceId)
        {
            var found = await FindInventoryAsync(typeId, occurrenceId).ConfigureAwait(false);
            if (found != null)
            {
                return found;
            }

            var created = new EventTicketInventory { EventTicketTypeID = typeId, OccurrenceID = occurrenceId };
            _context.EventTicketInventory.Add(created);
            return created;
        }

        private async Task ReleaseExpiredAsync(DateTime now, IReadOnlyCollection<int> eventIds)
        {
            // Only holds of events this request has locked, so no other buyer's count is changed without its lock.
            var expired = await (from h in _context.EventTicketHolds
                                 join t in _context.EventTicketTypes on h.EventTicketTypeID equals t.EventTicketTypeID
                                 where h.ReleasedAt == null && h.ConsumedAt == null && h.ExpiresAt < now && eventIds.Contains(t.EventID)
                                 select h).ToListAsync().ConfigureAwait(false);
            foreach (var hold in expired)
            {
                await GiveBackHoldAsync(hold, now, consumed: false).ConfigureAwait(false);
            }
        }

        private async Task ReleaseUserHoldsAsync(int userId, DateTime now, bool consumed)
        {
            var holds = await _context.EventTicketHolds
                .Where(h => h.UserID == userId && h.ReleasedAt == null && h.ConsumedAt == null)
                .ToListAsync().ConfigureAwait(false);
            foreach (var hold in holds)
            {
                await GiveBackHoldAsync(hold, now, consumed).ConfigureAwait(false);
            }
        }

        private async Task GiveBackHoldAsync(EventTicketHold hold, DateTime now, bool consumed)
        {
            var inventory = await FindInventoryAsync(hold.EventTicketTypeID, hold.OccurrenceID).ConfigureAwait(false);
            if (inventory != null)
            {
                inventory.Held = Math.Max(inventory.Held - hold.Quantity, 0);
            }

            if (consumed)
            {
                hold.ConsumedAt = now;
            }
            else
            {
                hold.ReleasedAt = now;
            }
        }

        private async Task<List<int>> HeldEventIdsAsync(int userId) =>
            await (from h in _context.EventTicketHolds
                   join t in _context.EventTicketTypes on h.EventTicketTypeID equals t.EventTicketTypeID
                   where h.UserID == userId && h.ReleasedAt == null && h.ConsumedAt == null
                   select t.EventID).Distinct().ToListAsync().ConfigureAwait(false);
    }
}
