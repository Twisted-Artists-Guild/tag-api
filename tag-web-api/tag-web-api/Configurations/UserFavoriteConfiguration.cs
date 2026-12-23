// <copyright file="UserFavoriteConfiguration.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class UserFavoriteConfiguration : IEntityTypeConfiguration<UserFavorite>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<UserFavorite> builder)
    {
        builder.ToTable("UserFavorites");
        builder.HasKey(f => f.UserFavoriteID);
        builder.Property(f => f.TargetType).HasMaxLength(20).IsRequired();
        builder.Property(f => f.FavoriteDate).HasDefaultValueSql("now()");
        builder.HasIndex(f => new { f.UserID, f.TargetType, f.TargetID }).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(f => f.UserID).OnDelete(DeleteBehavior.Cascade);
    }
}
