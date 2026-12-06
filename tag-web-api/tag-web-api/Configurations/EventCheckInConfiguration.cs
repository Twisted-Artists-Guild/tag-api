// <copyright file="EventCheckInConfiguration.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class EventCheckInConfiguration : IEntityTypeConfiguration<EventCheckIn>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<EventCheckIn> builder)
    {
        builder.ToTable("CheckIns");
        builder.HasKey(c => c.EventCheckInID);
        builder.Property(c => c.EventCheckInID).HasColumnName("CheckInID");
        builder.Property(c => c.DeviceInfo).HasMaxLength(200);
        builder.HasIndex(c => c.EventTicketID).IsUnique();
        builder.HasIndex(c => new { c.EventID, c.OccurrenceID });
    }
}
