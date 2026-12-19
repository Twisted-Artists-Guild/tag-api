// <copyright file="BusinessConfigurations.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TAGWEBAPI.Models.Configurations;

public class BusinessEntityConfiguration : IEntityTypeConfiguration<BusinessEntity>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<BusinessEntity> builder)
    {
        builder.ToTable("BusinessEntities");
        builder.HasKey(b => b.BusinessEntityID);
        builder.Property(b => b.LegalName).IsRequired().HasMaxLength(BusinessEntity.NameMaxLength);
        builder.Property(b => b.PublicName).HasMaxLength(BusinessEntity.NameMaxLength);
        builder.Property(b => b.DbaName).HasMaxLength(BusinessEntity.NameMaxLength);
        builder.Property(b => b.Country).IsRequired().HasMaxLength(2);
        builder.Property(b => b.StateOrProvince).HasMaxLength(BusinessEntity.StateMaxLength);
        builder.Property(b => b.StructureCode).IsRequired().HasMaxLength(40);
        builder.Property(b => b.TaxClassification).HasMaxLength(BusinessEntity.ClassificationMaxLength);
        builder.Property(b => b.RegistrationNumber).HasMaxLength(BusinessEntity.RegistrationNumberMaxLength);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(20);
        builder.Property(b => b.PayeeName).HasMaxLength(BusinessEntity.NameMaxLength);
        builder.Property(b => b.PayeeType).HasMaxLength(20);
        builder.Property(b => b.PreferredPaymentMethod).HasMaxLength(30);
        builder.Property(b => b.SettlementCurrency).HasMaxLength(3);
        builder.HasIndex(b => b.CreatedByUserID);
        builder.HasMany(b => b.TaxIds).WithOne(t => t.BusinessEntity).HasForeignKey(t => t.BusinessEntityID).OnDelete(DeleteBehavior.Cascade);
    }
}

public class BusinessTaxIdConfiguration : IEntityTypeConfiguration<BusinessTaxId>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<BusinessTaxId> builder)
    {
        builder.ToTable("BusinessTaxIds");
        builder.HasKey(t => t.BusinessTaxIdID);
        builder.Property(t => t.TypeCode).IsRequired().HasMaxLength(40);
        builder.Property(t => t.Region).HasMaxLength(10);
        builder.Property(t => t.EncryptedValue).IsRequired();
        builder.Property(t => t.LastFour).IsRequired().HasMaxLength(4);
    }
}

public class CountryBusinessProfileConfiguration : IEntityTypeConfiguration<CountryBusinessProfile>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<CountryBusinessProfile> builder)
    {
        builder.ToTable("CountryBusinessProfiles");
        builder.HasKey(p => p.CountryBusinessProfileID);
        builder.Property(p => p.Country).IsRequired().HasMaxLength(2);
        builder.Property(p => p.StructureCode).IsRequired().HasMaxLength(40);
        builder.Property(p => p.Label).IsRequired().HasMaxLength(100);
        builder.HasIndex(p => new { p.Country, p.StructureCode }).IsUnique();
    }
}

public class CountryTaxIdTypeConfiguration : IEntityTypeConfiguration<CountryTaxIdType>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<CountryTaxIdType> builder)
    {
        builder.ToTable("CountryTaxIdTypes");
        builder.HasKey(t => t.CountryTaxIdTypeID);
        builder.Property(t => t.Country).IsRequired().HasMaxLength(2);
        builder.Property(t => t.Code).IsRequired().HasMaxLength(40);
        builder.Property(t => t.Label).IsRequired().HasMaxLength(100);
        builder.Property(t => t.ValidationRegex).HasMaxLength(200);
        builder.Property(t => t.Example).HasMaxLength(50);
        builder.HasIndex(t => new { t.Country, t.Code }).IsUnique();
    }
}
