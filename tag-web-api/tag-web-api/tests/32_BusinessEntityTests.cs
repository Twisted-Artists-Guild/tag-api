using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using TAGWEBAPI.Services;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #483: business entities, country profiles and tax identifiers.
public class BusinessEntityTests
{
    private static readonly List<CountryBusinessProfile> Structures = new()
    {
        new() { Country = "US", StructureCode = "LLC", Label = "LLC" },
        new() { Country = "CA", StructureCode = "CORPORATION_FEDERAL", Label = "Corporation (Federal)" },
        new() { Country = "US", StructureCode = "OLD", Label = "Old", IsActive = false },
    };

    private static readonly List<CountryTaxIdType> TaxTypes = new()
    {
        new() { Country = "US", Code = "EIN", Label = "EIN", ValidationRegex = @"^\d{2}-?\d{7}$" },
        new() { Country = "CA", Code = "GST_HST", Label = "GST/HST", ValidationRegex = @"^\d{9}RT\d{4}$" },
        new() { Country = "CA", Code = "PROVINCIAL_TAX", Label = "Provincial", RequiresRegion = true },
    };

    private static BusinessEntity Business(string country = "US", string structure = "LLC") => new()
    {
        LegalName = "Twisted Studio LLC",
        Country = country,
        StructureCode = structure,
    };

    [Fact]
    public void ValidBusinessAndTaxIdPass()
    {
        var errors = BusinessValidator.Validate(Business(), new[] { new TaxIdInput("ein", null, "12-3456789") }, Structures, TaxTypes);
        Assert.Empty(errors);
    }

    [Fact]
    public void StructureMustBelongToTheCountry()
    {
        Assert.NotEmpty(BusinessValidator.Validate(Business("US", "CORPORATION_FEDERAL"), Array.Empty<TaxIdInput>(), Structures, TaxTypes));
        Assert.NotEmpty(BusinessValidator.Validate(Business("US", "OLD"), Array.Empty<TaxIdInput>(), Structures, TaxTypes));
    }

    [Fact]
    public void UnknownCountryIsRejected()
    {
        Assert.Contains("Country is not supported.", BusinessValidator.Validate(Business("FR"), Array.Empty<TaxIdInput>(), Structures, TaxTypes));
    }

    [Fact]
    public void TaxIdFormatTypeAndRegionAreChecked()
    {
        Assert.NotEmpty(BusinessValidator.Validate(Business(), new[] { new TaxIdInput("EIN", null, "123") }, Structures, TaxTypes));
        Assert.NotEmpty(BusinessValidator.Validate(Business(), new[] { new TaxIdInput("GST_HST", null, "123456789RT0001") }, Structures, TaxTypes));
        var canadian = Business("CA", "CORPORATION_FEDERAL");
        Assert.Empty(BusinessValidator.Validate(canadian, new[] { new TaxIdInput("GST_HST", null, "123456789RT0001") }, Structures, TaxTypes));
        Assert.NotEmpty(BusinessValidator.Validate(canadian, new[] { new TaxIdInput("PROVINCIAL_TAX", null, "PST-1") }, Structures, TaxTypes));
        Assert.Empty(BusinessValidator.Validate(canadian, new[] { new TaxIdInput("PROVINCIAL_TAX", "bc", "PST-1") }, Structures, TaxTypes));
    }

    [Fact]
    public void DuplicateTaxIdsAndBadStatusAreRejected()
    {
        var ein = new TaxIdInput("EIN", null, "12-3456789");
        Assert.NotEmpty(BusinessValidator.Validate(Business(), new[] { ein, ein }, Structures, TaxTypes));
        var business = Business();
        business.Status = "Gone";
        Assert.Contains("Status is not valid.", BusinessValidator.Validate(business, Array.Empty<TaxIdInput>(), Structures, TaxTypes));
    }

