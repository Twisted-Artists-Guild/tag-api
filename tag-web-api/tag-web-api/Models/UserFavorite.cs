// <copyright file="UserFavorite.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

/// <summary>A member's favorite artist, listing, venue or event. One row per member per item.</summary>
public class UserFavorite
{
    public const string Artist = "Artist";
    public const string Listing = "Listing";
    public const string Venue = "Venue";
    public const string Event = "Event";

    public static readonly IReadOnlyList<string> TargetTypes = new[] { Artist, Listing, Venue, Event };

    public int UserFavoriteID { get; set; }

    public int UserID { get; set; }

    public string TargetType { get; set; } = string.Empty;

    public int TargetID { get; set; }

    public DateTime FavoriteDate { get; set; } = DateTime.UtcNow;

    /// <summary>The canonical spelling of a target type (any case accepted), or null when it is not a favorite-able type.</summary>
    public static string? NormalizeTargetType(string? value) =>
        TargetTypes.FirstOrDefault(type => string.Equals(type, value?.Trim(), StringComparison.OrdinalIgnoreCase));
}
