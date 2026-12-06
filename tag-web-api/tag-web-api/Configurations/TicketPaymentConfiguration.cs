// <copyright file="TicketPaymentConfiguration.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class TicketPaymentConfiguration : IEntityTypeConfiguration<TicketPayment>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<TicketPayment> builder)
    {
        builder.ToTable("TicketPayments");
        builder.HasKey(p => p.TicketPaymentID);
        builder.Property(p => p.PaymentIntentID).HasMaxLength(100).IsRequired();
        builder.Property(p => p.Currency).HasMaxLength(3).IsRequired();
        builder.Property(p => p.LedgerError).HasMaxLength(500);
        builder.HasIndex(p => p.PaymentIntentID).IsUnique();
        builder.HasIndex(p => new { p.UserID, p.Status });
    }
}
