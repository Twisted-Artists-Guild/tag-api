// <copyright file="EventTicket.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

public enum EventTicketStatus
{
    Active = 0,
    Used = 1,
    Refunded = 2,
    Cancelled = 3,
}

/// <summary>One ticket held by a person for one date of an event. Issued when an order is placed.</summary>
public class EventTicket
{
    public int EventTicketID { get; set; }

    public int EventID { get; set; }

    // The date, for a recurring event. Null for a one-time event.
    public int? OccurrenceID { get; set; }

    public int EventTicketTypeID { get; set; }

    // The buyer (the sign-in id, the same as Order.UserId).
    public int OwnerUserID { get; set; }

    [MaxLength(200)]
    public string? AttendeeName { get; set; }

    // Unguessable and unique. The QR code and printed identifier are built from it.
    [Required]
    [MaxLength(64)]
    public string TicketCode { get; set; } = string.Empty;

    // The printed identifier: date, time, readable event code and the token, for example
    // 20260811_1700_studios_wednesday_class_<token>. Built when the ticket is issued.
    [MaxLength(120)]
    public string? TicketIdentifier { get; set; }

    public EventTicketStatus Status { get; set; } = EventTicketStatus.Active;

    public int UnitPriceCents { get; set; }

    public int? OrderItemID { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public Event? Event { get; set; }
}

/// <summary>The money side of a ticket order line: gross, the platform fee, and what the organizer keeps.</summary>
public class EventTicketTransaction
{
    public int EventTicketTransactionID { get; set; }

    public int OrderID { get; set; }

    public int? OrderItemID { get; set; }

    public int EventID { get; set; }

    public int? OccurrenceID { get; set; }

    public int EventTicketTypeID { get; set; }

    public int Quantity { get; set; }

    public int GrossCents { get; set; }

    public int PlatformFeeCents { get; set; }

    public int ProcessorFeeCents { get; set; }

    // Gross less the platform fee and the processor fee. What the organizer settles.
    public int NetCents { get; set; }

    // Who settles it: "Artist" or "Venue", and which one. The financial owner of the event.
    [Required]
    [MaxLength(16)]
    public string OwnerType { get; set; } = "Artist";

    public int OwnerID { get; set; }

    public int RefundedQuantity { get; set; }

    public int RefundedCents { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>How many tickets of a tier are sold or being held for one date. One row per tier and date.</summary>
public class EventTicketInventory
{
    public int EventTicketInventoryID { get; set; }

    public int EventTicketTypeID { get; set; }

    public int? OccurrenceID { get; set; }

    public int Sold { get; set; }

    // Tickets reserved for people who are checking out, until their hold expires.
    public int Held { get; set; }
}

/// <summary>A short reservation of tickets while a buyer checks out.</summary>
public class EventTicketHold
{
    public int EventTicketHoldID { get; set; }

    public int UserID { get; set; }

    public int EventTicketTypeID { get; set; }

    public int? OccurrenceID { get; set; }

    public int Quantity { get; set; }

    public DateTime ExpiresAt { get; set; }

    // Set when the hold was given back (expired or replaced) or turned into tickets.
    public DateTime? ReleasedAt { get; set; }

    public DateTime? ConsumedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Fee arithmetic for ticket sales. The platform keeps 6.5% of the price; the buyer pays the ticket price.</summary>
public static class TicketPricing
{
    public const decimal PlatformFeeRate = 0.065m;

    public static int PlatformFeeCents(int grossCents) =>
        (int)Math.Round(grossCents * PlatformFeeRate, MidpointRounding.AwayFromZero);

    public static int NetCents(int grossCents, int processorFeeCents = 0) =>
        Math.Max(grossCents - PlatformFeeCents(grossCents) - processorFeeCents, 0);

    /// <summary>Splits the processor's fee for a whole payment across its lines in proportion to each line's gross (largest remainder, so the parts add up exactly).</summary>
    public static int[] AllocateProcessorFee(int feeCents, IReadOnlyList<int> grossCents)
    {
        var parts = new int[grossCents.Count];
        var total = grossCents.Sum(g => (long)g);
        if (feeCents <= 0 || total <= 0)
        {
            return parts;
        }

        var remainders = new (long Remainder, int Index)[parts.Length];
        var given = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var exact = (long)feeCents * grossCents[i];
            parts[i] = (int)(exact / total);
            remainders[i] = (exact % total, i);
            given += parts[i];
        }

        foreach (var (_, index) in remainders.OrderByDescending(r => r.Remainder).ThenBy(r => r.Index).Take(feeCents - given))
        {
            parts[index]++;
        }

        return parts;
    }
}
