// <copyright file="EventOccurrence.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

using System.Text.Json.Serialization;

public enum OccurrenceStatus
{
    Scheduled = 0,
    Cancelled = 1,
}

/// <summary>
/// One date of an event. A one-time event has none; a recurring event has one per date its rule produces (the first
/// included). Times are wall-clock, like the event's own; StartUtc is the real moment when the event has a time zone.
/// </summary>
public class EventOccurrence
{
    public int EventOccurrenceID { get; set; }

    public int EventID { get; set; }

    // The start the rule produced. Stays the same when an organizer moves this date, so a regenerate can find it again.
    public DateTime OriginalStart { get; set; }

    public DateTime StartTime { get; set; }

    public DateTime EndTime { get; set; }

    public DateTime Doors { get; set; }

    public DateTime? StartUtc { get; set; }

    public OccurrenceStatus Status { get; set; } = OccurrenceStatus.Scheduled;

    // Set when an organizer changed or cancelled this date by hand, so regenerating never overwrites it.
    public bool IsModified { get; set; }

    // A smaller capacity for this date only. Never above the event's.
    public int? CapacityOverride { get; set; }

    [JsonIgnore]
    public Event? Event { get; set; }
}
