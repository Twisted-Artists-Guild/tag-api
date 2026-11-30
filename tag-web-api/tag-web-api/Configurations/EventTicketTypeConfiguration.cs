// <copyright file="EventTicketTypeConfiguration.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class EventTicketTypeConfiguration : IEntityTypeConfiguration<EventTicketType>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<EventTicketType> builder)
    {
        builder.ToTable("EventTicketTypes");

        builder.HasKey(t => t.EventTicketTypeID);

        builder.Property(t => t.Name)
            .IsRequired()
            .HasMaxLength(EventTicketType.MaxNameLength);

        builder.Property(t => t.Description)
            .HasMaxLength(EventTicketType.MaxDescriptionLength);

        builder.Property(t => t.Visibility)
            .HasConversion<int>();

        builder.HasIndex(t => new { t.EventID, t.SortOrder });

        builder.HasOne(t => t.Event)
            .WithMany()
            .HasForeignKey(t => t.EventID)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
