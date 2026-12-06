// <copyright file="UserNotificationConfiguration.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class UserNotificationConfiguration : IEntityTypeConfiguration<UserNotification>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<UserNotification> builder)
    {
        builder.ToTable("UserNotifications");
        builder.HasKey(n => n.UserNotificationID);
        builder.Property(n => n.Kind).IsRequired().HasMaxLength(40);
        builder.Property(n => n.Title).IsRequired().HasMaxLength(200);
        builder.Property(n => n.Body).IsRequired().HasMaxLength(1000);
        builder.Property(n => n.Url).HasMaxLength(300);
        builder.Property(n => n.DirectionsUrl).HasMaxLength(500);
        builder.Property(n => n.DedupeKey).HasMaxLength(200);
        builder.HasIndex(n => n.DedupeKey).IsUnique().HasFilter("\"DedupeKey\" IS NOT NULL");
        builder.HasIndex(n => new { n.UserID, n.CreatedAt });
        builder.HasOne(n => n.Event).WithMany().HasForeignKey(n => n.EventID).OnDelete(DeleteBehavior.Cascade);
    }
}
