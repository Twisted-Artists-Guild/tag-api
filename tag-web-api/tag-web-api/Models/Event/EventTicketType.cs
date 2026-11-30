// <copyright file="EventTicketType.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

public enum TicketVisibility
{
    Public = 0,
    Hidden = 1,
}

/// <summary>
/// A ticket tier of one event (General Admission, VIP, Early Bird ...). It gets either a fixed Quantity or a Percent of the
/// event's capacity, never both. The older TicketType table is untouched; it belongs to listing sales.
/// </summary>
public class EventTicketType
{
    public const int MaxPerOrderLimit = 100;

    public const int DefaultMaxPerOrder = 10;

    public const int MaxPriceCents = 1_000_000;

    public const int MaxNameLength = 100;

    public const int MaxDescriptionLength = 1000;

    public int EventTicketTypeID { get; set; }

    public int EventID { get; set; }

    [Required]
    [MaxLength(MaxNameLength)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(MaxDescriptionLength)]
    public string? Description { get; set; }

    // 0 means free (an RSVP) or, for a Donation tier, pay what you like once checkout supports it.
    public int PriceCents { get; set; }

    // Exactly one of these is set.
    public int? Quantity { get; set; }

    public int? Percent { get; set; }

    public DateTime? SalesStart { get; set; }

    public DateTime? SalesEnd { get; set; }

    // The most tickets of this tier one order can hold.
    public int MaxPerOrder { get; set; } = DefaultMaxPerOrder;

    // Hidden tiers are not shown to the public (for example member exclusive tickets shared by link later).
    public TicketVisibility Visibility { get; set; } = TicketVisibility.Public;

    public int SortOrder { get; set; }

    // How many have been sold. Maintained by ticket sales (#424); never above the allocation.
    public int Sold { get; set; }

    [JsonIgnore]
    public Event? Event { get; set; }
}

/// <summary>The capacity arithmetic for ticket tiers, kept pure so it is easy to test.</summary>
public static class TicketCapacity
{
    /// <summary>How many tickets a tier gets. A percentage rounds down.</summary>
    public static int Allocation(EventTicketType type, int capacity) =>
        type.Quantity ?? (int)Math.Floor(capacity * (type.Percent ?? 0) / 100.0);

    public static int Allocated(IEnumerable<EventTicketType> types, int capacity) =>
        types.Sum(t => Allocation(t, capacity));

    /// <summary>Why these tiers don't fit the event's capacity, or null when they do. Capacity 0 means not set.</summary>
    public static string? CheckFits(IReadOnlyCollection<EventTicketType> types, int capacity)
    {
        if (capacity <= 0)
        {
            return types.Any(t => t.Percent.HasValue) ? "Set the event's capacity first, or give the tiers fixed quantities." : null;
        }

        var allocated = Allocated(types, capacity);
        return allocated > capacity
            ? $"The tiers add up to {allocated} tickets, but the event's capacity is {capacity}."
            : null;
    }

    /// <summary>True when a tier can be bought now. A tier's window is further limited by the event's own sales window.</summary>
    public static bool IsOnSale(EventTicketType type, Event @event, DateTime nowUtc) =>
        (type.SalesStart == null || type.SalesStart <= nowUtc)
        && (type.SalesEnd == null || type.SalesEnd > nowUtc)
        && (@event.SalesStart == null || @event.SalesStart <= nowUtc)
        && (@event.SalesEnd == null || @event.SalesEnd > nowUtc);
}
