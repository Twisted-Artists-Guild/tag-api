// <copyright file="BusinessPeopleValidator.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Services;

using System.Text.RegularExpressions;
using TAGWEBAPI.Models;

/// <summary>Rules for the people of a business. Each method returns error messages; an empty list means valid.</summary>
public static class BusinessPeopleValidator
{
    public const string AdministratorRole = "ADMINISTRATOR";

    public static readonly IReadOnlyList<string> OwnershipRoles = new[]
    {
        "Business Owner", "Partner", "Shareholder", "Member", "Managing Member", "Corporate Officer",
    };

    public static readonly IReadOnlyList<string> EmploymentStatuses = new[] { "Active", "Inactive", "Pending", "Former" };

    public static readonly IReadOnlyList<string> RoleCodes = new[]
    {
        AdministratorRole, "MANAGER", "AUTHORIZED_REPRESENTATIVE", "OFFICER", "DIRECTOR", "CONTRACTOR", "EMPLOYEE",
        "BOOKING_MANAGER", "VENUE_MANAGER", "FINANCIAL_MANAGER", "OTHER",
    };

    public const int JobTitleMaxLength = 100;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex EmailPattern = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex PhonePattern = new(@"^\+?[0-9 ().\-]{7,30}$", RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>True when an ownership still counts today: no end date, or one that has not passed.</summary>
    public static bool IsActive(DateOnly? endDate, DateOnly today) => endDate == null || endDate >= today;

    public static List<string> ValidateContact(string? displayName, string? email, string? phone)
    {
        var errors = new List<string>();
        var name = displayName?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            errors.Add("Name is required.");
        }
        else if (name.Length > BusinessPerson.NameMaxLength)
        {
            errors.Add($"Name must be {BusinessPerson.NameMaxLength} characters or fewer.");
        }

        var mail = email?.Trim() ?? string.Empty;
        if (mail.Length > 0 && (mail.Length > BusinessPerson.EmailMaxLength || !EmailPattern.IsMatch(mail)))
        {
            errors.Add("Email is not valid.");
        }

        var number = phone?.Trim() ?? string.Empty;
        if (number.Length > 0 && !PhonePattern.IsMatch(number))
        {
            errors.Add("Phone number is not valid.");
        }

        return errors;
    }

    /// <param name="otherActivePercent">Percentages of the other active owners of the same business.</param>
    public static List<string> ValidateOwnership(string? role, decimal? percent, DateOnly? effectiveDate, DateOnly? endDate, decimal otherActivePercent, DateOnly today)
    {
        var errors = new List<string>();
        if (!OwnershipRoles.Contains(role ?? string.Empty))
        {
            errors.Add("Ownership role is not valid.");
        }

        if (percent is < 0 or > 100)
        {
            errors.Add("Ownership percentage must be between 0 and 100.");
        }
        else if (percent != null && IsActive(endDate, today) && otherActivePercent + percent > 100)
        {
            errors.Add("Active ownership percentages cannot add up to more than 100.");
        }

        if (effectiveDate == null)
        {
            errors.Add("Effective date is required.");
        }
        else if (endDate != null && endDate < effectiveDate)
        {
            errors.Add("End date cannot be before the effective date.");
        }

        return errors;
    }

    public static List<string> ValidateEmployment(string? status, string? jobTitle, DateOnly? hireDate, DateOnly? endDate)
    {
        var errors = new List<string>();
        if (!EmploymentStatuses.Contains(status ?? string.Empty))
        {
            errors.Add("Employment status is not valid.");
        }

        if ((jobTitle?.Trim().Length ?? 0) > JobTitleMaxLength)
        {
            errors.Add($"Job title must be {JobTitleMaxLength} characters or fewer.");
        }

        if (hireDate != null && endDate != null && endDate < hireDate)
        {
            errors.Add("End date cannot be before the hire date.");
        }

        return errors;
    }

    /// <summary>Upper-cases and de-duplicates role codes. Returns null when one is unknown.</summary>
    public static List<string>? NormalizeRoles(IEnumerable<string?>? codes)
    {
        var result = new List<string>();
        foreach (var code in codes ?? Array.Empty<string?>())
        {
            var normalized = (code ?? string.Empty).Trim().ToUpperInvariant();
            if (!RoleCodes.Contains(normalized))
            {
                return null;
            }

            if (!result.Contains(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }
}