    [Fact]
    public void ProtectorEncryptsAndKeepsOnlyLastFour()
    {
        var protector = new BusinessTaxIdProtector(new EphemeralDataProtectionProvider());
        var encrypted = protector.Protect("12-3456789");
        Assert.DoesNotContain("3456789", encrypted);
        Assert.Equal("12-3456789", protector.Unprotect(encrypted));
        Assert.Equal("6789", BusinessTaxIdProtector.LastFour("12-3456789"));
    }

    [Fact]
    public async Task OnlyStaffAndTheCreatorCanManageABusiness()
    {
        var options = CreateOptions(nameof(OnlyStaffAndTheCreatorCanManageABusiness));
        await SeedAsync(options, null, null, 5);
        await using (var seed = new TAGDBContext(options))
        {
            seed.BusinessEntities.Add(new BusinessEntity { BusinessEntityID = 1, LegalName = "X", Country = "US", StructureCode = "LLC", CreatedByUserID = 7 });
            await seed.SaveChangesAsync();
        }

        await using var context = new TAGDBContext(options);
        Assert.True(await BusinessAccess.CanManageAsync(context, 1, 7));
        Assert.True(await BusinessAccess.CanManageAsync(context, 1, 5));
        Assert.False(await BusinessAccess.CanManageAsync(context, 1, 8));
    }

    [Fact]
    public async Task ProfilesGroupStructuresAndTaxTypesByActiveCountry()
    {
        var options = CreateOptions(nameof(ProfilesGroupStructuresAndTaxTypesByActiveCountry));
        await using (var seed = new TAGDBContext(options))
        {
            seed.CountryBusinessProfiles.AddRange(Structures.Select(s => new CountryBusinessProfile { Country = s.Country, StructureCode = s.StructureCode, Label = s.Label, IsActive = s.IsActive }));
            seed.CountryTaxIdTypes.AddRange(TaxTypes.Select(t => new CountryTaxIdType { Country = t.Country, Code = t.Code, Label = t.Label, RequiresRegion = t.RequiresRegion }));
            await seed.SaveChangesAsync();
        }

        await using var context = new TAGDBContext(options);
        var result = await new BusinessController(context, new BusinessTaxIdProtector(new EphemeralDataProtectionProvider())).GetProfiles();
        var profiles = Assert.IsAssignableFrom<IEnumerable<CountryProfileDto>>(Assert.IsType<OkObjectResult>(result.Result).Value).ToList();
        Assert.Equal(new[] { "CA", "US" }, profiles.Select(p => p.Country));
        Assert.Single(profiles.Single(p => p.Country == "US").Structures);
        Assert.Equal(2, profiles.Single(p => p.Country == "CA").TaxIdTypes.Count);
    }

    private static async Task<DbContextOptions<TAGDBContext>> SeededProfilesAsync(string name)
    {
        var options = CreateOptions(name);
        await using var seed = new TAGDBContext(options);
        seed.CountryBusinessProfiles.Add(new CountryBusinessProfile { Country = "US", StructureCode = "LLC", Label = "LLC" });
        seed.CountryTaxIdTypes.Add(new CountryTaxIdType { Country = "US", Code = "EIN", Label = "EIN", ValidationRegex = @"^\d{2}-?\d{7}$" });
        seed.Users.Add(new User { UserID = 5, EmailOne = "staff@example.com", Username = "staff", Moderator = true });
        await seed.SaveChangesAsync();
        return options;
    }

