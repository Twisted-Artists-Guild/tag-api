// <copyright file="BusinessController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using TAGWEBAPI.Services;

namespace TAGWEBAPI.Controllers;

/// <summary>Business entities shared by artists and venues. This part serves the country profiles the forms are built from.</summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class BusinessController : ControllerBase
{
    private const int MaxListSize = 200;
    private const int DefaultStaffPageSize = 25;
    private const int MaxStaffPageSize = 100;
    private const int MinFormationYear = 1800;
    private readonly TAGDBContext context;
    private readonly BusinessTaxIdProtector protector;

    public BusinessController(TAGDBContext context, BusinessTaxIdProtector protector)
    {
        this.context = context;
        this.protector = protector;
    }

    /// <summary>Every active country with the business structures and tax identifier types it supports.</summary>
    [HttpGet("profiles")]
    public async Task<ActionResult<IEnumerable<CountryProfileDto>>> GetProfiles()
    {
        var structures = await this.context.CountryBusinessProfiles.AsNoTracking()
            .Where(s => s.IsActive).OrderBy(s => s.SortOrder).ToListAsync();
        var taxTypes = await this.context.CountryTaxIdTypes.AsNoTracking()
            .Where(t => t.IsActive).OrderBy(t => t.SortOrder).ToListAsync();

        var countries = structures.Select(s => s.Country).Union(taxTypes.Select(t => t.Country)).OrderBy(c => c);
        return this.Ok(countries.Select(country => new CountryProfileDto(
            country,
            structures.Where(s => s.Country == country).Select(s => new StructureDto(s.StructureCode, s.Label)).ToList(),
            taxTypes.Where(t => t.Country == country).Select(t => new TaxIdTypeDto(t.Code, t.Label, t.Example, t.RequiresRegion)).ToList())));
    }
    /// <summary>The payee types, payment methods and settlement currencies the payment fields accept.</summary>
    [HttpGet("payment-options")]
    public ActionResult<PaymentOptionsDto> GetPaymentOptions() =>
        this.Ok(new PaymentOptionsDto(BusinessValidator.PayeeTypes, BusinessValidator.PaymentMethods, BusinessValidator.Currencies));

    /// <summary>The businesses the caller created or administers. Tax identifiers are masked to their last four characters.</summary>
    [HttpGet]
    public async Task<ActionResult<IEnumerable<BusinessDto>>> GetMine()
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        var businesses = await this.context.BusinessEntities.AsNoTracking()
            .Include(b => b.TaxIds)
            .Where(b => b.CreatedByUserID == userId
                || this.context.BusinessPeople.Any(p => p.BusinessEntityID == b.BusinessEntityID && p.UserID == userId
                    && p.Roles.Any(r => r.RoleCode == BusinessPeopleValidator.AdministratorRole)))
            .OrderBy(b => b.LegalName)
            .Take(MaxListSize)
            .ToListAsync();
        return this.Ok(businesses.Select(b => ToDto(b, true)));
    }

    /// <summary>One business. Callers who cannot manage it get 404, so its existence is not revealed.</summary>
    [HttpGet("{id:int}")]
    public async Task<ActionResult<BusinessDto>> Get(int id)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        var business = await this.context.BusinessEntities.AsNoTracking().Include(b => b.TaxIds)
            .FirstOrDefaultAsync(b => b.BusinessEntityID == id);
        if (business == null || !await BusinessAccess.CanManageAsync(this.context, id, userId.Value))
        {
            return this.NotFound();
        }

        return this.Ok(ToDto(business, true));
    }

    /// <summary>
    /// Reveals one full tax identifier to someone who can manage the business. Every reveal is written to the audit log (who, which
    /// business and type, never the value) and the response must not be cached. Callers who cannot manage it get 404.
    /// </summary>
    [HttpGet("{id:int}/tax-ids/{typeCode}")]
    public async Task<ActionResult<RevealedTaxIdDto>> RevealTaxId(int id, string typeCode, [FromQuery] string? region = null)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        if (!await BusinessAccess.CanManageAsync(this.context, id, userId.Value))
        {
            return this.NotFound();
        }

        var code = BusinessValidator.NormalizeCode(typeCode);
        var normalizedRegion = string.IsNullOrWhiteSpace(region) ? null : region.Trim().ToUpperInvariant();
        var taxId = await this.context.BusinessTaxIds.AsNoTracking()
            .FirstOrDefaultAsync(t => t.BusinessEntityID == id && t.TypeCode == code && t.Region == normalizedRegion);
        if (taxId == null)
        {
            return this.NotFound();
        }

        string value;
        try
        {
            value = this.protector.Unprotect(taxId.EncryptedValue);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return this.StatusCode(StatusCodes.Status500InternalServerError, new { message = "The tax identifier could not be read." });
        }

        this.context.Set<Log>().Add(new Log
        {
            ShortText = "Business tax identifier revealed",
            Tags = "scope=audit;entity=business;event=taxid;operation=reveal;result=success;channel=db",
            Critical = false,
            LoggedData = $"actingUserId={userId.Value};businessId={id};type={code}",
            UserID = userId.Value,
            LogTimestamp = DateTime.UtcNow,
        });
        await this.context.SaveChangesAsync();

        this.Response.Headers.CacheControl = "no-store";
        return this.Ok(new RevealedTaxIdDto(code, taxId.Region, value));
    }

    /// <summary>
    /// Staff only: every business, for support and compliance work, ordered by id. Cursor paged: pass the previous
    /// <c>nextCursor</c> as <c>after</c>. Tax identifiers are never included. Everyone else gets 404.
    /// </summary>
    [HttpGet("all")]
    public async Task<ActionResult<StaffBusinessPageDto>> ListAll([FromQuery] string? search = null, [FromQuery] int? after = null, [FromQuery] int pageSize = DefaultStaffPageSize)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        if (!await VenueAccess.IsStaffAsync(this.context, userId.Value))
        {
            return this.NotFound();
        }

        var size = Math.Clamp(pageSize, 1, MaxStaffPageSize);
        var needle = (search ?? string.Empty).Trim().ToLowerInvariant();
        if (needle.Length > BusinessEntity.NameMaxLength)
        {
            return this.Ok(new StaffBusinessPageDto(new List<StaffBusinessDto>(), null));
        }

        var query = this.context.BusinessEntities.AsNoTracking().AsQueryable();
        if (needle.Length > 0)
        {
            query = query.Where(b => b.LegalName.ToLower().Contains(needle)
                || (b.PublicName != null && b.PublicName.ToLower().Contains(needle))
                || (b.DbaName != null && b.DbaName.ToLower().Contains(needle)));
        }

        if (after is int cursor)
        {
            query = query.Where(b => b.BusinessEntityID > cursor);
        }

        var page = await query.OrderBy(b => b.BusinessEntityID).Take(size + 1)
            .Select(b => new StaffBusinessDto(
                b.BusinessEntityID,
                b.PublicName ?? b.LegalName,
                b.LegalName,
                b.Country,
                b.StructureCode,
                b.Status,
                b.CreatedByUserID,
                this.context.BusinessEntityArtists.Count(l => l.BusinessEntityID == b.BusinessEntityID),
                this.context.BusinessEntityVenues.Count(l => l.BusinessEntityID == b.BusinessEntityID)))
            .ToListAsync();

        var hasMore = page.Count > size;
        var items = page.Take(size).ToList();
        return this.Ok(new StaffBusinessPageDto(items, hasMore ? items[^1].BusinessEntityId : null));
    }

    /// <summary>Creates a business. The caller becomes its creator and first manager.</summary>
    [HttpPost]
    public async Task<ActionResult<BusinessDto>> Create([FromBody] BusinessRequest? request)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        if (request == null)
        {
            return this.BadRequest(new { message = "A business is required." });
        }

        var business = new BusinessEntity { CreatedByUserID = userId.Value };
        Apply(business, request);
        var error = await this.ValidateAsync(business, request.TaxIds ?? new List<TaxIdInput>());
        if (error != null)
        {
            return this.BadRequest(new { message = error });
        }

        this.SyncTaxIds(business, request.TaxIds ?? new List<TaxIdInput>());
        this.context.BusinessEntities.Add(business);
        await this.context.SaveChangesAsync();
        return this.CreatedAtAction(nameof(this.Get), new { id = business.BusinessEntityID }, ToDto(business, true));
    }

    /// <summary>
    /// Updates a business. Tax identifiers are replaced by the list sent: an entry without a value keeps the stored value, and
    /// an identifier left out of the list is removed.
    /// </summary>
    [HttpPut("{id:int}")]
    public async Task<ActionResult<BusinessDto>> Update(int id, [FromBody] BusinessRequest? request)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        var business = await this.context.BusinessEntities.Include(b => b.TaxIds).FirstOrDefaultAsync(b => b.BusinessEntityID == id);
        if (business == null || !await BusinessAccess.CanManageAsync(this.context, id, userId.Value))
        {
            return this.NotFound();
        }

        if (request == null)
        {
            return this.BadRequest(new { message = "A business is required." });
        }

        Apply(business, request);
        var taxIds = request.TaxIds ?? new List<TaxIdInput>();
        var error = await this.ValidateAsync(business, taxIds.Where(t => !IsKept(business, t)));
        if (error != null)
        {
            return this.BadRequest(new { message = error });
        }

        this.SyncTaxIds(business, taxIds);
        business.UpdatedAt = DateTime.UtcNow;
        await this.context.SaveChangesAsync();
        return this.Ok(ToDto(business, true));
    }

    private static string? Clean(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static void Apply(BusinessEntity business, BusinessRequest request)
    {
        business.LegalName = (request.LegalName ?? string.Empty).Trim();
        business.PublicName = Clean(request.PublicName);
        business.DbaName = Clean(request.DbaName);
        business.Country = BusinessValidator.NormalizeCountry(request.Country);
        business.StateOrProvince = Clean(request.StateOrProvince);
        business.StructureCode = BusinessValidator.NormalizeCode(request.StructureCode);
        business.TaxClassification = Clean(request.TaxClassification);
        business.RegistrationNumber = Clean(request.RegistrationNumber);
        business.FormationDate = request.FormationDate;
        business.Status = Clean(request.Status) ?? BusinessStatuses.Active;
        business.PayeeName = Clean(request.PayeeName);
        business.PayeeType = Clean(request.PayeeType);
        business.PreferredPaymentMethod = Clean(request.PreferredPaymentMethod)?.ToUpperInvariant();
        business.SettlementCurrency = Clean(request.SettlementCurrency)?.ToUpperInvariant();
        business.PaymentRecipientPersonID = request.PaymentRecipientPersonId;
    }

    private static string RegionOf(TaxIdInput input) => string.IsNullOrWhiteSpace(input.Region) ? string.Empty : input.Region.Trim().ToUpperInvariant();

    // A kept identifier names an existing one and sends no new value.
    private static bool IsKept(BusinessEntity business, TaxIdInput input) =>
        string.IsNullOrWhiteSpace(input.Value)
        && business.TaxIds.Any(t => t.TypeCode == BusinessValidator.NormalizeCode(input.TypeCode) && (t.Region ?? string.Empty) == RegionOf(input));

    private static BusinessDto ToDto(BusinessEntity b, bool canManage) => new(
        b.BusinessEntityID,
        b.LegalName,
        b.PublicName,
        b.DbaName,
        b.Country,
        b.StateOrProvince,
        b.StructureCode,
        b.TaxClassification,
        b.RegistrationNumber,
        b.FormationDate,
        b.Status,
        b.TaxIds.OrderBy(t => t.TypeCode).Select(t => new TaxIdDto(t.TypeCode, t.Region, t.LastFour)).ToList(),
        canManage,
        b.PayeeName,
        b.PayeeType,
        b.PreferredPaymentMethod,
        b.SettlementCurrency,
        b.PaymentRecipientPersonID);

    private async Task<string?> ValidateAsync(BusinessEntity business, IEnumerable<TaxIdInput> taxIds)
    {
        var structures = await this.context.CountryBusinessProfiles.AsNoTracking().ToListAsync();
        var taxTypes = await this.context.CountryTaxIdTypes.AsNoTracking().ToListAsync();
        var errors = BusinessValidator.Validate(business, taxIds, structures, taxTypes);
        errors.AddRange(BusinessValidator.ValidatePayment(business.PayeeName, business.PayeeType, business.PreferredPaymentMethod, business.SettlementCurrency));
        if (business.PaymentRecipientPersonID is int recipientId
            && !await this.context.BusinessPeople.AnyAsync(p => p.BusinessPersonID == recipientId
                && p.BusinessEntityID == business.BusinessEntityID && p.Ownerships.Any()))
        {
            errors.Add("The person designated to receive payments must be an owner of this business.");
        }
        if (business.FormationDate is { } formed && (formed.Year < MinFormationYear || formed > DateOnly.FromDateTime(DateTime.UtcNow)))
        {
            errors.Add("Formation date is not valid.");
        }

        return errors.Count == 0 ? null : string.Join(" ", errors);
    }

    private void SyncTaxIds(BusinessEntity business, IEnumerable<TaxIdInput> inputs)
    {
        var wanted = new HashSet<string>();
        foreach (var input in inputs)
        {
            var code = BusinessValidator.NormalizeCode(input.TypeCode);
            var region = RegionOf(input);
            wanted.Add($"{code}|{region}");
            var existing = business.TaxIds.FirstOrDefault(t => t.TypeCode == code && (t.Region ?? string.Empty) == region);
            if (string.IsNullOrWhiteSpace(input.Value))
            {
                continue;
            }

            var value = input.Value.Trim();
            if (existing == null)
            {
                business.TaxIds.Add(new BusinessTaxId
                {
                    TypeCode = code,
                    Region = region.Length == 0 ? null : region,
                    EncryptedValue = this.protector.Protect(value),
                    LastFour = BusinessTaxIdProtector.LastFour(value),
                });
            }
            else
            {
                existing.EncryptedValue = this.protector.Protect(value);
                existing.LastFour = BusinessTaxIdProtector.LastFour(value);
                existing.UpdatedAt = DateTime.UtcNow;
            }
        }

        foreach (var removed in business.TaxIds.Where(t => !wanted.Contains($"{t.TypeCode}|{t.Region ?? string.Empty}")).ToList())
        {
            business.TaxIds.Remove(removed);
            this.context.BusinessTaxIds.Remove(removed);
        }
    }
}

