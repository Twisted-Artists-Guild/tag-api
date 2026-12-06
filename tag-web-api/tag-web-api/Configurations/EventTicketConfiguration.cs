// <copyright file="EventTicketConfiguration.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class EventTicketConfiguration : IEntityTypeConfiguration<EventTicket>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<EventTicket> builder)
    {
        builder.ToTable("EventTickets");
        builder.HasKey(t => t.EventTicketID);
        builder.Property(t => t.TicketCode).IsRequired().HasMaxLength(64);
        builder.Property(t => t.AttendeeName).HasMaxLength(200);
        builder.Property(t => t.TicketIdentifier).HasMaxLength(120);
        builder.Property(t => t.Status).HasConversion<int>();
        builder.HasIndex(t => t.TicketCode).IsUnique();
        builder.HasIndex(t => t.TicketIdentifier).IsUnique();
        builder.HasIndex(t => t.OwnerUserID);
        builder.HasIndex(t => new { t.EventID, t.OccurrenceID });
        builder.HasOne(t => t.Event).WithMany().HasForeignKey(t => t.EventID).OnDelete(DeleteBehavior.Restrict);
    }
}

public class EventTicketTransactionConfiguration : IEntityTypeConfiguration<EventTicketTransaction>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<EventTicketTransaction> builder)
    {
        builder.ToTable("EventTicketTransactions");
        builder.HasKey(t => t.EventTicketTransactionID);
        builder.Property(t => t.OwnerType).IsRequired().HasMaxLength(16);
        builder.HasIndex(t => t.OrderID);
        builder.HasIndex(t => t.EventID);
    }
}

public class EventTicketInventoryConfiguration : IEntityTypeConfiguration<EventTicketInventory>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<EventTicketInventory> builder)
    {
        builder.ToTable("EventTicketInventory");
        builder.HasKey(i => i.EventTicketInventoryID);
        builder.HasIndex(i => new { i.EventTicketTypeID, i.OccurrenceID });
    }
}

public class EventTicketHoldConfiguration : IEntityTypeConfiguration<EventTicketHold>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<EventTicketHold> builder)
    {
        builder.ToTable("EventTicketHolds");
        builder.HasKey(h => h.EventTicketHoldID);
        builder.HasIndex(h => h.UserID);
        builder.HasIndex(h => h.ExpiresAt);
    }
}
