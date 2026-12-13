// <copyright file="BusinessPersonConfigurations.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class BusinessPersonConfiguration : IEntityTypeConfiguration<BusinessPerson>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<BusinessPerson> builder)
    {
        builder.ToTable("BusinessPeople");
        builder.HasKey(p => p.BusinessPersonID);
        builder.Property(p => p.DisplayName).HasMaxLength(BusinessPerson.NameMaxLength);
        builder.Property(p => p.Email).HasMaxLength(BusinessPerson.EmailMaxLength);
        builder.Property(p => p.Phone).HasMaxLength(BusinessPerson.PhoneMaxLength);
        builder.HasIndex(p => new { p.BusinessEntityID, p.UserID }).IsUnique();
        builder.HasOne<BusinessEntity>().WithMany().HasForeignKey(p => p.BusinessEntityID).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(p => p.Ownerships).WithOne().HasForeignKey(o => o.BusinessPersonID).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(p => p.Employments).WithOne().HasForeignKey(e => e.BusinessPersonID).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(p => p.Roles).WithOne().HasForeignKey(r => r.BusinessPersonID).OnDelete(DeleteBehavior.Cascade);
    }
}

public class BusinessOwnershipConfiguration : IEntityTypeConfiguration<BusinessOwnership>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<BusinessOwnership> builder)
    {
        builder.ToTable("BusinessOwnerships");
        builder.HasKey(o => o.BusinessOwnershipID);
        builder.Property(o => o.Role).IsRequired().HasMaxLength(50);
        builder.Property(o => o.OwnershipPercent).HasPrecision(5, 2);
    }
}

public class BusinessEmploymentConfiguration : IEntityTypeConfiguration<BusinessEmployment>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<BusinessEmployment> builder)
    {
        builder.ToTable("BusinessEmployments");
        builder.HasKey(e => e.BusinessEmploymentID);
        builder.Property(e => e.Status).IsRequired().HasMaxLength(20);
        builder.Property(e => e.JobTitle).HasMaxLength(100);
    }
}

public class BusinessRoleConfiguration : IEntityTypeConfiguration<BusinessRole>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<BusinessRole> builder)
    {
        builder.ToTable("BusinessRoles");
        builder.HasKey(r => r.BusinessRoleID);
        builder.Property(r => r.RoleCode).IsRequired().HasMaxLength(40);
        builder.HasIndex(r => new { r.BusinessPersonID, r.RoleCode }).IsUnique();
    }
}
