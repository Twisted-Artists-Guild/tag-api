// <copyright file="CheckInController.cs" company="Twisted Artists Guild">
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
    /// Checking tickets in at the door. Anyone who can check tickets in (the Check-in role and above, and platform staff) can scan.
    /// A scan reads the ticket's QR code, turns away a forged, altered, refunded, repeated or wrong-date ticket, and records who
    /// admitted whom. Every outcome is answered with HTTP 200 and a result the scanner can show; only a caller who may not scan
    /// gets an error status.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("api/event/{eventId:int}/check-ins")]
    public class CheckInController : ControllerBase
    {
        private const int MaxCodeLength = 400;
        private const int MaxDeviceLength = 200;
        private const int RecentCount = 20;

        private readonly TAGDBContext _context;
        private readonly TicketQrSigner _signer;
        private readonly TimeProvider _time;

        public CheckInController(TAGDBContext context, TicketQrSigner signer, TimeProvider? time = null)
        {
            _context = context;
            _signer = signer;
            _time = time ?? TimeProvider.System;
        }

        [HttpPost]
        public async Task<IActionResult> Scan(int eventId, [FromBody] CheckInRequest request)
        {
            var (@event, userId, failure) = await LoadAsync(eventId);
            if (failure != null)
            {
                return failure;
            }

            if (!_signer.IsConfigured)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Ticket scanning is not set up on the server yet." });
            }

            var code = request?.Code?.Trim() ?? string.Empty;
            if (code.Length == 0 || code.Length > MaxCodeLength)
            {
                return Ok(Rejected("Invalid", "That is not a Guild ticket code."));
            }

            var check = _signer.Verify(code);
            if (!check.Valid)
            {
                return Ok(Rejected("Invalid", check.Reason ?? "That is not a Guild ticket code."));
            }

            if (check.EventId != eventId)
            {
                return Ok(Rejected("WrongEvent", "This ticket is for a different event."));
            }

            var ticket = await _context.EventTickets.FirstOrDefaultAsync(t => t.TicketCode == check.TicketCode && t.EventID == eventId);
            if (ticket == null || ticket.TicketIdentifier != check.TicketIdentifier)
            {
                return Ok(Rejected("NotFound", "No ticket like this exists for this event."));
            }

            var typeName = await _context.EventTicketTypes.AsNoTracking().Where(t => t.EventTicketTypeID == ticket.EventTicketTypeID).Select(t => t.Name).FirstOrDefaultAsync() ?? string.Empty;
            var occurrence = ticket.OccurrenceID.HasValue
                ? await _context.EventOccurrences.AsNoTracking().FirstOrDefaultAsync(o => o.EventOccurrenceID == ticket.OccurrenceID)
                : null;
            var start = occurrence?.StartTime ?? @event!.StartTime;
            var summary = new
            {
                ticket.EventTicketID,
                ticket.TicketIdentifier,
                TicketType = typeName,
                ticket.AttendeeName,
                ticket.OccurrenceID,
                StartTime = start,
            };

            // A ticket already used is reported as such, with when and by whom, before anything about timing.
            var earlier = await _context.EventCheckIns.AsNoTracking().FirstOrDefaultAsync(c => c.EventTicketID == ticket.EventTicketID);
            if (earlier != null || ticket.Status == EventTicketStatus.Used)
            {
                return Ok(await AlreadyUsedAsync(earlier, summary));
            }

            if (ticket.Status != EventTicketStatus.Active)
            {
                var why = ticket.Status == EventTicketStatus.Refunded ? "This ticket was refunded." : "This ticket was cancelled.";
                return Ok(Rejected("NotActive", why, summary));
            }

            if (@event!.StatusID != EventStatus.Published)
            {
                return Ok(Rejected("EventNotActive", "This event is not on.", summary));
            }

            if (occurrence?.Status == OccurrenceStatus.Cancelled)
            {
                return Ok(Rejected("EventNotActive", "This date was cancelled.", summary));
            }

            if (request!.OccurrenceId.HasValue && request.OccurrenceId != ticket.OccurrenceID)
            {
                return Ok(Rejected("WrongDate", $"This ticket is for {start:ddd, MMM d} at {start:h:mm tt}, not the date you are checking in.", summary));
            }

            var (opens, closes) = CheckInWindow.For(occurrence?.Doors ?? @event.Doors, occurrence?.EndTime ?? @event.EndTime, @event.CheckInWindowMinutes, @event.TimeZoneId);
            var now = _time.GetUtcNow().UtcDateTime;
            if (now < opens)
            {
                return Ok(Rejected("TooEarly", "Check-in has not opened yet.", summary, opens));
            }

            if (now > closes)
            {
                return Ok(Rejected("Ended", "This event has ended.", summary));
            }

            var scan = new EventCheckIn
            {
                EventTicketID = ticket.EventTicketID,
                EventID = eventId,
                OccurrenceID = ticket.OccurrenceID,
                StaffUserID = userId,
                DeviceInfo = CleanDevice(request.DeviceInfo),
                ScannedAt = now,
            };
            _context.EventCheckIns.Add(scan);
            ticket.Status = EventTicketStatus.Used;
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // Someone else admitted this ticket at the same moment; the unique index let only one scan through.
                _context.ChangeTracker.Clear();
                var winner = await _context.EventCheckIns.AsNoTracking().FirstOrDefaultAsync(c => c.EventTicketID == ticket.EventTicketID);
                return Ok(await AlreadyUsedAsync(winner, summary));
            }

            return Ok(new { Result = "Admitted", Admitted = true, Message = "Welcome in!", Ticket = summary, CheckedInAt = (DateTime?)now, CheckedInBy = (string?)null, OpensAtUtc = (DateTime?)null });
        }

        // How many tickets are checked in, and the latest scans. Optionally for one date of a recurring event.
        [HttpGet("summary")]
        public async Task<IActionResult> GetSummary(int eventId, [FromQuery] int? occurrenceId = null)
        {
            var (_, _, failure) = await LoadAsync(eventId);
            if (failure != null)
            {
                return failure;
            }

            var tickets = _context.EventTickets.AsNoTracking().Where(t => t.EventID == eventId && (t.Status == EventTicketStatus.Active || t.Status == EventTicketStatus.Used));
            var scans = _context.EventCheckIns.AsNoTracking().Where(c => c.EventID == eventId);
            if (occurrenceId.HasValue)
            {
                tickets = tickets.Where(t => t.OccurrenceID == occurrenceId);
                scans = scans.Where(c => c.OccurrenceID == occurrenceId);
            }

            var recent = await (from c in scans
                                join t in _context.EventTickets on c.EventTicketID equals t.EventTicketID
                                join type in _context.EventTicketTypes on t.EventTicketTypeID equals type.EventTicketTypeID
                                orderby c.ScannedAt descending
                                select new { c.EventCheckInID, c.ScannedAt, t.AttendeeName, TicketType = type.Name, t.TicketIdentifier })
                               .Take(RecentCount).ToListAsync();
            return Ok(new { Total = await tickets.CountAsync(), CheckedIn = await scans.CountAsync(), Recent = recent });
        }

        private static string? CleanDevice(string? value)
        {
            var text = new string((value ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
            return text.Length == 0 ? null : text[..Math.Min(text.Length, MaxDeviceLength)];
        }

        private static object Rejected(string result, string message, object? ticket = null, DateTime? opensAt = null) =>
            new { Result = result, Admitted = false, Message = message, Ticket = ticket, CheckedInAt = (DateTime?)null, CheckedInBy = (string?)null, OpensAtUtc = opensAt };

        private async Task<object> AlreadyUsedAsync(EventCheckIn? earlier, object summary)
        {
            string? by = null;
            if (earlier != null)
            {
                by = await _context.Users.AsNoTracking().Where(u => u.UserID == earlier.StaffUserID).Select(u => u.Username).FirstOrDefaultAsync();
            }

            return new { Result = "AlreadyUsed", Admitted = false, Message = "This ticket has already been used.", Ticket = summary, CheckedInAt = earlier?.ScannedAt, CheckedInBy = by, OpensAtUtc = (DateTime?)null };
        }

        // The event, the caller, or the error to answer. A stranger gets 404 so nobody can find out which events exist.
        private async Task<(Event? Event, int UserId, IActionResult? Failure)> LoadAsync(int eventId)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return (null, 0, Unauthorized());
            }

            var @event = await _context.Events.AsNoTracking().FirstOrDefaultAsync(e => e.EventID == eventId);
            if (@event == null)
            {
                return (null, 0, NotFound());
            }

            var role = await EventAccess.GetRoleAsync(_context, @event, userId.Value);
            if (!EventAccess.Allows(role, EventAction.View))
            {
                return (null, 0, NotFound());
            }

            if (!EventAccess.Allows(role, EventAction.CheckIn))
            {
                return (null, 0, StatusCode(StatusCodes.Status403Forbidden, new { message = "You are not allowed to check tickets in for this event." }));
            }

            return (@event, userId.Value, null);
        }
    }

    public class CheckInRequest
    {
        // What the QR code says.
        public string? Code { get; set; }

        // The date being checked in, for a recurring event. Leave out to accept the date the ticket is for.
        public int? OccurrenceId { get; set; }

        // What the scanning device is (for example its browser), kept with the scan.
        public string? DeviceInfo { get; set; }
    }
}
