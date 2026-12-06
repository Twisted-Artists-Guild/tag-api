// <copyright file="EventCheckIn.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

/// <summary>
/// A successful scan at the door. A ticket can be checked in once: the unique index on EventTicketID is what stops two scans at
/// the same moment from both being admitted.
/// </summary>
public class EventCheckIn
{
    public int EventCheckInID { get; set; }

    public int EventTicketID { get; set; }

    public int EventID { get; set; }

    public int? OccurrenceID { get; set; }

    // The staff member who scanned (the sign-in id of the signed-in user).
    public int StaffUserID { get; set; }

    // What the scanning device said it was (for example its browser). Free text, trimmed.
    public string? DeviceInfo { get; set; }

    public DateTime ScannedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>When check-in is open for a date. Pure, so the rules are easy to test.</summary>
public static class CheckInWindow
{
    /// <summary>
    /// The real moment a wall-clock event time happens. Event times are stored as wall-clock text labelled UTC, so with a time
    /// zone the clock reading is converted; without one it is taken as UTC, like the rest of the site does.
    /// </summary>
    public static DateTime ToUtc(DateTime wallClock, string? timeZoneId) =>
        RecurrenceEngine.ToUtcInZone(wallClock, timeZoneId) ?? DateTime.SpecifyKind(wallClock, DateTimeKind.Utc);

    /// <summary>Check-in opens this long before the doors open (the event's check-in window), and closes when the date ends.</summary>
    public static (DateTime Opens, DateTime Closes) For(DateTime doorsWallClock, DateTime endWallClock, int windowMinutes, string? timeZoneId) =>
        (ToUtc(doorsWallClock, timeZoneId).AddMinutes(-Math.Clamp(windowMinutes, 0, Event.MaxCheckInWindowMinutes)), ToUtc(endWallClock, timeZoneId));
}
