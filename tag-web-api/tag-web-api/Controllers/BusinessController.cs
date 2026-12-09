// <copyright file="BusinessController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;

namespace TAGWEBAPI.Controllers;

/// <summary>Business entities shared by artists and venues. This part serves the country profiles the forms are built from.</summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class BusinessController : ControllerBase
{
    private readonly TAGDBContext context;

    public BusinessController(TAGDBContext context)
    {
        this.context = context;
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
}

public record StructureDto(string Code, string Label);

public record TaxIdTypeDto(string Code, string Label, string? Example, bool RequiresRegion);

public record CountryProfileDto(string Country, List<StructureDto> Structures, List<TaxIdTypeDto> TaxIdTypes);
