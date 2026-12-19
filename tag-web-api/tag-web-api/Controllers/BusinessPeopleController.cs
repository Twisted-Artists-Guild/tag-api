// <copyright file="BusinessPeopleController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using TAGWEBAPI.Services;

namespace TAGWEBAPI.Controllers;

/// <summary>
/// The owners, employees and administrative roles of a business. Only people who can manage the business may use these endpoints;
/// everyone else gets 404. Members are shown by name only, never by email or phone.
/// </summary>
[ApiController]
[Route("api/Business/{businessId:int}/people")]
[Authorize]
public class BusinessPeopleController : ControllerBase
{
    private readonly TAGDBContext context;
    private readonly TimeProvider time;

    public BusinessPeopleController(TAGDBContext context, TimeProvider time)
    {
        this.context = context;
        this.time = time;
    }

    private DateOnly Today => DateOnly.FromDateTime(this.time.GetUtcNow().UtcDateTime);

    [HttpGet]
    public async Task<ActionResult<BusinessPeopleDto>> List(int businessId)
    {
        if (await this.DenyAsync(businessId) is { } denied)
        {
            return denied;
        }

        var people = await this.context.BusinessPeople.AsNoTracking()
            .Include(p => p.Ownerships).Include(p => p.Employments).Include(p => p.Roles)
            .Where(p => p.BusinessEntityID == businessId)
            .OrderBy(p => p.BusinessPersonID)
            .ToListAsync();
        return this.Ok(new BusinessPeopleDto(
            await this.ToDtosAsync(people),
            BusinessPeopleValidator.OwnershipRoles,
            BusinessPeopleValidator.EmploymentStatuses,
            BusinessPeopleValidator.RoleCodes));
    }

    /// <summary>Adds a TAG member (by user id) or an external contact (name, email, phone).</summary>
    [HttpPost]
    public async Task<ActionResult<BusinessPersonDto>> Add(int businessId, [FromBody] AddBusinessPersonRequest? request)
    {
        if (await this.DenyAsync(businessId) is { } denied)
        {
            return denied;
        }

        if (request == null)
        {
            return this.BadRequest(new { message = "A person is required." });
        }

        var person = new BusinessPerson { BusinessEntityID = businessId };
        if (request.UserId is int memberId)
        {
            if (!await this.context.Users.AnyAsync(u => u.UserID == memberId))
            {
                return this.BadRequest(new { message = "That member does not exist." });
            }

            if (await this.context.BusinessPeople.AnyAsync(p => p.BusinessEntityID == businessId && p.UserID == memberId))
            {
                return this.BadRequest(new { message = "That member is already listed for this business." });
            }

            person.UserID = memberId;
        }
        else
        {
            var errors = BusinessPeopleValidator.ValidateContact(request.DisplayName, request.Email, request.Phone);
            if (errors.Count > 0)
            {
                return this.BadRequest(new { message = string.Join(" ", errors) });
            }

            ApplyContact(person, request.DisplayName, request.Email, request.Phone);
        }

        this.context.BusinessPeople.Add(person);
        await this.context.SaveChangesAsync();
        return this.CreatedAtAction(nameof(this.List), new { businessId }, (await this.ToDtosAsync(new[] { person }))[0]);
    }

    /// <summary>Edits an external contact. Members' details belong to their own account.</summary>
    [HttpPut("{personId:int}")]
    public async Task<ActionResult<BusinessPersonDto>> UpdateContact(int businessId, int personId, [FromBody] AddBusinessPersonRequest? request)
    {
        if (await this.DenyAsync(businessId) is { } denied)
        {
            return denied;
        }

        var person = await this.LoadPersonAsync(businessId, personId);
        if (person == null)
        {
            return this.NotFound();
        }

        if (person.UserID != null)
        {
            return this.BadRequest(new { message = "A member's details come from their account." });
        }

        var errors = BusinessPeopleValidator.ValidateContact(request?.DisplayName, request?.Email, request?.Phone);
        if (errors.Count > 0)
        {
            return this.BadRequest(new { message = string.Join(" ", errors) });
        }

        ApplyContact(person, request!.DisplayName, request.Email, request.Phone);
        person.UpdatedAt = DateTime.UtcNow;
        await this.context.SaveChangesAsync();
        return this.Ok((await this.ToDtosAsync(new[] { person }))[0]);
    }

