// <copyright file="UserNotification.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

/// <summary>The kinds of event notification a person can get.</summary>
public static class NotificationKinds
{
    public const string TicketPurchased = "TicketPurchased";

    // The event went live (a published event, for the people who run it or its venue).
    public const string EventPublished = "EventPublished";

    public const string EventUpdated = "EventUpdated";

    public const string EventCancelled = "EventCancelled";

    public const string Reminder24h = "Reminder24h";

    public const string Reminder2h = "Reminder2h";

    public const string Reminder30m = "Reminder30m";

    // Moderation: sent to moderators when someone reports content (story #507), and when a report has been handled (story #508).
    public const string ContentReportNew = "ContentReportNew";
    public const string ContentReportHandled = "ContentReportHandled";

    // Sent to the person who reported content once a moderator has reviewed it (story #508).
    public const string ContentReportReviewed = "ContentReportReviewed";
    public const string FriendRequestReceived = "FriendRequestReceived";
    public const string FriendRequestAccepted = "FriendRequestAccepted";

    public static bool IsReminder(string kind) => kind is Reminder24h or Reminder2h or Reminder30m;
}

/// <summary>One thing a person has been told about an event. Plain text only; the site shows it escaped.</summary>
public class UserNotification
{
    public int UserNotificationID { get; set; }

    public int UserID { get; set; }

    [Required]
    [MaxLength(40)]
    public string Kind { get; set; } = string.Empty;

    public int? EventID { get; set; }

    public int? OccurrenceID { get; set; }

    // The ticket the notification links to, so it opens straight to it.
    public int? EventTicketID { get; set; }

    [Required]
    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    [Required]
    [MaxLength(1000)]
    public string Body { get; set; } = string.Empty;

    [MaxLength(300)]
    public string? Url { get; set; }

    // A map link to the venue.
    [MaxLength(500)]
    public string? DirectionsUrl { get; set; }

    // 0 normal, 1 high (reminders).
    public int Priority { get; set; }

    // Stays at the top of the list until this moment (the end of the event, for a reminder).
    public DateTime? PinnedUntil { get; set; }

    // Unique when set: stops the same notification being made twice.
    [MaxLength(200)]
    public string? DedupeKey { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? ReadAt { get; set; }

    [JsonIgnore]
    public Event? Event { get; set; }
}
