// <copyright file="BusinessLinkConfigurations.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class BusinessEntityArtistConfiguration : IEntityTypeConfiguration<BusinessEntityArtist>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<BusinessEntityArtist> builder)
    {
        builder.ToTable("BusinessEntityArtists");
        builder.HasKey(l => l.BusinessEntityArtistID);
        builder.Property(l => l.Source).HasMaxLength(20);
        builder.HasIndex(l => new { l.BusinessEntityID, l.ArtistID }).IsUnique();
        builder.HasIndex(l => l.ArtistID);
        builder.HasOne<BusinessEntity>().WithMany().HasForeignKey(l => l.BusinessEntityID).OnDelete(DeleteBehavior.Cascade);
    }
}

public class BusinessEntityVenueConfiguration : IEntityTypeConfiguration<BusinessEntityVenue>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<BusinessEntityVenue> builder)
    {
        builder.ToTable("BusinessEntityVenues");
        builder.HasKey(l => l.BusinessEntityVenueID);
        builder.Property(l => l.Source).HasMaxLength(20);
        builder.HasIndex(l => new { l.BusinessEntityID, l.VenueID }).IsUnique();
        builder.HasIndex(l => l.VenueID);
        builder.HasOne<BusinessEntity>().WithMany().HasForeignKey(l => l.BusinessEntityID).OnDelete(DeleteBehavior.Cascade);
    }
}