    /// <summary>Removes a person and all of their ownership, employment and roles.</summary>
    [HttpDelete("{personId:int}")]
    public async Task<IActionResult> Remove(int businessId, int personId)
    {
        if (await this.DenyAsync(businessId) is { } denied)
        {
            return denied;
        }

        var person = await this.LoadPersonAsync(businessId, personId);
        if (person == null)
        {
            return this.NotFound();
        }

        await this.ClearRecipientAsync(businessId, personId);
        this.context.BusinessPeople.Remove(person);
        await this.context.SaveChangesAsync();
        return this.NoContent();
    }

    [HttpPost("{personId:int}/ownerships")]
    public Task<ActionResult<BusinessPersonDto>> AddOwnership(int businessId, int personId, [FromBody] OwnershipRequest? request) =>
        this.SaveOwnershipAsync(businessId, personId, null, request);

    [HttpPut("{personId:int}/ownerships/{ownershipId:int}")]
    public Task<ActionResult<BusinessPersonDto>> UpdateOwnership(int businessId, int personId, int ownershipId, [FromBody] OwnershipRequest? request) =>
        this.SaveOwnershipAsync(businessId, personId, ownershipId, request);

    [HttpDelete("{personId:int}/ownerships/{ownershipId:int}")]
    public async Task<ActionResult<BusinessPersonDto>> RemoveOwnership(int businessId, int personId, int ownershipId)
    {
        if (await this.DenyAsync(businessId) is { } denied)
        {
            return denied;
        }

        var person = await this.LoadPersonAsync(businessId, personId);
        var ownership = person?.Ownerships.FirstOrDefault(o => o.BusinessOwnershipID == ownershipId);
        if (person == null || ownership == null)
        {
            return this.NotFound();
        }

        person.Ownerships.Remove(ownership);
        this.context.BusinessOwnerships.Remove(ownership);
        if (person.Ownerships.Count == 0)
        {
            await this.ClearRecipientAsync(businessId, personId);
        }

        await this.context.SaveChangesAsync();
        return this.Ok((await this.ToDtosAsync(new[] { person }))[0]);
    }

    [HttpPost("{personId:int}/employments")]
    public Task<ActionResult<BusinessPersonDto>> AddEmployment(int businessId, int personId, [FromBody] EmploymentRequest? request) =>
        this.SaveEmploymentAsync(businessId, personId, null, request);

    [HttpPut("{personId:int}/employments/{employmentId:int}")]
    public Task<ActionResult<BusinessPersonDto>> UpdateEmployment(int businessId, int personId, int employmentId, [FromBody] EmploymentRequest? request) =>
        this.SaveEmploymentAsync(businessId, personId, employmentId, request);

    [HttpDelete("{personId:int}/employments/{employmentId:int}")]
    public async Task<ActionResult<BusinessPersonDto>> RemoveEmployment(int businessId, int personId, int employmentId)
    {
        if (await this.DenyAsync(businessId) is { } denied)
        {
            return denied;
        }

        var person = await this.LoadPersonAsync(businessId, personId);
        var employment = person?.Employments.FirstOrDefault(e => e.BusinessEmploymentID == employmentId);
        if (person == null || employment == null)
        {
            return this.NotFound();
        }

        person.Employments.Remove(employment);
        this.context.BusinessEmployments.Remove(employment);
        await this.context.SaveChangesAsync();
        return this.Ok((await this.ToDtosAsync(new[] { person }))[0]);
    }

