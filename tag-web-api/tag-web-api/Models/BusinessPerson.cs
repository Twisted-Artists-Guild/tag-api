// <copyright file="BusinessPerson.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

/// <summary>
/// A person connected to a business: a TAG member (UserID) or an external contact (name, email, phone). Ownership, employment and
/// roles are separate and none implies another, so one person can be an owner, an employee and an administrator at once.
/// </summary>
public class BusinessPerson
{
    public const int NameMaxLength = 200;
    public const int EmailMaxLength = 254;
    public const int PhoneMaxLength = 30;

    public int BusinessPersonID { get; set; }

    public int BusinessEntityID { get; set; }

    public int? UserID { get; set; }

    public string? DisplayName { get; set; }

    public string? Email { get; set; }

    public string? Phone { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public virtual ICollection<BusinessOwnership> Ownerships { get; set; } = new List<BusinessOwnership>();

    public virtual ICollection<BusinessEmployment> Employments { get; set; } = new List<BusinessEmployment>();

    public virtual ICollection<BusinessRole> Roles { get; set; } = new List<BusinessRole>();
}

public class BusinessOwnership
{
    public int BusinessOwnershipID { get; set; }

    public int BusinessPersonID { get; set; }

    public string Role { get; set; } = string.Empty;

    public decimal? OwnershipPercent { get; set; }

    public DateOnly EffectiveDate { get; set; }

    public DateOnly? EndDate { get; set; }
}

public class BusinessEmployment
{
    public int BusinessEmploymentID { get; set; }

    public int BusinessPersonID { get; set; }

    public string Status { get; set; } = "Active";

    public string? JobTitle { get; set; }

    public DateOnly? HireDate { get; set; }

    public DateOnly? EndDate { get; set; }
}

public class BusinessRole
{
    public int BusinessRoleID { get; set; }

    public int BusinessPersonID { get; set; }

    public string RoleCode { get; set; } = string.Empty;
}
