// <copyright file="BusinessEntity.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

public static class BusinessStatuses
{
    public const string Active = "Active";
    public const string Inactive = "Inactive";
    public const string Dissolved = "Dissolved";
    public const string Suspended = "Suspended";
    public const string Other = "Other";

    public static readonly IReadOnlyList<string> All = new[] { Active, Inactive, Dissolved, Suspended, Other };
}

/// <summary>
/// A real-world business that operates artists and venues. Country, structure and tax identifiers are validated against the
/// country profile tables, so supporting a new country needs data, not code.
/// </summary>
public class BusinessEntity
{
    public const int NameMaxLength = 200;
    public const int StateMaxLength = 100;
    public const int ClassificationMaxLength = 100;
    public const int RegistrationNumberMaxLength = 100;

    public int BusinessEntityID { get; set; }

    public string LegalName { get; set; } = string.Empty;

    public string? PublicName { get; set; }

    public string? DbaName { get; set; }

    public string Country { get; set; } = string.Empty;

    public string? StateOrProvince { get; set; }

    public string StructureCode { get; set; } = string.Empty;

    public string? TaxClassification { get; set; }

    public string? RegistrationNumber { get; set; }

    public DateOnly? FormationDate { get; set; }

    public string Status { get; set; } = BusinessStatuses.Active;

    public string? PayeeName { get; set; }

    public string? PayeeType { get; set; }

    public string? PreferredPaymentMethod { get; set; }

    public string? SettlementCurrency { get; set; }

    /// <summary>The owner (a person of this business) designated to receive payments.</summary>
    public int? PaymentRecipientPersonID { get; set; }

    public int CreatedByUserID { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public virtual ICollection<BusinessTaxId> TaxIds { get; set; } = new List<BusinessTaxId>();
}

/// <summary>One tax identifier of a business. The value is stored encrypted; only the last four characters are readable.</summary>
public class BusinessTaxId
{
    public int BusinessTaxIdID { get; set; }

    public int BusinessEntityID { get; set; }

    public string TypeCode { get; set; } = string.Empty;

    public string? Region { get; set; }

    public string EncryptedValue { get; set; } = string.Empty;

    public string LastFour { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public virtual BusinessEntity? BusinessEntity { get; set; }
}

/// <summary>A business structure a country allows (LLC, Corporation (Federal) ...).</summary>
public class CountryBusinessProfile
{
    public int CountryBusinessProfileID { get; set; }

    public string Country { get; set; } = string.Empty;

    public string StructureCode { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public int SortOrder { get; set; }

    public bool IsActive { get; set; } = true;
}

/// <summary>A tax identifier a country uses, with the pattern its value must match.</summary>
public class CountryTaxIdType
{
    public int CountryTaxIdTypeID { get; set; }

    public string Country { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public string? ValidationRegex { get; set; }

    public string? Example { get; set; }

    public bool RequiresRegion { get; set; }

    public int SortOrder { get; set; }

    public bool IsActive { get; set; } = true;
}