    /// <summary>Replaces the administrative roles of a person with the codes sent. Only TAG members can be administrators.</summary>
    [HttpPut("{personId:int}/roles")]
    public async Task<ActionResult<BusinessPersonDto>> SetRoles(int businessId, int personId, [FromBody] RolesRequest? request)
    {
        if (await this.DenyAsync(businessId) is { } denied)
        {
            return denied;
        }

        var person = await this.LoadPersonAsync(businessId, personId);
        if (person == null)
        {
            return this.NotFound();
        }

        var codes = BusinessPeopleValidator.NormalizeRoles(request?.Roles);
        if (codes == null)
        {
            return this.BadRequest(new { message = "A role is not valid." });
        }

        if (person.UserID == null && codes.Contains(BusinessPeopleValidator.AdministratorRole))
        {
            return this.BadRequest(new { message = "Only TAG members can be administrators." });
        }

        foreach (var removed in person.Roles.Where(r => !codes.Contains(r.RoleCode)).ToList())
        {
            person.Roles.Remove(removed);
            this.context.BusinessRoles.Remove(removed);
        }

        foreach (var code in codes.Where(c => person.Roles.All(r => r.RoleCode != c)))
        {
            person.Roles.Add(new BusinessRole { RoleCode = code });
        }

        await this.context.SaveChangesAsync();
        return this.Ok((await this.ToDtosAsync(new[] { person }))[0]);
    }

    // A person who is no longer an owner cannot stay the designated payment recipient.
    private async Task ClearRecipientAsync(int businessId, int personId)
    {
        var business = await this.context.BusinessEntities.FirstOrDefaultAsync(b => b.BusinessEntityID == businessId && b.PaymentRecipientPersonID == personId);
        if (business != null)
        {
            business.PaymentRecipientPersonID = null;
        }
    }

    private static void ApplyContact(BusinessPerson person, string? name, string? email, string? phone)
    {
        person.DisplayName = name!.Trim();
        person.Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        person.Phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
    }

