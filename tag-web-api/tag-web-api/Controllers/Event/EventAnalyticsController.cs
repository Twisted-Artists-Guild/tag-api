// <copyright file="EventAnalyticsController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers
{
    /// <summary>Attendance and sales numbers for one event, for the people who run it (Admin role and above). Revenue is private to them.</summary>
    [ApiController]
    [Authorize]
    [Route("api/event/{eventId:int}/analytics")]
    public class EventAnalyticsController : ControllerBase
    {
        private readonly TAGDBContext _context;
        private readonly TimeProvider _time;

        public EventAnalyticsController(TAGDBContext context, TimeProvider? time = null)
        {
            _context = context;
            _time = time ?? TimeProvider.System;
        }

        [HttpGet]
        public async Task<IActionResult> Get(int eventId, [FromQuery] int? occurrenceId = null, CancellationToken cancellationToken = default)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null) return Unauthorized();

            var @event = await _context.Events.AsNoTracking().FirstOrDefaultAsync(e => e.EventID == eventId, cancellationToken);
            if (@event == null) return NotFound();
            var role = await EventAccess.GetRoleAsync(_context, @event, userId.Value);
            if (!EventAccess.Allows(role, EventAction.View)) return NotFound();
            if (!EventAccess.Allows(role, EventAction.Edit))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "You are not allowed to see the numbers for this event." });
            }

            var occurrences = await _context.EventOccurrences.AsNoTracking()
                .Where(o => o.EventID == eventId && o.Status == OccurrenceStatus.Scheduled).ToListAsync(cancellationToken);
            if (occurrenceId.HasValue && !occurrences.Any(o => o.EventOccurrenceID == occurrenceId))
            {
                return NotFound();
            }

            var now = _time.GetUtcNow().UtcDateTime;
            var tickets = await _context.EventTickets.AsNoTracking()
                .Where(t => t.EventID == eventId && (occurrenceId == null || t.OccurrenceID == occurrenceId)).ToListAsync(cancellationToken);
            var live = tickets.Where(t => t.Status == EventTicketStatus.Active || t.Status == EventTicketStatus.Used).ToList();
            var types = await _context.EventTicketTypes.AsNoTracking().Where(t => t.EventID == eventId).OrderBy(t => t.SortOrder).ToListAsync(cancellationToken);
            var checkIns = await _context.EventCheckIns.AsNoTracking()
                .Where(c => c.EventID == eventId && (occurrenceId == null || c.OccurrenceID == occurrenceId)).ToListAsync(cancellationToken);
            var transactions = await _context.EventTicketTransactions.AsNoTracking()
                .Where(t => t.EventID == eventId && (occurrenceId == null || t.OccurrenceID == occurrenceId)).ToListAsync(cancellationToken);

            // Each date: its capacity (the date's override, else the event's) and when it ends, as an instant.
            var dates = occurrences.Count > 0
                ? occurrences.Where(o => occurrenceId == null || o.EventOccurrenceID == occurrenceId)
                    .Select(o => (Id: (int?)o.EventOccurrenceID, Capacity: o.CapacityOverride ?? @event.MaxOccupancy, EndUtc: CheckInWindow.ToUtc(o.EndTime, @event.TimeZoneId))).ToList()
                : new List<(int? Id, int Capacity, DateTime EndUtc)> { (null, @event.MaxOccupancy, CheckInWindow.ToUtc(@event.EndTime, @event.TimeZoneId)) };
            var capacity = dates.All(d => d.Capacity > 0) ? dates.Sum(d => d.Capacity) : (int?)null;
            var endByDate = dates.ToDictionary(d => d.Id ?? 0, d => d.EndUtc);

            var sold = live.Count;
            var redeemed = live.Count(t => t.Status == EventTicketStatus.Used);
            var ended = live.Where(t => endByDate.TryGetValue(t.OccurrenceID ?? 0, out var end) && end <= now).ToList();
            var noShows = ended.Count(t => t.Status == EventTicketStatus.Active);

            var buyers = live.Select(t => t.OwnerUserID).Distinct().ToList();
            var repeat = await _context.EventTickets.AsNoTracking()
                .Where(t => t.EventID != eventId && t.Status == EventTicketStatus.Used && buyers.Contains(t.OwnerUserID))
                .Select(t => t.OwnerUserID).Distinct().CountAsync(cancellationToken);

            return Ok(new
            {
                eventID = eventId,
                occurrenceID = occurrenceId,
                capacity,
                sold,
                remaining = capacity.HasValue ? Math.Max(capacity.Value - sold, 0) : (int?)null,
                redeemed,
                attendanceRate = Rate(redeemed, sold),
                noShows,
                noShowRate = Rate(noShows, ended.Count),
                refunded = tickets.Count(t => t.Status == EventTicketStatus.Refunded),
                cancelled = tickets.Count(t => t.Status == EventTicketStatus.Cancelled),
                repeatAttendees = repeat,
                revenue = new
                {
                    grossCents = live.Sum(t => (long)t.UnitPriceCents),
                    platformFeeCents = transactions.Sum(t => (long)t.PlatformFeeCents),
                    processorFeeCents = transactions.Sum(t => (long)t.ProcessorFeeCents),
                    netCents = transactions.Sum(t => (long)t.NetCents),
                    refundedCents = transactions.Sum(t => (long)t.RefundedCents),
                },
                byTier = types.Select(type =>
                {
                    var mine = live.Where(t => t.EventTicketTypeID == type.EventTicketTypeID).ToList();
                    return new
                    {
                        eventTicketTypeID = type.EventTicketTypeID,
                        name = type.Name,
                        priceCents = type.PriceCents,
                        sold = mine.Count,
                        redeemed = mine.Count(t => t.Status == EventTicketStatus.Used),
                        grossCents = mine.Sum(t => (long)t.UnitPriceCents),
                    };
                }),
                salesOverTime = live.GroupBy(t => t.CreatedAt.Date).OrderBy(g => g.Key)
                    .Select(g => new { date = g.Key.ToString("yyyy-MM-dd"), tickets = g.Count(), grossCents = g.Sum(t => (long)t.UnitPriceCents) }),
                checkInActivity = checkIns.GroupBy(c => new DateTime(c.ScannedAt.Year, c.ScannedAt.Month, c.ScannedAt.Day, c.ScannedAt.Hour, 0, 0, DateTimeKind.Utc))
                    .OrderBy(g => g.Key).Select(g => new { hourUtc = g.Key, checkIns = g.Count() }),
                byDate = dates.Select(d => new
                {
                    occurrenceID = d.Id,
                    capacity = d.Capacity > 0 ? d.Capacity : (int?)null,
                    sold = live.Count(t => t.OccurrenceID == d.Id),
                    redeemed = live.Count(t => t.OccurrenceID == d.Id && t.Status == EventTicketStatus.Used),
                }),
            });
        }

        private static double? Rate(int part, int whole) => whole == 0 ? null : Math.Round((double)part / whole, 4);
    }
}
