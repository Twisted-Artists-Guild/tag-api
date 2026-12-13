using System.Security.Claims;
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

// Story #485: owners, employees and administrative roles of a business.
public class BusinessPeopleTests
{
    private const int Creator = 7;
    private const int Member = 9;
    private const int Stranger = 8;
    private static readonly DateOnly Jan1 = new(2024, 1, 1);

    private static async Task<DbContextOptions<TAGDBContext>> SeedAsync(string name)
    {
        var options = CreateOptions(name);
        await using var seed = new TAGDBContext(options);
        seed.Users.Add(new User { UserID = Member, EmailOne = "member@example.com", Username = "memberone" });
        seed.BusinessEntities.Add(new BusinessEntity { BusinessEntityID = 1, LegalName = "X", Country = "US", StructureCode = "LLC", CreatedByUserID = Creator });
        await seed.SaveChangesAsync();
        return options;
    }

    private static BusinessPeopleController Controller(TAGDBContext context, int? userId)
    {
        var identity = userId.HasValue
            ? new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) }, "test")
            : new ClaimsIdentity();
        return new BusinessPeopleController(context, TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } },
        };
    }

    private static BusinessPersonDto Dto(ActionResult<BusinessPersonDto> result) =>
        Assert.IsType<BusinessPersonDto>(result.Result is CreatedAtActionResult c ? c.Value : Assert.IsType<OkObjectResult>(result.Result).Value);

    private static OwnershipRequest Owner(decimal? percent, DateOnly? end = null, string role = "Partner") => new(role, percent, Jan1, end);

    [Fact]
    public async Task AddsMembersAndExternalContactsAndHidesMemberContactDetails()
    {
        var options = await SeedAsync(nameof(AddsMembersAndExternalContactsAndHidesMemberContactDetails));
        await using var context = new TAGDBContext(options);
        var controller = Controller(context, Creator);

        var member = Dto(await controller.Add(1, new AddBusinessPersonRequest(Member, null, null, null)));
        Assert.Equal("memberone", member.DisplayName);
        Assert.Null(member.Email);

        var external = Dto(await controller.Add(1, new AddBusinessPersonRequest(null, " Pat Doe ", "pat@example.com", "+1 (404) 555-0100")));
        Assert.Equal("Pat Doe", external.DisplayName);
        Assert.Equal("pat@example.com", external.Email);

        Assert.IsType<BadRequestObjectResult>((await controller.Add(1, new AddBusinessPersonRequest(Member, null, null, null))).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.Add(1, new AddBusinessPersonRequest(999, null, null, null))).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.Add(1, new AddBusinessPersonRequest(null, "", null, null))).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.Add(1, new AddBusinessPersonRequest(null, "A", "not-an-email", null))).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.Add(1, new AddBusinessPersonRequest(null, "A", null, "abc"))).Result);
    }

    [Fact]
    public async Task OnePersonCanBeOwnerEmployeeAndAdministratorAtOnce()
    {
        var options = await SeedAsync(nameof(OnePersonCanBeOwnerEmployeeAndAdministratorAtOnce));
        await using var context = new TAGDBContext(options);
        var controller = Controller(context, Creator);
        var person = Dto(await controller.Add(1, new AddBusinessPersonRequest(Member, null, null, null)));

        Assert.False(await BusinessAccess.CanManageAsync(context, 1, Member));
        Dto(await controller.AddOwnership(1, person.PersonId, Owner(40)));
        Dto(await controller.AddEmployment(1, person.PersonId, new EmploymentRequest("Active", " Booker ", Jan1, null)));
        Assert.False(await BusinessAccess.CanManageAsync(context, 1, Member));

        var result = Dto(await controller.SetRoles(1, person.PersonId, new RolesRequest(new List<string?> { "administrator", "BOOKING_MANAGER", "administrator" })));
        Assert.Single(result.Ownerships);
        Assert.Equal("Booker", result.Employments.Single().JobTitle);
        Assert.Equal(new[] { "ADMINISTRATOR", "BOOKING_MANAGER" }, result.Roles);
        Assert.True(await BusinessAccess.CanManageAsync(context, 1, Member));

        var listed = Assert.IsType<OkObjectResult>((await Controller(context, Member).List(1)).Result);
        Assert.Single(Assert.IsType<BusinessPeopleDto>(listed.Value).People);
    }

    [Fact]
    public async Task ActiveOwnershipPercentagesCannotExceedOneHundred()
    {
        var options = await SeedAsync(nameof(ActiveOwnershipPercentagesCannotExceedOneHundred));
        await using var context = new TAGDBContext(options);
        var controller = Controller(context, Creator);
        var a = Dto(await controller.Add(1, new AddBusinessPersonRequest(null, "A", null, null)));
        var b = Dto(await controller.Add(1, new AddBusinessPersonRequest(null, "B", null, null)));

        var first = Dto(await controller.AddOwnership(1, a.PersonId, Owner(60)));
        Assert.IsType<BadRequestObjectResult>((await controller.AddOwnership(1, b.PersonId, Owner(41))).Result);
        Dto(await controller.AddOwnership(1, b.PersonId, Owner(40)));
        Dto(await controller.AddOwnership(1, b.PersonId, Owner(50, new DateOnly(2024, 6, 1))));
        Dto(await controller.AddOwnership(1, a.PersonId, Owner(null)));

        // Editing a row does not count its own old percentage, and a changed percentage is checked again.
        Dto(await controller.UpdateOwnership(1, a.PersonId, first.Ownerships.Single(o => o.OwnershipPercent == 60).OwnershipId, Owner(60, role: "Shareholder")));
        Assert.IsType<BadRequestObjectResult>((await controller.UpdateOwnership(1, a.PersonId, first.Ownerships.Single(o => o.OwnershipPercent == 60).OwnershipId, Owner(61))).Result);
    }

    [Fact]
    public void ValidatorChecksRolesStatusesAndDates()
    {
        var today = new DateOnly(2025, 1, 1);
        Assert.NotEmpty(BusinessPeopleValidator.ValidateOwnership("Boss", 10, Jan1, null, 0, today));
        Assert.NotEmpty(BusinessPeopleValidator.ValidateOwnership("Partner", -1, Jan1, null, 0, today));
        Assert.NotEmpty(BusinessPeopleValidator.ValidateOwnership("Partner", 10, null, null, 0, today));
        Assert.NotEmpty(BusinessPeopleValidator.ValidateOwnership("Partner", 10, Jan1, new DateOnly(2023, 1, 1), 0, today));
        Assert.Empty(BusinessPeopleValidator.ValidateOwnership("Managing Member", null, Jan1, null, 100, today));
        Assert.NotEmpty(BusinessPeopleValidator.ValidateEmployment("Retired", null, null, null));
        Assert.NotEmpty(BusinessPeopleValidator.ValidateEmployment("Active", null, Jan1, new DateOnly(2023, 1, 1)));
        Assert.NotEmpty(BusinessPeopleValidator.ValidateEmployment("Former", new string('x', 101), null, null));
        Assert.Null(BusinessPeopleValidator.NormalizeRoles(new[] { "wizard" }));
        Assert.Empty(BusinessPeopleValidator.NormalizeRoles(null)!);
    }

    [Fact]
    public async Task ExternalContactsCannotBeAdministratorsAndOnlyContactsAreEditable()
    {
        var options = await SeedAsync(nameof(ExternalContactsCannotBeAdministratorsAndOnlyContactsAreEditable));
        await using var context = new TAGDBContext(options);
        var controller = Controller(context, Creator);
        var external = Dto(await controller.Add(1, new AddBusinessPersonRequest(null, "Pat", null, null)));
        var member = Dto(await controller.Add(1, new AddBusinessPersonRequest(Member, null, null, null)));

        Assert.IsType<BadRequestObjectResult>((await controller.SetRoles(1, external.PersonId, new RolesRequest(new List<string?> { "ADMINISTRATOR" }))).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.SetRoles(1, external.PersonId, new RolesRequest(new List<string?> { "nope" }))).Result);
        Assert.Equal("Pat Q", Dto(await controller.UpdateContact(1, external.PersonId, new AddBusinessPersonRequest(null, "Pat Q", null, null))).DisplayName);
        Assert.IsType<BadRequestObjectResult>((await controller.UpdateContact(1, member.PersonId, new AddBusinessPersonRequest(null, "Hacker", null, null))).Result);
    }

    [Fact]
    public async Task RemovingAPersonRemovesTheirRelationshipsAndOthersGetNotFound()
    {
        var options = await SeedAsync(nameof(RemovingAPersonRemovesTheirRelationshipsAndOthersGetNotFound));
        await using var context = new TAGDBContext(options);
        var controller = Controller(context, Creator);
        var person = Dto(await controller.Add(1, new AddBusinessPersonRequest(null, "Pat", null, null)));
        var withOwnership = Dto(await controller.AddOwnership(1, person.PersonId, Owner(10)));
        Dto(await controller.AddEmployment(1, person.PersonId, new EmploymentRequest("Pending", null, null, null)));

        var stranger = Controller(context, Stranger);
        Assert.IsType<NotFoundResult>((await stranger.List(1)).Result);
        Assert.IsType<NotFoundResult>((await stranger.Add(1, new AddBusinessPersonRequest(null, "X", null, null))).Result);
        Assert.IsType<NotFoundResult>(await stranger.Remove(1, person.PersonId));
        Assert.IsType<UnauthorizedResult>((await Controller(context, null).List(1)).Result);
        Assert.IsType<NotFoundResult>((await controller.List(99)).Result);

        Assert.Empty(Dto(await controller.RemoveOwnership(1, person.PersonId, withOwnership.Ownerships.Single().OwnershipId)).Ownerships);
        Assert.IsType<NoContentResult>(await controller.Remove(1, person.PersonId));
        Assert.Empty(context.BusinessPeople);
        Assert.Empty(context.BusinessEmployments);
    }

    [Fact]
    public async Task RemovingTheDesignatedRecipientOrTheirLastOwnershipClearsTheDesignation()
    {
        var options = await SeedAsync(nameof(RemovingTheDesignatedRecipientOrTheirLastOwnershipClearsTheDesignation));
        await using var context = new TAGDBContext(options);
        var controller = Controller(context, Creator);
        var first = Dto(await controller.Add(1, new AddBusinessPersonRequest(null, "A", null, null)));
        var second = Dto(await controller.Add(1, new AddBusinessPersonRequest(null, "B", null, null)));
        var firstOwnership = Dto(await controller.AddOwnership(1, first.PersonId, Owner(10))).Ownerships.Single();
        Dto(await controller.AddOwnership(1, second.PersonId, Owner(10)));
        var business = await context.BusinessEntities.SingleAsync();

        business.PaymentRecipientPersonID = first.PersonId;
        await context.SaveChangesAsync();
        Dto(await controller.RemoveOwnership(1, first.PersonId, firstOwnership.OwnershipId));
        Assert.Null((await context.BusinessEntities.SingleAsync()).PaymentRecipientPersonID);

        business.PaymentRecipientPersonID = second.PersonId;
        await context.SaveChangesAsync();
        Assert.IsType<NoContentResult>(await controller.Remove(1, second.PersonId));
        Assert.Null((await context.BusinessEntities.SingleAsync()).PaymentRecipientPersonID);
    }

    [Fact]
    public async Task AdministratorsSeeTheBusinessInTheirList()
    {
        var options = await SeedAsync(nameof(AdministratorsSeeTheBusinessInTheirList));
        await using var context = new TAGDBContext(options);
        var person = Dto(await Controller(context, Creator).Add(1, new AddBusinessPersonRequest(Member, null, null, null)));
        var business = new BusinessController(context, new BusinessTaxIdProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Member.ToString()) }, "test")) } },
        };

        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<BusinessDto>>(Assert.IsType<OkObjectResult>((await business.GetMine()).Result).Value));
        Dto(await Controller(context, Creator).SetRoles(1, person.PersonId, new RolesRequest(new List<string?> { "ADMINISTRATOR" })));
        Assert.Single(Assert.IsAssignableFrom<IEnumerable<BusinessDto>>(Assert.IsType<OkObjectResult>((await business.GetMine()).Result).Value));
    }
}
