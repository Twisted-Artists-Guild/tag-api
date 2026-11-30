// <copyright file="EventTicketTypeController.cs" company="Twisted Artists Guild">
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
    /// The ticket tiers of an event and how they share its capacity. Anyone can list the visible tiers of a public event;
    /// changing them needs the Admin role on the event or above (see EventAccess).
    /// </summary>
    [ApiController]
    public class EventTicketTypeController : ControllerBase
    {
        private const int MaxTypesPerEvent = 30;

        private readonly TAGDBContext _context;
        private readonly ILogger<EventTicketTypeController>? _logger;

        public EventTicketTypeController(TAGDBContext context, ILogger<EventTicketTypeController>? logger = null)
        {
            _context = context;
            _logger = logger;
        }

        // Suggestions to start from. Organizers can still make any tier they like.
        [HttpGet("~/api/event/ticket-type-templates")]
        public IActionResult GetTemplates() => Ok(new[]
        {
            new { Name = "General Admission", Description = "Standard entry.", PriceCents = 0, Percent = (int?)null },
            new { Name = "VIP", Description = "Premium entry with extra perks.", PriceCents = 0, Percent = (int?)null },
            new { Name = "Early Bird", Description = "A discount for buying early.", PriceCents = 0, Percent = (int?)null },
            new { Name = "Student", Description = "Discounted entry with a student ID.", PriceCents = 0, Percent = (int?)null },
            new { Name = "Member Exclusive", Description = "For Guild members.", PriceCents = 0, Percent = (int?)null },
            new { Name = "Weekend Pass", Description = "Entry for the whole weekend.", PriceCents = 0, Percent = (int?)null },
            new { Name = "Donation", Description = "Give what you can.", PriceCents = 0, Percent = (int?)null },
        });

        [HttpGet("~/api/event/{eventId:int}/ticket-types")]
        public async Task<IActionResult> GetTicketTypes(int eventId)
        {
            var @event = await _context.Events.AsNoTracking().Include(e => e.Venue).FirstOrDefaultAsync(e => e.EventID == eventId);
            if (@event == null || @event.StatusID == EventStatus.ModerationBlocked)
            {
                return NotFound();
            }

            var isPublic = @event.StatusID != EventStatus.Draft
                && @event.StatusID != EventStatus.PendingReview
                && @event.Venue != null && @event.Venue.IsPublished && !@event.Venue.IsModerationBlocked;
            var userId = VenueAccess.GetUserId(User);
            var role = userId.HasValue ? await EventAccess.GetRoleAsync(_context, @event, userId.Value) : EventRole.None;
            var canView = EventAccess.Allows(role, EventAction.View);
            if (!isPublic && !canView)
            {
                return NotFound();
            }

            var types = await _context.EventTicketTypes.AsNoTracking()
                .Where(t => t.EventID == eventId)
                .OrderBy(t => t.SortOrder).ThenBy(t => t.EventTicketTypeID)
                .ToListAsync();
            var capacity = @event.MaxOccupancy;
            var allocated = TicketCapacity.Allocated(types, capacity);
            var now = DateTime.UtcNow;

            return Ok(new
            {
                CanManage = EventAccess.Allows(role, EventAction.Edit),
                Capacity = capacity,
                Allocated = allocated,
                Unallocated = capacity > 0 ? Math.Max(capacity - allocated, 0) : (int?)null,
                TicketTypes = types
                    .Where(t => canView || t.Visibility == TicketVisibility.Public)
                    .Select(t => Map(t, @event, capacity, now)),
            });
        }

        [HttpPost("~/api/event/{eventId:int}/ticket-types")]
        [Authorize]
        public async Task<IActionResult> AddTicketType(int eventId, [FromBody] TicketTypeRequest request)
        {
            var (@event, failure) = await LoadForEditAsync(eventId);
            if (failure != null)
            {
                return failure;
            }

            var existing = await _context.EventTicketTypes.Where(t => t.EventID == eventId).ToListAsync();
            if (existing.Count >= MaxTypesPerEvent)
            {
                return BadRequest(new { message = $"An event can have at most {MaxTypesPerEvent} ticket types." });
            }

            var type = new EventTicketType { EventID = eventId, SortOrder = existing.Count == 0 ? 0 : existing.Max(t => t.SortOrder) + 1 };
            var error = Apply(type, request, @event!, existing, creating: true);
            if (error != null)
            {
                return BadRequest(new { message = error });
            }

            _context.EventTicketTypes.Add(type);
            return await SaveAsync(type, @event!, "Ticket type added", "ticket-type-add", created: true);
        }

        [HttpPut("~/api/event/{eventId:int}/ticket-types/{typeId:int}")]
        [Authorize]
        public async Task<IActionResult> UpdateTicketType(int eventId, int typeId, [FromBody] TicketTypeRequest request)
        {
            var (@event, failure) = await LoadForEditAsync(eventId);
            if (failure != null)
            {
                return failure;
            }

            var all = await _context.EventTicketTypes.Where(t => t.EventID == eventId).ToListAsync();
            var type = all.FirstOrDefault(t => t.EventTicketTypeID == typeId);
            if (type == null)
            {
                return NotFound();
            }

            var error = Apply(type, request, @event!, all, creating: false);
            if (error != null)
            {
                _context.Entry(type).State = EntityState.Unchanged;
                return BadRequest(new { message = error });
            }

            return await SaveAsync(type, @event!, "Ticket type changed", "ticket-type-update", created: false);
        }

        [HttpDelete("~/api/event/{eventId:int}/ticket-types/{typeId:int}")]
        [Authorize]
        public async Task<IActionResult> DeleteTicketType(int eventId, int typeId)
        {
            var (_, failure) = await LoadForEditAsync(eventId);
            if (failure != null)
            {
                return failure;
            }

            var type = await _context.EventTicketTypes.FirstOrDefaultAsync(t => t.EventTicketTypeID == typeId && t.EventID == eventId);
            if (type == null)
            {
                return NotFound();
            }

            if (type.Sold > 0)
            {
                return Conflict(new { message = "Tickets of this type have been sold, so it can't be deleted. End its sales instead." });
            }

            _context.EventTicketTypes.Remove(type);
            await _context.SaveChangesAsync();
            await WriteAuditAsync("Ticket type deleted", "ticket-type-delete", $"eventId={eventId};typeId={typeId}");
            return NoContent();
        }

        // Copies the request onto the tier, checking everything. Returns the reason it can't, or null.
        private static string? Apply(EventTicketType type, TicketTypeRequest? request, Event @event, List<EventTicketType> others, bool creating)
        {
            if (request == null)
            {
                return "Send the ticket type.";
            }

            var name = request.Name?.Trim();
            if (creating || request.Name != null)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    return "A name is required.";
                }

                if (name.Length > EventTicketType.MaxNameLength)
                {
                    return $"The name can be at most {EventTicketType.MaxNameLength} characters.";
                }

                if (others.Any(t => t.EventTicketTypeID != type.EventTicketTypeID && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    return "This event already has a ticket type with that name.";
                }

                type.Name = name;
            }

            if (request.Description != null)
            {
                var description = request.Description.Trim();
                if (description.Length > EventTicketType.MaxDescriptionLength)
                {
                    return $"The description can be at most {EventTicketType.MaxDescriptionLength} characters.";
                }

                type.Description = description.Length == 0 ? null : description;
            }

            if (request.PriceCents.HasValue)
            {
                if (request.PriceCents is < 0 or > EventTicketType.MaxPriceCents)
                {
                    return $"The price must be between $0 and ${EventTicketType.MaxPriceCents / 100:N0}.";
                }

                type.PriceCents = request.PriceCents.Value;
            }

            if (request.Quantity.HasValue && request.Percent.HasValue)
            {
                return "Give either a number of tickets or a percentage of the capacity, not both.";
            }

            if (creating && !request.Quantity.HasValue && !request.Percent.HasValue)
            {
                return "Give a number of tickets or a percentage of the capacity.";
            }

            if (request.Quantity.HasValue)
            {
                if (request.Quantity < 0 || request.Quantity > 1_000_000)
                {
                    return "The quantity must be between 0 and 1,000,000.";
                }

                type.Quantity = request.Quantity;
                type.Percent = null;
            }
            else if (request.Percent.HasValue)
            {
                if (request.Percent is < 1 or > 100)
                {
                    return "The percentage must be between 1 and 100.";
                }

                type.Percent = request.Percent;
                type.Quantity = null;
            }

            if (request.MaxPerOrder.HasValue)
            {
                if (request.MaxPerOrder is < 1 or > EventTicketType.MaxPerOrderLimit)
                {
                    return $"The purchase limit must be between 1 and {EventTicketType.MaxPerOrderLimit}.";
                }

                type.MaxPerOrder = request.MaxPerOrder.Value;
            }

            if (request.Visibility != null)
            {
                if (!Enum.TryParse<TicketVisibility>(request.Visibility, true, out var visibility) || !Enum.IsDefined(visibility))
                {
                    return "Visibility must be Public or Hidden.";
                }

                type.Visibility = visibility;
            }

            foreach (var time in new[] { request.SalesStart, request.SalesEnd })
            {
                if (time.HasValue && (time.Value.Year < 2000 || time.Value.Year > 2100))
                {
                    return "That date is not valid.";
                }
            }

            if (request.SalesStart.HasValue)
            {
                type.SalesStart = AsUtc(request.SalesStart.Value);
            }

            if (request.SalesEnd.HasValue)
            {
                type.SalesEnd = AsUtc(request.SalesEnd.Value);
            }

            if (request.ClearSalesStart)
            {
                type.SalesStart = null;
            }

            if (request.ClearSalesEnd)
            {
                type.SalesEnd = null;
            }

            if (type.SalesStart.HasValue && type.SalesEnd.HasValue && type.SalesEnd <= type.SalesStart)
            {
                return "Sales must end after they start.";
            }

            if (type.SalesEnd.HasValue && type.SalesEnd > @event.EndTime)
            {
                return "Sales must end before the event ends.";
            }

            var capacity = @event.MaxOccupancy;
            var candidates = others.Where(t => t.EventTicketTypeID != type.EventTicketTypeID || type.EventTicketTypeID == 0).ToList();
            if (!candidates.Contains(type))
            {
                candidates.Add(type);
            }

            var fits = TicketCapacity.CheckFits(candidates, capacity);
            if (fits != null)
            {
                return fits;
            }

            if (TicketCapacity.Allocation(type, capacity) < type.Sold)
            {
                return $"{type.Sold} tickets have already been sold, so this tier can't go below that.";
            }

            return null;
        }

        private async Task<IActionResult> SaveAsync(EventTicketType type, Event @event, string shortText, string operation, bool created)
        {
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException ex)
            {
                _logger?.LogError(ex, "Failed to save a ticket type of event {EventId}", type.EventID);
                return Conflict(new { message = "The ticket type could not be saved." });
            }

            await WriteAuditAsync(shortText, operation, $"eventId={type.EventID};typeId={type.EventTicketTypeID}");
            var body = Map(type, @event, @event.MaxOccupancy, DateTime.UtcNow);
            return created ? Created($"api/event/{type.EventID}/ticket-types", body) : Ok(body);
        }

        private async Task<(Event? Event, IActionResult? Failure)> LoadForEditAsync(int eventId)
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

            if (!EventAccess.Allows(role, EventAction.Edit))
            {
                return (null, StatusCode(StatusCodes.Status403Forbidden, new { message = "You are not allowed to change this event's tickets." }));
            }

            var editable = @event.StatusID is EventStatus.Draft or EventStatus.PendingReview or EventStatus.Published;
            if (!editable && !await VenueAccess.IsStaffAsync(_context, userId.Value))
            {
                return (null, Conflict(new { message = "This event can no longer be edited." }));
            }

            return (@event, null);
        }

        private static DateTime AsUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

        private static object Map(EventTicketType t, Event @event, int capacity, DateTime now)
        {
            var allocation = TicketCapacity.Allocation(t, capacity);
            return new
            {
                t.EventTicketTypeID,
                t.EventID,
                t.Name,
                t.Description,
                t.PriceCents,
                t.Quantity,
                t.Percent,
                Allocation = allocation,
                t.Sold,
                Remaining = Math.Max(allocation - t.Sold, 0),
                t.SalesStart,
                t.SalesEnd,
                t.MaxPerOrder,
                Visibility = t.Visibility.ToString(),
                t.SortOrder,
                OnSale = TicketCapacity.IsOnSale(t, @event, now) && allocation > t.Sold,
            };
        }

        private async Task WriteAuditAsync(string shortText, string operation, string loggedData)
        {
            var userId = VenueAccess.GetUserId(User);
            try
            {
                _context.Set<Log>().Add(new Log
                {
                    ShortText = shortText,
                    Tags = $"scope=audit;entity=event;event=tickets;operation={operation};result=success;channel=db",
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

    public class TicketTypeRequest
    {
        public string? Name { get; set; }

        public string? Description { get; set; }

        public int? PriceCents { get; set; }

        // Give one of these.
        public int? Quantity { get; set; }

        public int? Percent { get; set; }

        public DateTime? SalesStart { get; set; }

        public DateTime? SalesEnd { get; set; }

        public bool ClearSalesStart { get; set; }

        public bool ClearSalesEnd { get; set; }

        public int? MaxPerOrder { get; set; }

        // Public or Hidden.
        public string? Visibility { get; set; }
    }
}
