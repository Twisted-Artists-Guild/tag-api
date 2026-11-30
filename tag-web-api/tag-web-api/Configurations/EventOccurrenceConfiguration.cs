// <copyright file="EventOccurrenceConfiguration.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class EventOccurrenceConfiguration : IEntityTypeConfiguration<EventOccurrence>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<EventOccurrence> builder)
    {
        builder.ToTable("EventOccurrences");

        builder.HasKey(o => o.EventOccurrenceID);

        builder.Property(o => o.Status)
            .HasConversion<int>();

        // A date happens once per event.
        builder.HasIndex(o => new { o.EventID, o.OriginalStart })
            .IsUnique();

        builder.HasIndex(o => new { o.EventID, o.StartTime });

        builder.HasOne(o => o.Event)
            .WithMany()
            .HasForeignKey(o => o.EventID)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
