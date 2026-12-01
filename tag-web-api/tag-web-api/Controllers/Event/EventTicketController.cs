// <copyright file="EventTicketController.cs" company="Twisted Artists Guild">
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
    /// The tickets issued for an event. People who can check tickets in (and above) see the list; cancelling a ticket needs
    /// the Admin role or above. The money for a cancelled paid ticket is refunded by hand for now.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("api/event/{eventId:int}/tickets")]
    public class EventTicketController : ControllerBase
    {
        private const int MaxListSize = 500;

        private readonly TAGDBContext _context;

        public EventTicketController(TAGDBContext context)
        {
            _context = context;
        }

        [HttpGet]
        public async Task<IActionResult> GetTickets(int eventId, [FromQuery] int? occurrenceId = null)
        {
            var (_, failure) = await LoadAsync(eventId, EventAction.CheckIn);
            if (failure != null)
            {
                return failure;
            }

            var query = _context.EventTickets.AsNoTracking().Where(t => t.EventID == eventId);
            if (occurrenceId.HasValue)
            {
                query = query.Where(t => t.OccurrenceID == occurrenceId);
            }

            var tickets = await (from t in query
                                 join type in _context.EventTicketTypes on t.EventTicketTypeID equals type.EventTicketTypeID
                                 orderby t.EventTicketID
                                 select new
                                 {
                                     t.EventTicketID,
                                     t.OccurrenceID,
                                     TicketType = type.Name,
                                     t.AttendeeName,
                                     t.TicketCode,
                                     Status = t.Status.ToString(),
                                     t.UnitPriceCents,
                                     t.CreatedAt,
                                 }).Take(MaxListSize).ToListAsync();

            return Ok(new { Total = await query.CountAsync(), Tickets = tickets });
        }

        [HttpPost("{ticketId:int}/cancel")]
        public async Task<IActionResult> CancelTicket(int eventId, int ticketId)
        {
            var (@event, failure) = await LoadAsync(eventId, EventAction.Edit);
            if (failure != null)
            {
                return failure;
            }

            var inventory = new TicketInventory(_context);
            var result = await inventory.RunLockedAsync<(EventTicket? Ticket, IActionResult? Failure)>(new[] { eventId }, async () =>
            {
                var ticket = await _context.EventTickets.FirstOrDefaultAsync(t => t.EventTicketID == ticketId && t.EventID == eventId);
                if (ticket == null)
                {
                    return (null, NotFound());
                }

                if (ticket.Status != EventTicketStatus.Active)
                {
                    return (null, Conflict(new { message = ticket.Status == EventTicketStatus.Used ? "This ticket has already been used." : "This ticket was already cancelled." }));
                }

                var paid = ticket.UnitPriceCents > 0;
                ticket.Status = paid ? EventTicketStatus.Refunded : EventTicketStatus.Cancelled;
                await inventory.GiveBackAsync(ticket);

                if (ticket.OrderItemID.HasValue)
                {
                    var transaction = await _context.EventTicketTransactions.FirstOrDefaultAsync(t => t.OrderItemID == ticket.OrderItemID);
                    if (transaction != null)
                    {
                        transaction.RefundedQuantity += 1;
                        transaction.RefundedCents += ticket.UnitPriceCents;
                    }
                }

                await _context.SaveChangesAsync();
                return (ticket, null);
            });

            if (result.Failure != null)
            {
                return result.Failure;
            }

            var cancelled = result.Ticket!;
            await WriteAuditAsync("Ticket cancelled", $"eventId={eventId};ticketId={ticketId};status={cancelled.Status}");
            return Ok(new { cancelled.EventTicketID, Status = cancelled.Status.ToString(), RefundDueCents = cancelled.UnitPriceCents });
        }

        private async Task<(Event? Event, IActionResult? Failure)> LoadAsync(int eventId, EventAction action)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return (null, Unauthorized());
            }

            var @event = await _context.Events.AsNoTracking().FirstOrDefaultAsync(e => e.EventID == eventId);
            if (@event == null)
            {
                return (null, NotFound());
            }

            var role = await EventAccess.GetRoleAsync(_context, @event, userId.Value);
            if (!EventAccess.Allows(role, EventAction.View))
            {
                return (null, NotFound());
            }

            if (!EventAccess.Allows(role, action))
            {
                return (null, StatusCode(StatusCodes.Status403Forbidden, new { message = "You are not allowed to do that for this event's tickets." }));
            }

            return (@event, null);
        }

        private async Task WriteAuditAsync(string shortText, string loggedData)
        {
            var userId = VenueAccess.GetUserId(User);
            try
            {
                _context.Set<Log>().Add(new Log
                {
                    ShortText = shortText,
                    Tags = "scope=audit;entity=event;event=tickets;operation=ticket-cancel;result=success;channel=db",
                    Critical = false,
                    LoggedData = $"{loggedData};actingUserId={userId}",
                    UserID = userId,
                    LogTimestamp = DateTime.UtcNow,
                });
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // The change itself is already saved; a missing audit row must not turn it into an error.
            }
        }
    }
}
