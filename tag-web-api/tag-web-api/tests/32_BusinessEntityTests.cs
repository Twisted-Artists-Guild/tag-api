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
        var result = await new BusinessController(context).GetProfiles();
        var profiles = Assert.IsAssignableFrom<IEnumerable<CountryProfileDto>>(Assert.IsType<OkObjectResult>(result.Result).Value).ToList();
        Assert.Equal(new[] { "CA", "US" }, profiles.Select(p => p.Country));
        Assert.Single(profiles.Single(p => p.Country == "US").Structures);
        Assert.Equal(2, profiles.Single(p => p.Country == "CA").TaxIdTypes.Count);
    }
}