    // 404 for signed-in callers who cannot manage the business, so its existence is not revealed.
    private async Task<ActionResult?> DenyAsync(int businessId)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        var exists = await this.context.BusinessEntities.AnyAsync(b => b.BusinessEntityID == businessId);
        return exists && await BusinessAccess.CanManageAsync(this.context, businessId, userId.Value) ? null : this.NotFound();
    }

    private Task<BusinessPerson?> LoadPersonAsync(int businessId, int personId) =>
        this.context.BusinessPeople.Include(p => p.Ownerships).Include(p => p.Employments).Include(p => p.Roles)
            .FirstOrDefaultAsync(p => p.BusinessEntityID == businessId && p.BusinessPersonID == personId);

    private async Task<ActionResult<BusinessPersonDto>> SaveOwnershipAsync(int businessId, int personId, int? ownershipId, OwnershipRequest? request)
    {
        if (await this.DenyAsync(businessId) is { } denied)
        {
            return denied;
        }

        var person = await this.LoadPersonAsync(businessId, personId);
        var ownership = ownershipId == null ? new BusinessOwnership() : person?.Ownerships.FirstOrDefault(o => o.BusinessOwnershipID == ownershipId);
        if (person == null || ownership == null)
        {
            return this.NotFound();
        }

        if (request == null)
        {
            return this.BadRequest(new { message = "An ownership is required." });
        }

        var today = this.Today;
        var others = await this.context.BusinessOwnerships.AsNoTracking()
            .Where(o => o.BusinessOwnershipID != (ownershipId ?? 0)
                && this.context.BusinessPeople.Any(p => p.BusinessPersonID == o.BusinessPersonID && p.BusinessEntityID == businessId))
            .ToListAsync();
        var otherActive = others.Where(o => BusinessPeopleValidator.IsActive(o.EndDate, today)).Sum(o => o.OwnershipPercent ?? 0);
        var errors = BusinessPeopleValidator.ValidateOwnership(request.Role?.Trim(), request.OwnershipPercent, request.EffectiveDate, request.EndDate, otherActive, today);
        if (errors.Count > 0)
        {
            return this.BadRequest(new { message = string.Join(" ", errors) });
        }

        ownership.Role = request.Role!.Trim();
        ownership.OwnershipPercent = request.OwnershipPercent;
        ownership.EffectiveDate = request.EffectiveDate!.Value;
        ownership.EndDate = request.EndDate;
        if (ownershipId == null)
        {
            person.Ownerships.Add(ownership);
        }

        await this.context.SaveChangesAsync();
        return this.Ok((await this.ToDtosAsync(new[] { person }))[0]);
    }

    private async Task<ActionResult<BusinessPersonDto>> SaveEmploymentAsync(int businessId, int personId, int? employmentId, EmploymentRequest? request)
    {
        if (await this.DenyAsync(businessId) is { } denied)
        {
            return denied;
        }

        var person = await this.LoadPersonAsync(businessId, personId);
        var employment = employmentId == null ? new BusinessEmployment() : person?.Employments.FirstOrDefault(e => e.BusinessEmploymentID == employmentId);
        if (person == null || employment == null)
        {
            return this.NotFound();
        }

        if (request == null)
        {
            return this.BadRequest(new { message = "An employment is required." });
        }

        var errors = BusinessPeopleValidator.ValidateEmployment(request.Status?.Trim(), request.JobTitle, request.HireDate, request.EndDate);
        if (errors.Count > 0)
        {
            return this.BadRequest(new { message = string.Join(" ", errors) });
        }

        employment.Status = request.Status!.Trim();
        employment.JobTitle = string.IsNullOrWhiteSpace(request.JobTitle) ? null : request.JobTitle.Trim();
        employment.HireDate = request.HireDate;
        employment.EndDate = request.EndDate;
        if (employmentId == null)
        {
            person.Employments.Add(employment);
        }

        await this.context.SaveChangesAsync();
        return this.Ok((await this.ToDtosAsync(new[] { person }))[0]);
    }

    private async Task<List<BusinessPersonDto>> ToDtosAsync(IReadOnlyCollection<BusinessPerson> people)
    {
        var userIds = people.Where(p => p.UserID != null).Select(p => p.UserID!.Value).ToList();
        var names = await this.context.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.UserID))
            .Select(u => new { u.UserID, u.Username, u.FirstName })
            .ToDictionaryAsync(u => u.UserID, u => u.Username ?? u.FirstName ?? $"Member {u.UserID}");

        return people.Select(p => new BusinessPersonDto(
            p.BusinessPersonID,
            p.UserID,
            p.UserID != null ? names.GetValueOrDefault(p.UserID.Value, "Member") : p.DisplayName ?? string.Empty,
            p.UserID == null ? p.Email : null,
            p.UserID == null ? p.Phone : null,
            p.Ownerships.OrderBy(o => o.EffectiveDate).Select(o => new OwnershipDto(o.BusinessOwnershipID, o.Role, o.OwnershipPercent, o.EffectiveDate, o.EndDate)).ToList(),
            p.Employments.OrderBy(e => e.HireDate).Select(e => new EmploymentDto(e.BusinessEmploymentID, e.Status, e.JobTitle, e.HireDate, e.EndDate)).ToList(),
            p.Roles.Select(r => r.RoleCode).OrderBy(c => c).ToList())).ToList();
    }
}

public record AddBusinessPersonRequest(int? UserId, string? DisplayName, string? Email, string? Phone);

public record OwnershipRequest(string? Role, decimal? OwnershipPercent, DateOnly? EffectiveDate, DateOnly? EndDate);

public record EmploymentRequest(string? Status, string? JobTitle, DateOnly? HireDate, DateOnly? EndDate);

public record RolesRequest(List<string?>? Roles);

public record OwnershipDto(int OwnershipId, string Role, decimal? OwnershipPercent, DateOnly EffectiveDate, DateOnly? EndDate);

public record EmploymentDto(int EmploymentId, string Status, string? JobTitle, DateOnly? HireDate, DateOnly? EndDate);

public record BusinessPersonDto(
    int PersonId,
    int? UserId,
    string DisplayName,
    string? Email,
    string? Phone,
    List<OwnershipDto> Ownerships,
    List<EmploymentDto> Employments,
    List<string> Roles);

public record BusinessPeopleDto(
    List<BusinessPersonDto> People,
    IReadOnlyList<string> OwnershipRoles,
    IReadOnlyList<string> EmploymentStatuses,
    IReadOnlyList<string> RoleCodes);
