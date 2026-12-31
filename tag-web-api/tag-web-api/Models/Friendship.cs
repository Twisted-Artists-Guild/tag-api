// <copyright file="Friendship.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

/// <summary>
/// A friendship between two members. Pending while the addressee has not answered, Accepted afterwards. A rejected or cancelled
/// request, and a removed friend, delete the row.
/// </summary>
public class Friendship
{
    public const string Pending = "Pending";
    public const string Accepted = "Accepted";

    public int FriendshipID { get; set; }

    public int RequesterUserID { get; set; }

    public int AddresseeUserID { get; set; }

    public string Status { get; set; } = Pending;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? RespondedAt { get; set; }
}