public record BusinessRequest(
    string? LegalName,
    string? PublicName,
    string? DbaName,
    string? Country,
    string? StateOrProvince,
    string? StructureCode,
    string? TaxClassification,
    string? RegistrationNumber,
    DateOnly? FormationDate,
    string? Status,
    List<TaxIdInput>? TaxIds,
    string? PayeeName = null,
    string? PayeeType = null,
    string? PreferredPaymentMethod = null,
    string? SettlementCurrency = null,
    int? PaymentRecipientPersonId = null);

public record TaxIdDto(string TypeCode, string? Region, string LastFour);

public record BusinessDto(
    int BusinessEntityID,
    string LegalName,
    string? PublicName,
    string? DbaName,
    string Country,
    string? StateOrProvince,
    string StructureCode,
    string? TaxClassification,
    string? RegistrationNumber,
    DateOnly? FormationDate,
    string Status,
    List<TaxIdDto> TaxIds,
    bool CanManage,
    string? PayeeName,
    string? PayeeType,
    string? PreferredPaymentMethod,
    string? SettlementCurrency,
    int? PaymentRecipientPersonId);

public record PaymentOptionsDto(IReadOnlyList<string> PayeeTypes, IReadOnlyList<string> PaymentMethods, IReadOnlyList<string> Currencies);

public record RevealedTaxIdDto(string TypeCode, string? Region, string Value);

public record StaffBusinessDto(
    int BusinessEntityId,
    string Name,
    string LegalName,
    string Country,
    string StructureCode,
    string Status,
    int CreatedByUserId,
    int ArtistCount,
    int VenueCount);

public record StaffBusinessPageDto(List<StaffBusinessDto> Items, int? NextCursor);

public record StructureDto(string Code, string Label);

public record TaxIdTypeDto(string Code, string Label, string? Example, bool RequiresRegion);

public record CountryProfileDto(string Country, List<StructureDto> Structures, List<TaxIdTypeDto> TaxIdTypes);
