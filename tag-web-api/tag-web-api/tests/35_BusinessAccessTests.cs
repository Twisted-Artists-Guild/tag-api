using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using TAGWEBAPI.Services;
using Xunit;
using static tagApiUnitTests.VenueTestSupport;

namespace tagApiUnitTests;

// Story #494: the tax identifier reveal, the staff list, and an access check for every business endpoint.
public class BusinessAccessTests
{
    private const int Creator = 7;
    private const int Stranger = 8;
    private const int Staff = 5;
    private static readonly EphemeralDataProtectionProvider Keys = new();

    private static ControllerContext As(int? userId) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(userId.HasValue
                ? new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) }, "test")
                : new ClaimsIdentity()),
        },
    };

    private static BusinessController Business(TAGDBContext context, int? userId) =>
        new(context, new BusinessTaxIdProtector(Keys)) { ControllerContext = As(userId) };

    private static BusinessPeopleController People(TAGDBContext context, int? userId) =>
        new(context, TimeProvider.System) { ControllerContext = As(userId) };

    private static BusinessLinksController Links(TAGDBContext context, int? userId) =>
        new(context) { ControllerContext = As(userId) };

    private static async Task<DbContextOptions<TAGDBContext>> SeedWithBusinessAsync(string name)
    {
        var options = CreateOptions(name);
        await SeedAsync(options, null, null, Staff);
        await using var seed = new TAGDBContext(options);
        var protector = new BusinessTaxIdProtector(Keys);
        seed.BusinessEntities.AddRange(
            new BusinessEntity
            {
                BusinessEntityID = 1,
                LegalName = "Band LLC",
                Country = "US",
                StructureCode = "LLC",
                CreatedByUserID = Creator,
                TaxIds = { new BusinessTaxId { TypeCode = "EIN", EncryptedValue = protector.Protect("12-3456789"), LastFour = "6789" } },
            },
            new BusinessEntity { BusinessEntityID = 2, LegalName = "Hall Inc", PublicName = "The Hall", Country = "CA", StructureCode = "OTHER", CreatedByUserID = Stranger },
            new BusinessEntity { BusinessEntityID = 3, LegalName = "Third", Country = "US", StructureCode = "LLC", CreatedByUserID = Stranger });
        seed.BusinessPeople.Add(new BusinessPerson { BusinessPersonID = 1, BusinessEntityID = 1, DisplayName = "Pat" });
        await seed.SaveChangesAsync();
        return options;
    }

    [Fact]
    public async Task OnlyManagersCanRevealATaxIdAndEveryRevealIsAuditedWithoutTheValue()
    {
        var options = await SeedWithBusinessAsync(nameof(OnlyManagersCanRevealATaxIdAndEveryRevealIsAuditedWithoutTheValue));
        await using var context = new TAGDBContext(options);

        Assert.IsType<UnauthorizedResult>((await Business(context, null).RevealTaxId(1, "EIN")).Result);
        Assert.IsType<NotFoundResult>((await Business(context, Stranger).RevealTaxId(1, "EIN")).Result);
        Assert.IsType<NotFoundResult>((await Business(context, Creator).RevealTaxId(1, "GST_HST")).Result);
        Assert.IsType<NotFoundResult>((await Business(context, Creator).RevealTaxId(99, "EIN")).Result);
        Assert.Empty(context.Set<Log>());

        var revealed = Assert.IsType<RevealedTaxIdDto>(Assert.IsType<OkObjectResult>((await Business(context, Creator).RevealTaxId(1, "ein")).Result).Value);
        Assert.Equal("12-3456789", revealed.Value);
        Assert.IsType<OkObjectResult>((await Business(context, Staff).RevealTaxId(1, "EIN")).Result);

        var entries = await context.Set<Log>().ToListAsync();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Contains("operation=reveal", entry.Tags);
            Assert.Contains("businessId=1", entry.LoggedData);
            Assert.DoesNotContain("3456789", entry.LoggedData);
            Assert.DoesNotContain("3456789", entry.LongText ?? string.Empty);
        });
        Assert.Equal(new int?[] { Creator, Staff }, entries.Select(e => e.UserID).ToArray());
    }

    [Fact]
    public async Task AnUnreadableTaxIdIsReportedWithoutLeakingAnything()
    {
        var options = await SeedWithBusinessAsync(nameof(AnUnreadableTaxIdIsReportedWithoutLeakingAnything));
        await using var context = new TAGDBContext(options);
        var otherKeys = new BusinessController(context, new BusinessTaxIdProtector(new EphemeralDataProtectionProvider())) { ControllerContext = As(Creator) };

        var result = await otherKeys.RevealTaxId(1, "EIN");
        Assert.Equal(500, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.Empty(context.Set<Log>());
    }

    [Fact]
    public async Task OnlyStaffCanListAllBusinessesAndTheyArePagedWithoutTaxIds()
    {
        var options = await SeedWithBusinessAsync(nameof(OnlyStaffCanListAllBusinessesAndTheyArePagedWithoutTaxIds));
        await using var context = new TAGDBContext(options);

        Assert.IsType<UnauthorizedResult>((await Business(context, null).ListAll()).Result);
        Assert.IsType<NotFoundResult>((await Business(context, Creator).ListAll()).Result);

        var all = Assert.IsType<StaffBusinessPageDto>(Assert.IsType<OkObjectResult>((await Business(context, Staff).ListAll(pageSize: 2)).Result).Value);
        Assert.Equal(new[] { 1, 2 }, all.Items.Select(b => b.BusinessEntityId));
        Assert.Equal(2, all.NextCursor);
        Assert.Equal("The Hall", all.Items[1].Name);

        var next = Assert.IsType<StaffBusinessPageDto>(Assert.IsType<OkObjectResult>((await Business(context, Staff).ListAll(after: all.NextCursor, pageSize: 2)).Result).Value);
        Assert.Equal(new[] { 3 }, next.Items.Select(b => b.BusinessEntityId));
        Assert.Null(next.NextCursor);

        var found = Assert.IsType<StaffBusinessPageDto>(Assert.IsType<OkObjectResult>((await Business(context, Staff).ListAll(search: " the HALL ")).Result).Value);
        Assert.Equal(2, found.Items.Single().BusinessEntityId);
        Assert.Equal(1, Assert.IsType<StaffBusinessPageDto>(Assert.IsType<OkObjectResult>((await Business(context, Staff).ListAll(pageSize: -5)).Result).Value).Items.Count);
    }

    [Fact]
    public async Task EveryBusinessEndpointRejectsAnonymousCallersAndHidesTheBusinessFromStrangers()
    {
        var options = await SeedWithBusinessAsync(nameof(EveryBusinessEndpointRejectsAnonymousCallersAndHidesTheBusinessFromStrangers));
        await using var context = new TAGDBContext(options);
        var contact = new AddBusinessPersonRequest(null, "X", null, null);
        var ownership = new OwnershipRequest("Partner", 10, new DateOnly(2024, 1, 1), null);
        var employment = new EmploymentRequest("Active", null, null, null);
        var update = new BusinessRequest("New name", null, null, "US", null, "LLC", null, null, null, "Active", new List<TaxIdInput>());

        var calls = new List<(string Name, Func<int?, Task<IActionResult>> Call)>
        {
            ("Business.Get", async u => Of(await Business(context, u).Get(1))),
            ("Business.Update", async u => Of(await Business(context, u).Update(1, update))),
            ("People.List", async u => Of(await People(context, u).List(1))),
            ("People.Add", async u => Of(await People(context, u).Add(1, contact))),
            ("People.UpdateContact", async u => Of(await People(context, u).UpdateContact(1, 1, contact))),
            ("People.Remove", async u => await People(context, u).Remove(1, 1)),
            ("People.AddOwnership", async u => Of(await People(context, u).AddOwnership(1, 1, ownership))),
            ("People.UpdateOwnership", async u => Of(await People(context, u).UpdateOwnership(1, 1, 1, ownership))),
            ("People.RemoveOwnership", async u => Of(await People(context, u).RemoveOwnership(1, 1, 1))),
            ("People.AddEmployment", async u => Of(await People(context, u).AddEmployment(1, 1, employment))),
            ("People.UpdateEmployment", async u => Of(await People(context, u).UpdateEmployment(1, 1, 1, employment))),
            ("People.RemoveEmployment", async u => Of(await People(context, u).RemoveEmployment(1, 1, 1))),
            ("People.SetRoles", async u => Of(await People(context, u).SetRoles(1, 1, new RolesRequest(new List<string?> { "MANAGER" })))),
            ("Links.GetLinks", async u => Of(await Links(context, u).GetLinks(1))),
            ("Links.LinkArtist", async u => await Links(context, u).LinkArtist(1, 1)),
            ("Links.LinkVenue", async u => await Links(context, u).LinkVenue(1, 1)),
        };

        foreach (var (name, call) in calls)
        {
            Assert.True(await call(null) is UnauthorizedResult, $"{name} must reject anonymous callers");
            Assert.True(await call(99) is NotFoundResult, $"{name} must return 404 to a caller who cannot manage the business");
        }

        Assert.Equal("Band LLC", (await context.BusinessEntities.AsNoTracking().SingleAsync(b => b.BusinessEntityID == 1)).LegalName);
        Assert.Equal(1, await context.BusinessPeople.CountAsync());
        Assert.Empty(context.BusinessOwnerships);
        Assert.Empty(context.BusinessEmployments);
        Assert.Empty(context.BusinessRoles);
    }

    [Fact]
    public void EveryBusinessControllerRequiresSignInAndNoActionOptsOut()
    {
        foreach (var type in new[] { typeof(BusinessController), typeof(BusinessPeopleController), typeof(BusinessLinksController) })
        {
            Assert.NotNull(type.GetCustomAttribute<AuthorizeAttribute>());
            Assert.Null(type.GetCustomAttribute<AllowAnonymousAttribute>());
            var actions = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            Assert.NotEmpty(actions);
            Assert.All(actions, method => Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>()));
        }
    }

    // Reads the result of an action that returns ActionResult<T>.
    private static IActionResult Of<T>(ActionResult<T> result) => result.Result ?? new OkObjectResult(result.Value);
}
