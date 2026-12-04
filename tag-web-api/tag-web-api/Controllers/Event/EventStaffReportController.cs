// <copyright file="EventStaffReportController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers
{
    /// <summary>Platform-wide event activity, ticket sales, attendance and fees, for staff only.</summary>
    [ApiController]
    [Authorize]
    [Route("api/staff/event-report")]
    public class EventStaffReportController : ControllerBase
    {
        public const int MaxRangeDays = 366;
        public const int TopCount = 10;

        private readonly TAGDBContext _context;
        private readonly TimeProvider _time;

        public EventStaffReportController(TAGDBContext context, TimeProvider? time = null)
        {
            _context = context;
            _time = time ?? TimeProvider.System;
        }

        [HttpGet]
        public async Task<IActionResult> Get([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null, CancellationToken cancellationToken = default)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null) return Unauthorized();
            if (!await VenueAccess.IsStaffAsync(_context, userId.Value)) return Forbid();

            var end = to?.ToUniversalTime() ?? _time.GetUtcNow().UtcDateTime;
            var start = from?.ToUniversalTime() ?? end.AddDays(-30);
            if (end <= start) return BadRequest("The end of the range must be after its start.");
            if ((end - start).TotalDays > MaxRangeDays) return BadRequest($"The range can be at most {MaxRangeDays} days.");

            var statusCounts = await _context.Events.AsNoTracking().GroupBy(e => e.StatusID)
                .Select(g => new { status = g.Key.ToString(), count = g.Count() }).ToListAsync(cancellationToken);
            var eventsInRange = await _context.Events.AsNoTracking()
                .CountAsync(e => e.StatusID == EventStatus.Published && e.StartTime >= start && e.StartTime < end, cancellationToken);

            var tickets = await _context.EventTickets.AsNoTracking().Where(t => t.CreatedAt >= start && t.CreatedAt < end).ToListAsync(cancellationToken);
            var transactions = await _context.EventTicketTransactions.AsNoTracking().Where(t => t.CreatedAt >= start && t.CreatedAt < end).ToListAsync(cancellationToken);
            var checkIns = await _context.EventCheckIns.AsNoTracking().CountAsync(c => c.ScannedAt >= start && c.ScannedAt < end, cancellationToken);

            var live = tickets.Where(t => t.Status == EventTicketStatus.Active || t.Status == EventTicketStatus.Used).ToList();
            var ticketsGross = tickets.Sum(t => (long)t.UnitPriceCents);
            var transactionsGross = transactions.Sum(t => (long)t.GrossCents);

            var titles = await _context.Events.AsNoTracking()
                .Where(e => transactions.Select(t => t.EventID).Contains(e.EventID) || live.Select(t => t.EventID).Contains(e.EventID))
                .Select(e => new { e.EventID, e.Title_Plaintext }).ToDictionaryAsync(e => e.EventID, e => e.Title_Plaintext, cancellationToken);
            var top = live.GroupBy(t => t.EventID)
                .Select(g => new
                {
                    eventID = g.Key,
                    title = titles.GetValueOrDefault(g.Key),
                    tickets = g.Count(),
                    grossCents = g.Sum(t => (long)t.UnitPriceCents),
                    platformFeeCents = transactions.Where(x => x.EventID == g.Key).Sum(x => (long)x.PlatformFeeCents),
                })
                .OrderByDescending(x => x.tickets).ThenBy(x => x.eventID).Take(TopCount).ToList();

            return Ok(new
            {
                from = start,
                to = end,
                events = new { byStatus = statusCounts, publishedStartingInRange = eventsInRange },
                tickets = new
                {
                    issued = tickets.Count,
                    active = tickets.Count(t => t.Status == EventTicketStatus.Active),
                    used = tickets.Count(t => t.Status == EventTicketStatus.Used),
                    refunded = tickets.Count(t => t.Status == EventTicketStatus.Refunded),
                    cancelled = tickets.Count(t => t.Status == EventTicketStatus.Cancelled),
                    free = live.Count(t => t.UnitPriceCents == 0),
                    paid = live.Count(t => t.UnitPriceCents > 0),
                },
                checkIns,
                revenue = new
                {
                    grossCents = transactionsGross,
                    platformFeeCents = transactions.Sum(t => (long)t.PlatformFeeCents),
                    processorFeeCents = transactions.Sum(t => (long)t.ProcessorFeeCents),
                    netToOrganizersCents = transactions.Sum(t => (long)t.NetCents),
                    refundedCents = transactions.Sum(t => (long)t.RefundedCents),
                },
                reconciliation = new
                {
                    ticketCount = tickets.Count,
                    transactionQuantity = transactions.Sum(t => (long)t.Quantity),
                    ticketsGrossCents = ticketsGross,
                    transactionsGrossCents = transactionsGross,
                    differenceCents = ticketsGross - transactionsGross,
                    balanced = ticketsGross == transactionsGross && tickets.Count == transactions.Sum(t => (long)t.Quantity),
                },
                topEvents = top,
            });
        }
    }
}
