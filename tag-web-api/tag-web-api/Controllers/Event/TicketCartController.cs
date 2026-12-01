// <copyright file="TicketCartController.cs" company="Twisted Artists Guild">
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
    /// The ticket lines of the signed-in buyer's cart. The buyer always comes from the token. Only free tickets can be added
    /// for now (a paid order needs a verified payment, which comes with the secure checkout story), and a cart holds either
    /// tickets or merchandise, not both.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("api/cart")]
    public class TicketCartController : ControllerBase
    {
        private const int MaxTicketLines = 20;

        private readonly TAGDBContext _context;

        public TicketCartController(TAGDBContext context)
        {
            _context = context;
        }

        [HttpGet("tickets")]
        public async Task<IActionResult> GetTickets()
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            var now = DateTime.UtcNow;
            var items = await _context.CartItems.AsNoTracking()
                .Where(i => i.Cart!.UserId == userId && i.EventTicketTypeId != null)
                .OrderBy(i => i.Id)
                .ToListAsync();

            var lines = new List<object>();
            foreach (var item in items)
            {
                var line = new TicketLine(item.EventTicketTypeId!.Value, item.OccurrenceId, item.Quantity);
                var (context, problem) = await TicketRules.CheckLineAsync(_context, line, now);
                var type = await _context.EventTicketTypes.AsNoTracking().FirstOrDefaultAsync(t => t.EventTicketTypeID == line.TicketTypeId);
                var @event = type == null ? null : await _context.Events.AsNoTracking().Include(e => e.Venue).FirstOrDefaultAsync(e => e.EventID == type.EventID);
                var occurrence = item.OccurrenceId.HasValue ? await _context.EventOccurrences.AsNoTracking().FirstOrDefaultAsync(o => o.EventOccurrenceID == item.OccurrenceId) : null;
                lines.Add(new
                {
                    EventTicketTypeId = line.TicketTypeId,
                    OccurrenceId = line.OccurrenceId,
                    line.Quantity,
                    TicketName = type?.Name,
                    PriceCents = type?.PriceCents ?? 0,
                    EventId = @event?.EventID,
                    EventTitle = @event == null ? null : (string.IsNullOrWhiteSpace(@event.Title_Plaintext) ? @event.Title : @event.Title_Plaintext),
                    EventPath = @event?.Path,
                    VenueName = @event?.Venue?.Name,
                    StartTime = occurrence?.StartTime ?? @event?.StartTime,
                    Valid = context != null,
                    Problem = problem?.Message,
                });
            }

            var hold = await _context.EventTicketHolds.AsNoTracking()
                .Where(h => h.UserID == userId && h.ReleasedAt == null && h.ConsumedAt == null && h.ExpiresAt > now)
                .OrderByDescending(h => h.ExpiresAt)
                .Select(h => (DateTime?)h.ExpiresAt)
                .FirstOrDefaultAsync();
            return Ok(new { Lines = lines, HoldExpiresAt = hold });
        }

        [HttpPost("tickets/add")]
        public async Task<IActionResult> AddTicket([FromBody] TicketCartRequest request)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            if (request == null || request.EventTicketTypeId <= 0)
            {
                return BadRequest(new { message = "Choose a ticket type." });
            }

            var cart = await _context.Carts.Include(c => c.Items).FirstOrDefaultAsync(c => c.UserId == userId);
            if (cart != null && cart.Items.Any(i => i.ListingId.HasValue))
            {
                return Conflict(new { message = "Your cart has other items. Check out or empty it before adding tickets." });
            }

            var existing = cart?.Items.FirstOrDefault(i => i.EventTicketTypeId == request.EventTicketTypeId && i.OccurrenceId == request.OccurrenceId);
            var wanted = (existing?.Quantity ?? 0) + request.Quantity;
            var failure = await CheckAsync(new TicketLine(request.EventTicketTypeId, request.OccurrenceId, wanted), request.Quantity);
            if (failure != null)
            {
                return StatusCode(failure.Status, new { message = failure.Message });
            }

            if (cart == null)
            {
                cart = new Cart { UserId = userId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                _context.Carts.Add(cart);
                await _context.SaveChangesAsync();
            }

            if (existing != null)
            {
                existing.Quantity = wanted;
            }
            else if (cart.Items.Count(i => i.EventTicketTypeId.HasValue) >= MaxTicketLines)
            {
                return BadRequest(new { message = $"A cart can hold at most {MaxTicketLines} different tickets." });
            }
            else
            {
                _context.CartItems.Add(new CartItem { CartId = cart.Id, EventTicketTypeId = request.EventTicketTypeId, OccurrenceId = request.OccurrenceId, Quantity = request.Quantity });
            }

            cart.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            return Ok();
        }

        [HttpPut("tickets/update")]
        public async Task<IActionResult> UpdateTicket([FromBody] TicketCartRequest request)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            var cart = await _context.Carts.Include(c => c.Items).FirstOrDefaultAsync(c => c.UserId == userId);
            var item = cart?.Items.FirstOrDefault(i => request != null && i.EventTicketTypeId == request.EventTicketTypeId && i.OccurrenceId == request.OccurrenceId);
            if (cart == null || item == null)
            {
                return NotFound(new { message = "That ticket is not in your cart." });
            }

            if (request!.Quantity <= 0)
            {
                _context.CartItems.Remove(item);
            }
            else
            {
                var failure = await CheckAsync(new TicketLine(request.EventTicketTypeId, request.OccurrenceId, request.Quantity), request.Quantity);
                if (failure != null)
                {
                    return StatusCode(failure.Status, new { message = failure.Message });
                }

                item.Quantity = request.Quantity;
            }

            cart.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            return Ok();
        }

        [HttpDelete("tickets/remove")]
        public async Task<IActionResult> RemoveTicket([FromBody] TicketCartRequest request)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            var cart = await _context.Carts.Include(c => c.Items).FirstOrDefaultAsync(c => c.UserId == userId);
            var item = cart?.Items.FirstOrDefault(i => request != null && i.EventTicketTypeId == request.EventTicketTypeId && i.OccurrenceId == request.OccurrenceId);
            if (cart != null && item != null)
            {
                _context.CartItems.Remove(item);
                cart.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
            }

            return Ok();
        }

        // Reserves the tickets in the cart for 15 minutes while the buyer checks out.
        [HttpPost("checkout/start")]
        public async Task<IActionResult> StartCheckout()
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            var cart = await _context.Carts.Include(c => c.Items).FirstOrDefaultAsync(c => c.UserId == userId);
            if (cart == null || cart.Items.Count == 0 || cart.Items.Any(i => i.ListingId.HasValue))
            {
                return BadRequest(new { message = "There are no tickets to check out." });
            }

            var now = DateTime.UtcNow;
            var contexts = new List<TicketLineContext>();
            foreach (var group in cart.Items.GroupBy(i => (Type: i.EventTicketTypeId!.Value, i.OccurrenceId)))
            {
                var (context, problem) = await TicketRules.CheckLineAsync(_context, new TicketLine(group.Key.Type, group.Key.OccurrenceId, group.Sum(i => i.Quantity)), now);
                if (problem != null)
                {
                    return StatusCode(problem.Status, new { message = problem.Message });
                }

                if (context!.Type.PriceCents > 0)
                {
                    return Conflict(new { message = "Paid tickets can't be bought yet. Free tickets only for now." });
                }

                contexts.Add(context);
            }

            var (expiresAt, reserveProblem) = await new TicketInventory(_context).ReserveAsync(userId.Value, contexts, now);
            if (reserveProblem != null)
            {
                return StatusCode(reserveProblem.Status, new { message = reserveProblem.Message });
            }

            return Ok(new { ExpiresAt = expiresAt, Minutes = (int)TicketInventory.HoldDuration.TotalMinutes });
        }

        // Gives the tickets back, for example when the buyer leaves checkout.
        [HttpDelete("checkout/hold")]
        public async Task<IActionResult> ReleaseHold()
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            await new TicketInventory(_context).ReleaseHoldsAsync(userId.Value, DateTime.UtcNow);
            return NoContent();
        }

        private async Task<TicketProblem?> CheckAsync(TicketLine line, int addedQuantity)
        {
            if (addedQuantity < 1)
            {
                return new TicketProblem(400, "Choose at least one ticket.");
            }

            var (context, problem) = await TicketRules.CheckLineAsync(_context, line, DateTime.UtcNow);
            if (problem != null)
            {
                return problem;
            }

            return context!.Type.PriceCents > 0 ? new TicketProblem(409, "Paid tickets can't be bought yet. Free tickets only for now.") : null;
        }
    }

    public class TicketCartRequest
    {
        public int EventTicketTypeId { get; set; }

        // For a recurring event: the date. Leave out for a one-time event.
        public int? OccurrenceId { get; set; }

        public int Quantity { get; set; }
    }
}
