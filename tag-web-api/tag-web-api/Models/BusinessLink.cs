// <copyright file="BusinessLink.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

/// <summary>Links a business to an artist. Many to many: a business can operate several artists and an artist can have several businesses.</summary>
public class BusinessEntityArtist
{
    public const string BackfillSource = "backfill";

    public int BusinessEntityArtistID { get; set; }

    public int BusinessEntityID { get; set; }

    public int ArtistID { get; set; }

    public int? LinkedByUserID { get; set; }

    public string? Source { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Links a business to a venue. Many to many, like artists.</summary>
public class BusinessEntityVenue
{
    public int BusinessEntityVenueID { get; set; }

    public int BusinessEntityID { get; set; }

    public int VenueID { get; set; }

    public int? LinkedByUserID { get; set; }

    public string? Source { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
