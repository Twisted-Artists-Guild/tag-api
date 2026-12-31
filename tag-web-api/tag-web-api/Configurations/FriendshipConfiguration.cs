// <copyright file="FriendshipConfiguration.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class FriendshipConfiguration : IEntityTypeConfiguration<Friendship>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<Friendship> builder)
    {
        builder.ToTable("Friendships");
        builder.HasKey(f => f.FriendshipID);
        builder.Property(f => f.Status).HasMaxLength(20).IsRequired();
        builder.Property(f => f.CreatedAt).HasDefaultValueSql("now()");
        builder.HasIndex(f => new { f.AddresseeUserID, f.Status, f.CreatedAt });
        builder.HasIndex(f => new { f.RequesterUserID, f.Status, f.CreatedAt });
        builder.HasOne<User>().WithMany().HasForeignKey(f => f.RequesterUserID).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(f => f.AddresseeUserID).OnDelete(DeleteBehavior.Cascade);
    }
}
