// <copyright file="TicketPayment.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

public enum TicketPaymentStatus
{
    Created = 0,
    Fulfilled = 1,
    Refunded = 2,
}

public enum LedgerPostStatus
{
    NotNeeded = 0,
    Pending = 1,
    Posted = 2,
    Failed = 3,
}

/// <summary>A payment started for a ticket order. The amount is the one the server worked out, never one the browser sent.</summary>
public class TicketPayment
{
    public int TicketPaymentID { get; set; }

    public int UserID { get; set; }

    public string PaymentIntentID { get; set; } = string.Empty;

    public int AmountCents { get; set; }

    public string Currency { get; set; } = "usd";

    public TicketPaymentStatus Status { get; set; } = TicketPaymentStatus.Created;

    public int? OrderID { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? FulfilledAt { get; set; }

    public LedgerPostStatus LedgerStatus { get; set; } = LedgerPostStatus.NotNeeded;

    public string? LedgerError { get; set; }

    public int LedgerAttempts { get; set; }
}