    private static BusinessController Controller(TAGDBContext context, int? userId)
    {
        var controller = new BusinessController(context, new BusinessTaxIdProtector(new EphemeralDataProtectionProvider()));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = userId.HasValue
                ? new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId.Value.ToString()) }, "test"))
                : new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity()) },
        };
        return controller;
    }

    private static BusinessRequest Request(string? ein = "12-3456789") => new(
        "  Twisted Studio LLC ", null, "", "us", "GA", "llc", null, null, null, null,
        new List<TaxIdInput> { new("ein", null, ein) });

    [Fact]
    public async Task CreateStoresEncryptedTaxIdAndReturnsMaskedValue()
    {
        var options = await SeededProfilesAsync(nameof(CreateStoresEncryptedTaxIdAndReturnsMaskedValue));
        await using var context = new TAGDBContext(options);
        var result = await Controller(context, 7).Create(Request());

        var dto = Assert.IsType<BusinessDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
        Assert.Equal("Twisted Studio LLC", dto.LegalName);
        Assert.Equal("US", dto.Country);
        Assert.Equal("6789", dto.TaxIds.Single().LastFour);
        var stored = await context.BusinessEntities.Include(b => b.TaxIds).SingleAsync();
        Assert.Equal(7, stored.CreatedByUserID);
        Assert.DoesNotContain("3456789", stored.TaxIds.Single().EncryptedValue);
    }

    [Fact]
    public async Task CreateRejectsInvalidInputAndAnonymousCallers()
    {
        var options = await SeededProfilesAsync(nameof(CreateRejectsInvalidInputAndAnonymousCallers));
        await using var context = new TAGDBContext(options);
        Assert.IsType<BadRequestObjectResult>((await Controller(context, 7).Create(Request("12"))).Result);
        Assert.IsType<UnauthorizedResult>((await Controller(context, null).Create(Request())).Result);
        Assert.Empty(context.BusinessEntities);
    }

    [Fact]
    public async Task OnlyManagersCanReadOrChangeABusiness()
    {
        var options = await SeededProfilesAsync(nameof(OnlyManagersCanReadOrChangeABusiness));
        int id;
        await using (var context = new TAGDBContext(options))
        {
            var created = await Controller(context, 7).Create(Request());
            id = Assert.IsType<BusinessDto>(Assert.IsType<CreatedAtActionResult>(created.Result).Value).BusinessEntityID;
        }

        await using var other = new TAGDBContext(options);
        Assert.IsType<NotFoundResult>((await Controller(other, 8).Get(id)).Result);
        Assert.IsType<NotFoundResult>((await Controller(other, 8).Update(id, Request())).Result);
        Assert.IsType<OkObjectResult>((await Controller(other, 5).Get(id)).Result);
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<BusinessDto>>(Assert.IsType<OkObjectResult>((await Controller(other, 8).GetMine()).Result).Value));
        Assert.Single(Assert.IsAssignableFrom<IEnumerable<BusinessDto>>(Assert.IsType<OkObjectResult>((await Controller(other, 7).GetMine()).Result).Value));
    }

    [Fact]
    public void PaymentPreferencesAreCheckedAndEmptyMeansNotSet()
    {
        Assert.Empty(BusinessValidator.ValidatePayment(null, null, null, null));
        Assert.Empty(BusinessValidator.ValidatePayment("Band LLC", "Business", "bank_transfer", "cad"));
        Assert.Equal(4, BusinessValidator.ValidatePayment(new string('x', 201), "Robot", "BARTER", "XYZ").Count);
    }

    [Fact]
    public async Task PaymentPreferencesAreSavedNormalizedAndRecipientMustBeAnOwnerOfThisBusiness()
    {
        var options = await SeededProfilesAsync(nameof(PaymentPreferencesAreSavedNormalizedAndRecipientMustBeAnOwnerOfThisBusiness));
        await using var context = new TAGDBContext(options);
        var controller = Controller(context, 7);

        var created = await controller.Create(Request() with { PayeeName = " Band LLC ", PayeeType = "Business", PreferredPaymentMethod = "wire", SettlementCurrency = "cad" });
        var dto = Assert.IsType<BusinessDto>(Assert.IsType<CreatedAtActionResult>(created.Result).Value);
        Assert.Equal(("Band LLC", "Business", "WIRE", "CAD"), (dto.PayeeName, dto.PayeeType, dto.PreferredPaymentMethod, dto.SettlementCurrency));
        Assert.Null(dto.PaymentRecipientPersonId);

        Assert.IsType<BadRequestObjectResult>((await controller.Create(Request() with { PreferredPaymentMethod = "BARTER" })).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.Create(Request() with { PaymentRecipientPersonId = 1 })).Result);

        context.BusinessEntities.Add(new BusinessEntity { BusinessEntityID = 50, LegalName = "Other", Country = "US", StructureCode = "LLC", CreatedByUserID = 7 });
        context.BusinessPeople.AddRange(
            new BusinessPerson { BusinessPersonID = 1, BusinessEntityID = dto.BusinessEntityID, DisplayName = "Owner Pat" },
            new BusinessPerson { BusinessPersonID = 2, BusinessEntityID = dto.BusinessEntityID, DisplayName = "Employee Sam" },
            new BusinessPerson { BusinessPersonID = 3, BusinessEntityID = 50, DisplayName = "Elsewhere Owner" });
        context.BusinessOwnerships.AddRange(
            new BusinessOwnership { BusinessPersonID = 1, Role = "Partner", EffectiveDate = new DateOnly(2024, 1, 1) },
            new BusinessOwnership { BusinessPersonID = 3, Role = "Partner", EffectiveDate = new DateOnly(2024, 1, 1) });
        await context.SaveChangesAsync();

        Assert.IsType<BadRequestObjectResult>((await controller.Update(dto.BusinessEntityID, Request(null) with { PaymentRecipientPersonId = 2 })).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.Update(dto.BusinessEntityID, Request(null) with { PaymentRecipientPersonId = 3 })).Result);
        var updated = await controller.Update(dto.BusinessEntityID, Request(null) with { PaymentRecipientPersonId = 1 });
        Assert.Equal(1, Assert.IsType<BusinessDto>(Assert.IsType<OkObjectResult>(updated.Result).Value).PaymentRecipientPersonId);
    }

    [Fact]
    public async Task OptionsListTheAcceptedPaymentValues()
    {
        var options = CreateOptions(nameof(OptionsListTheAcceptedPaymentValues));
        await using var context = new TAGDBContext(options);
        var result = Controller(context, 7).GetPaymentOptions();
        var value = Assert.IsType<PaymentOptionsDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Contains("CAD", value.Currencies);
        Assert.Contains("Individual", value.PayeeTypes);
        Assert.Contains("WIRE", value.PaymentMethods);
    }

    [Fact]
    public async Task UpdateKeepsBlankTaxIdsReplacesNewOnesAndRemovesOmittedOnes()
    {
        var options = await SeededProfilesAsync(nameof(UpdateKeepsBlankTaxIdsReplacesNewOnesAndRemovesOmittedOnes));
        await using var context = new TAGDBContext(options);
        var controller = Controller(context, 7);
        var created = await controller.Create(Request());
        var id = Assert.IsType<BusinessDto>(Assert.IsType<CreatedAtActionResult>(created.Result).Value).BusinessEntityID;
        var before = (await context.BusinessTaxIds.SingleAsync()).EncryptedValue;

        var kept = await controller.Update(id, Request(null) with { PublicName = "Studio" });
        var keptDto = Assert.IsType<BusinessDto>(Assert.IsType<OkObjectResult>(kept.Result).Value);
        Assert.Equal("Studio", keptDto.PublicName);
        Assert.Equal("6789", keptDto.TaxIds.Single().LastFour);
        Assert.Equal(before, (await context.BusinessTaxIds.SingleAsync()).EncryptedValue);

        var replaced = await controller.Update(id, Request("98-7654321"));
        Assert.Equal("4321", Assert.IsType<BusinessDto>(Assert.IsType<OkObjectResult>(replaced.Result).Value).TaxIds.Single().LastFour);

        var removed = await controller.Update(id, Request() with { TaxIds = new List<TaxIdInput>() });
        Assert.Empty(Assert.IsType<BusinessDto>(Assert.IsType<OkObjectResult>(removed.Result).Value).TaxIds);
        Assert.Empty(context.BusinessTaxIds);
    }
}
