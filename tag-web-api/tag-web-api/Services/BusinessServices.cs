// <copyright file="BusinessServices.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Services;

using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using TAGWEBAPI.Models;

/// <summary>Encrypts tax identifiers before they are stored. The key ring is the one ASP.NET Data Protection already manages.</summary>
public class BusinessTaxIdProtector
{
    private const string Purpose = "TAG.BusinessTaxId.v1";
    private readonly IDataProtector protector;

    public BusinessTaxIdProtector(IDataProtectionProvider provider)
    {
        this.protector = provider.CreateProtector(Purpose);
    }

    public string Protect(string value) => this.protector.Protect(value);

    public string Unprotect(string protectedValue) => this.protector.Unprotect(protectedValue);

    /// <summary>The last four letters or digits, so a masked value can be shown without decrypting.</summary>
    public static string LastFour(string value)
    {
        var compact = new string(value.Where(char.IsLetterOrDigit).ToArray());
        return compact.Length <= 4 ? compact : compact[^4..];
    }
}

public record TaxIdInput(string? TypeCode, string? Region, string? Value);

/// <summary>
/// Checks a business against its country profile: a known country, a structure that country allows, and tax identifiers
/// that exist for the country and match their pattern. Returns field errors; an empty list means valid.
/// </summary>
public static class BusinessValidator
{
    public static readonly IReadOnlyList<string> PayeeTypes = new[] { "Individual", "Business" };

    public static readonly IReadOnlyList<string> PaymentMethods = new[] { "BANK_TRANSFER", "CHECK", "WIRE", "PAYPAL", "OTHER" };

    public static readonly IReadOnlyList<string> Currencies = new[] { "USD", "CAD" };

    /// <summary>Checks the payment preferences that do not need the database. Empty values mean "not set" and are valid.</summary>
    public static List<string> ValidatePayment(string? payeeName, string? payeeType, string? method, string? currency)
    {
        var errors = new List<string>();
        CheckLength(errors, payeeName, BusinessEntity.NameMaxLength, "Payee name");
        if (!string.IsNullOrWhiteSpace(payeeType) && !PayeeTypes.Contains(payeeType.Trim()))
        {
            errors.Add("Payee type is not valid.");
        }

        if (!string.IsNullOrWhiteSpace(method) && !PaymentMethods.Contains(method.Trim().ToUpperInvariant()))
        {
            errors.Add("Payment method is not valid.");
        }

        if (!string.IsNullOrWhiteSpace(currency) && !Currencies.Contains(currency.Trim().ToUpperInvariant()))
        {
            errors.Add("Settlement currency is not supported.");
        }

        return errors;
    }

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex RegionPattern = new("^[A-Za-z]{2,3}$", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex CountryPattern = new("^[A-Za-z]{2}$", RegexOptions.CultureInvariant, RegexTimeout);

    public static string NormalizeCountry(string? country) => (country ?? string.Empty).Trim().ToUpperInvariant();

    public static string NormalizeCode(string? code) => (code ?? string.Empty).Trim().ToUpperInvariant();

    public static List<string> Validate(
        BusinessEntity business,
        IEnumerable<TaxIdInput> taxIds,
        IReadOnlyCollection<CountryBusinessProfile> structures,
        IReadOnlyCollection<CountryTaxIdType> taxTypes)
    {
        var errors = new List<string>();
        var country = NormalizeCountry(business.Country);

        if (string.IsNullOrWhiteSpace(business.LegalName))
        {
            errors.Add("Legal name is required.");
        }
        else if (business.LegalName.Trim().Length > BusinessEntity.NameMaxLength)
        {
            errors.Add($"Legal name must be {BusinessEntity.NameMaxLength} characters or fewer.");
        }

        CheckLength(errors, business.PublicName, BusinessEntity.NameMaxLength, "Public name");
        CheckLength(errors, business.DbaName, BusinessEntity.NameMaxLength, "DBA name");
        CheckLength(errors, business.StateOrProvince, BusinessEntity.StateMaxLength, "State or province");
        CheckLength(errors, business.TaxClassification, BusinessEntity.ClassificationMaxLength, "Tax classification");
        CheckLength(errors, business.RegistrationNumber, BusinessEntity.RegistrationNumberMaxLength, "Registration number");

        if (!BusinessStatuses.All.Contains(business.Status))
        {
            errors.Add("Status is not valid.");
        }

        if (!CountryPattern.IsMatch(country) || !structures.Any(s => s.Country == country && s.IsActive))
        {
            errors.Add("Country is not supported.");
            return errors;
        }

        if (!structures.Any(s => s.Country == country && s.IsActive && s.StructureCode == NormalizeCode(business.StructureCode)))
        {
            errors.Add("Business structure is not valid for this country.");
        }

        var seen = new HashSet<string>();
        foreach (var taxId in taxIds)
        {
            var code = NormalizeCode(taxId.TypeCode);
            var type = taxTypes.FirstOrDefault(t => t.Country == country && t.IsActive && t.Code == code);
            if (type == null)
            {
                errors.Add($"Tax identifier '{taxId.TypeCode}' is not valid for this country.");
                continue;
            }

            var region = string.IsNullOrWhiteSpace(taxId.Region) ? null : taxId.Region.Trim().ToUpperInvariant();
            if (type.RequiresRegion && region == null)
            {
                errors.Add($"{type.Label} needs a province or state.");
            }
            else if (region != null && (!type.RequiresRegion || !RegionPattern.IsMatch(region)))
            {
                errors.Add($"{type.Label} has an invalid region.");
            }

            if (!seen.Add($"{code}|{region}"))
            {
                errors.Add($"{type.Label} is listed more than once.");
            }

            var value = (taxId.Value ?? string.Empty).Trim();
            if (value.Length == 0 || value.Length > 50 || !MatchesPattern(type, value))
            {
                errors.Add($"{type.Label} is not in a valid format.");
            }
        }

        return errors;
    }

    private static bool MatchesPattern(CountryTaxIdType type, string value)
    {
        if (string.IsNullOrEmpty(type.ValidationRegex))
        {
            return true;
        }

        try
        {
            return Regex.IsMatch(value, type.ValidationRegex, RegexOptions.CultureInvariant, RegexTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void CheckLength(List<string> errors, string? value, int max, string label)
    {
        if (value != null && value.Trim().Length > max)
        {
            errors.Add($"{label} must be {max} characters or fewer.");
        }
    }
}
