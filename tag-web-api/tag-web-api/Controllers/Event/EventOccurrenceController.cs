// <copyright file="EventOccurrenceController.cs" company="Twisted Artists Guild">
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
    /// The dates of a recurring event. Anyone can list the dates of a public event; changing the rule or a single date needs
    /// the Admin role on the event or above (see EventAccess).
    /// </summary>
    [ApiController]
    [Route("api/event/{eventId:int}")]
    public class EventOccurrenceController : ControllerBase
    {
        private readonly TAGDBContext _context;
        private readonly ILogger<EventOccurrenceController>? _logger;
        private readonly NotificationPinger? _pinger;

        public EventOccurrenceController(TAGDBContext context, ILogger<EventOccurrenceController>? logger = null, NotificationPinger? pinger = null)
        {
            _context = context;
            _logger = logger;
            _pinger = pinger;
        }

        [HttpGet("occurrences")]
        public async Task<IActionResult> GetOccurrences(int eventId)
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
            if (!isPublic && !EventAccess.Allows(role, EventAction.View))
            {
                return NotFound();
            }

            var rows = await _context.EventOccurrences.AsNoTracking()
                .Where(o => o.EventID == eventId)
                .OrderBy(o => o.StartTime)
                .ToListAsync();
            return Ok(new
            {
                Recurrence = RecurrenceEngine.Parse(@event.RecurrenceRule),
                CanManage = EventAccess.Allows(role, EventAction.Edit),
                Occurrences = rows.Select(Map),
            });
        }

        // Sets how the event repeats and creates its dates. Dates changed by hand are kept; the others follow the rule.
        [HttpPut("recurrence")]
        [Authorize]
        public async Task<IActionResult> SetRecurrence(int eventId, [FromBody] RecurrenceRule rule)
        {
            var (@event, failure) = await LoadForEditAsync(eventId);
            if (failure != null)
            {
                return failure;
            }

            var error = RecurrenceEngine.Validate(rule, @event!.StartTime);
            if (error != null)
            {
                return BadRequest(new { message = error });
            }

            rule.Frequency = string.Equals(rule.Frequency.Trim(), "Weekly", StringComparison.OrdinalIgnoreCase) ? "Weekly" : "Monthly";
            rule.DaysOfWeek = rule.Frequency == "Weekly"
                ? (rule.DaysOfWeek ?? new List<string>()).Select(d => { RecurrenceEngine.TryParseDay(d, out var day); return day.ToString(); }).Distinct().ToList()
                : null;
            if (rule.Frequency == "Weekly")
            {
                rule.NthWeekday = null;
            }

            @event.RecurrenceRule = RecurrenceEngine.Serialize(rule);
            var slots = RecurrenceEngine.Generate(@event.StartTime, @event.EndTime, @event.Doors, rule);
            await SyncAsync(@event, slots);

            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException ex)
            {
                _logger?.LogError(ex, "Failed to save the recurrence of event {EventId}", eventId);
                return Conflict(new { message = "The dates could not be saved." });
            }

            await WriteAuditAsync("Event recurrence set", "recurrence-set", $"eventId={eventId};dates={slots.Count}");
            return await GetOccurrences(eventId);
        }

        // Turns the event back into a one-time event. Dates that were changed or cancelled by hand are kept.
        [HttpDelete("recurrence")]
        [Authorize]
        public async Task<IActionResult> ClearRecurrence(int eventId)
        {
            var (@event, failure) = await LoadForEditAsync(eventId);
            if (failure != null)
            {
                return failure;
            }

            @event!.RecurrenceRule = null;
            var plain = await _context.EventOccurrences.Where(o => o.EventID == eventId && !o.IsModified).ToListAsync();
            _context.EventOccurrences.RemoveRange(plain);
            await _context.SaveChangesAsync();
            await WriteAuditAsync("Event recurrence cleared", "recurrence-clear", $"eventId={eventId}");
            return NoContent();
        }

        [HttpPost("occurrences/{occurrenceId:int}/cancel")]
        [Authorize]
        public async Task<IActionResult> CancelOccurrence(int eventId, int occurrenceId)
        {
            var (occurrence, failure) = await LoadOccurrenceAsync(eventId, occurrenceId);
            if (failure != null)
            {
                return failure;
            }

            occurrence!.Status = OccurrenceStatus.Cancelled;
            occurrence.IsModified = true;
            await _context.SaveChangesAsync();
            await WriteAuditAsync("Event date cancelled", "occurrence-cancel", $"eventId={eventId};occurrenceId={occurrenceId}");
            await new EventNotifier(_context, _pinger).CancelledDateAsync(eventId, occurrenceId);
            return Ok(Map(occurrence));
        }

        [HttpPut("occurrences/{occurrenceId:int}")]
        [Authorize]
        public async Task<IActionResult> UpdateOccurrence(int eventId, int occurrenceId, [FromBody] OccurrenceUpdateRequest request)
        {
            var (occurrence, failure) = await LoadOccurrenceAsync(eventId, occurrenceId);
            if (failure != null)
            {
                return failure;
            }

            if (request == null)
            {
                return BadRequest(new { message = "Send the changes." });
            }

            var @event = await _context.Events.AsNoTracking().FirstAsync(e => e.EventID == eventId);
            var start = request.StartTime.HasValue ? AsWallClock(request.StartTime.Value) : occurrence!.StartTime;
            var end = request.EndTime.HasValue ? AsWallClock(request.EndTime.Value) : occurrence!.EndTime;
            var doors = request.Doors.HasValue ? AsWallClock(request.Doors.Value) : (request.StartTime.HasValue ? start - (occurrence!.StartTime - occurrence.Doors) : occurrence!.Doors);
            if (end <= start)
            {
                return BadRequest(new { message = "The end time must be after the start time." });
            }

            if (doors > start)
            {
                return BadRequest(new { message = "Doors must open at or before the start time." });
            }

            if (start.Year < 2000 || start.Year > 2100 || end.Year > 2100)
            {
                return BadRequest(new { message = "That date is not valid." });
            }

            if (request.CapacityOverride is < 0 || (request.CapacityOverride > @event.MaxOccupancy && @event.MaxOccupancy > 0))
            {
                return BadRequest(new { message = "The capacity can't be negative or above the event's capacity." });
            }

            if (await _context.EventOccurrences.AnyAsync(o => o.EventID == eventId && o.EventOccurrenceID != occurrenceId && o.StartTime == start))
            {
                return Conflict(new { message = "Another date of this event already starts then." });
            }

            occurrence!.StartTime = start;
            occurrence.EndTime = end;
            occurrence.Doors = doors;
            occurrence.StartUtc = RecurrenceEngine.ToUtcInZone(start, @event.TimeZoneId);
            if (request.CapacityOverride.HasValue || request.ClearCapacityOverride)
            {
                occurrence.CapacityOverride = request.ClearCapacityOverride ? null : request.CapacityOverride;
            }

            occurrence.IsModified = true;
            await _context.SaveChangesAsync();
            await WriteAuditAsync("Event date changed", "occurrence-update", $"eventId={eventId};occurrenceId={occurrenceId}");
            return Ok(Map(occurrence));
        }

        // Makes the stored dates match the rule: adds the missing ones, drops future untouched ones the rule no longer
        // produces, and leaves past dates and anything changed by hand alone.
        private async Task SyncAsync(Event @event, List<OccurrenceSlot> slots)
        {
            var existing = await _context.EventOccurrences.Where(o => o.EventID == @event.EventID).ToListAsync();
            var byOriginal = existing.ToDictionary(o => o.OriginalStart);
            var wanted = slots.Select(s => s.Start).ToHashSet();
            var now = DateTime.UtcNow.AddDays(-1);

            foreach (var gone in existing.Where(o => !o.IsModified && !wanted.Contains(o.OriginalStart) && o.StartTime >= now))
            {
                _context.EventOccurrences.Remove(gone);
            }

            foreach (var slot in slots.Where(s => !byOriginal.ContainsKey(s.Start)))
            {
                _context.EventOccurrences.Add(new EventOccurrence
                {
                    EventID = @event.EventID,
                    OriginalStart = slot.Start,
                    StartTime = slot.Start,
                    EndTime = slot.End,
                    Doors = slot.Doors,
                    StartUtc = RecurrenceEngine.ToUtcInZone(slot.Start, @event.TimeZoneId),
                });
            }
        }

        private async Task<(Event? Event, IActionResult? Failure)> LoadForEditAsync(int eventId)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return (null, Unauthorized());
            }

            var @event = await _context.Events.FirstOrDefaultAsync(e => e.EventID == eventId);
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
                return (null, StatusCode(StatusCodes.Status403Forbidden, new { message = "You are not allowed to change this event." }));
            }

            var editable = @event.StatusID is EventStatus.Draft or EventStatus.PendingReview or EventStatus.Published;
            if (!editable && !await VenueAccess.IsStaffAsync(_context, userId.Value))
            {
                return (null, Conflict(new { message = "This event can no longer be edited." }));
            }

            return (@event, null);
        }

        private async Task<(EventOccurrence? Occurrence, IActionResult? Failure)> LoadOccurrenceAsync(int eventId, int occurrenceId)
        {
            var (_, failure) = await LoadForEditAsync(eventId);
            if (failure != null)
            {
                return (null, failure);
            }

            var occurrence = await _context.EventOccurrences.FirstOrDefaultAsync(o => o.EventOccurrenceID == occurrenceId && o.EventID == eventId);
            return occurrence == null ? (null, NotFound()) : (occurrence, null);
        }

        private static DateTime AsWallClock(DateTime value) => value.Kind switch
        {
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

        private static object Map(EventOccurrence o) => new
        {
            o.EventOccurrenceID,
            o.EventID,
            o.OriginalStart,
            o.StartTime,
            o.EndTime,
            o.Doors,
            o.StartUtc,
            Status = o.Status.ToString(),
            o.IsModified,
            o.CapacityOverride,
        };

        private async Task WriteAuditAsync(string shortText, string operation, string loggedData)
        {
            var userId = VenueAccess.GetUserId(User);
            try
            {
                _context.Set<Log>().Add(new Log
                {
                    ShortText = shortText,
                    Tags = $"scope=audit;entity=event;event=recurrence;operation={operation};result=success;channel=db",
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

    public class OccurrenceUpdateRequest
    {
        public DateTime? StartTime { get; set; }

        public DateTime? EndTime { get; set; }

        public DateTime? Doors { get; set; }

        public int? CapacityOverride { get; set; }

        public bool ClearCapacityOverride { get; set; }
    }
}
