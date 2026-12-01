// <copyright file="MyTicketsController.cs" company="Twisted Artists Guild">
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
    /// "My tickets": the tickets the signed-in user holds, and the signed QR payload for each. The user always comes from the
    /// token, and another person's ticket is reported as not found so nobody can find out which tickets exist.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("api/tickets")]
    public class MyTicketsController : ControllerBase
    {
        private const int MaxListSize = 200;

        private readonly TAGDBContext _context;
        private readonly TicketQrSigner _signer;

        public MyTicketsController(TAGDBContext context, TicketQrSigner signer)
        {
            _context = context;
            _signer = signer;
        }

        [HttpGet("mine")]
        public async Task<IActionResult> GetMine([FromQuery] int? orderId = null)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            var query = Rows(userId.Value);
            if (orderId.HasValue)
            {
                query = query.Where(r => _context.OrderItems.Any(i => i.Id == r.Ticket.OrderItemID && i.OrderId == orderId.Value));
            }

            var rows = await query.OrderByDescending(r => r.Ticket.EventTicketID).Take(MaxListSize).ToListAsync();
            return Ok(new { QrAvailable = _signer.IsConfigured, Tickets = rows.Select(r => Map(r, includePayload: false)) });
        }

        [HttpGet("mine/{ticketId:int}")]
        public async Task<IActionResult> GetOne(int ticketId)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            var row = await Rows(userId.Value).FirstOrDefaultAsync(r => r.Ticket.EventTicketID == ticketId);
            return row == null ? NotFound() : Ok(Map(row, includePayload: true));
        }

        private IQueryable<TicketRow> Rows(int userId) =>
            from t in _context.EventTickets.AsNoTracking()
            where t.OwnerUserID == userId
            join e in _context.Events on t.EventID equals e.EventID
            join type in _context.EventTicketTypes on t.EventTicketTypeID equals type.EventTicketTypeID
            join occ in _context.EventOccurrences on t.OccurrenceID equals occ.EventOccurrenceID into occurrences
            from o in occurrences.DefaultIfEmpty()
            select new TicketRow
            {
                Ticket = t,
                EventId = e.EventID,
                Title = e.Title_Plaintext ?? e.Title,
                Path = e.Path,
                VenueName = e.Venue.Name,
                TimeZoneId = e.TimeZoneId,
                ImageUrl = e.ProfilePic != null ? e.ProfilePic.NormalizedURL : (e.LogoPic != null ? e.LogoPic.NormalizedURL : (e.CoverPic != null ? e.CoverPic.NormalizedURL : null)),
                TypeName = type.Name,
                StartTime = o != null ? o.StartTime : e.StartTime,
                EndTime = o != null ? o.EndTime : e.EndTime,
            };

        private object Map(TicketRow r, bool includePayload)
        {
            var t = r.Ticket;
            return new
            {
                t.EventTicketID,
                t.TicketIdentifier,
                Status = t.Status.ToString(),
                TicketType = r.TypeName,
                t.UnitPriceCents,
                t.AttendeeName,
                t.OccurrenceID,
                t.CreatedAt,
                Event = new { EventId = r.EventId, r.Title, r.Path, r.VenueName, r.ImageUrl, r.StartTime, r.EndTime, r.TimeZoneId },
                QrPayload = includePayload && t.Status == EventTicketStatus.Active && t.TicketIdentifier != null
                    ? _signer.Sign(r.EventId, t.TicketIdentifier)
                    : null,
                QrAvailable = _signer.IsConfigured,
            };
        }

        private sealed class TicketRow
        {
            public EventTicket Ticket { get; set; } = null!;

            public int EventId { get; set; }

            public string Title { get; set; } = string.Empty;

            public string Path { get; set; } = string.Empty;

            public string? VenueName { get; set; }

            public string? TimeZoneId { get; set; }

            public string? ImageUrl { get; set; }

            public string TypeName { get; set; } = string.Empty;

            public DateTime StartTime { get; set; }

            public DateTime EndTime { get; set; }
        }
    }
}
