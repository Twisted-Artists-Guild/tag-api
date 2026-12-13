// <copyright file="BusinessLinksController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers;

/// <summary>
/// Links between businesses and the artists and venues they operate. Linking needs management rights on both sides, so nobody
/// can attach their business to someone else's artist or venue. Either side can remove a link. Callers without the needed rights
/// get 404, so nothing is revealed about what exists.
/// </summary>
[ApiController]
[Route("api/Business")]
[Authorize]
public class BusinessLinksController : ControllerBase
{
    private readonly TAGDBContext context;

    public BusinessLinksController(TAGDBContext context)
    {
        this.context = context;
    }

    /// <summary>The artists and venues linked to a business. For people who can manage the business.</summary>
    [HttpGet("{businessId:int}/links")]
    public async Task<ActionResult<BusinessLinksDto>> GetLinks(int businessId)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        if (!await this.context.BusinessEntities.AnyAsync(b => b.BusinessEntityID == businessId)
            || !await BusinessAccess.CanManageAsync(this.context, businessId, userId.Value))
        {
            return this.NotFound();
        }

        var artists = await (from link in this.context.BusinessEntityArtists.AsNoTracking()
                             join artist in this.context.Artists.AsNoTracking() on link.ArtistID equals artist.ArtistID
                             where link.BusinessEntityID == businessId
                             orderby artist.Title
                             select new LinkedArtistDto(artist.ArtistID, artist.Title, artist.Path)).ToListAsync();
        var venues = await (from link in this.context.BusinessEntityVenues.AsNoTracking()
                            join venue in this.context.Venues.AsNoTracking() on link.VenueID equals venue.VenueID
                            where link.BusinessEntityID == businessId
                            orderby venue.Name
                            select new LinkedVenueDto(venue.VenueID, venue.Name)).ToListAsync();
        return this.Ok(new BusinessLinksDto(artists, venues));
    }

    /// <summary>The businesses linked to an artist. For people who can manage the artist.</summary>
    [HttpGet("for-artist/{artistId:int}")]
    public async Task<ActionResult<IEnumerable<LinkedBusinessDto>>> ForArtist(int artistId)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        if (!await BusinessAccess.CanManageArtistAsync(this.context, artistId, userId.Value))
        {
            return this.NotFound();
        }

        var ids = await this.context.BusinessEntityArtists.AsNoTracking()
            .Where(l => l.ArtistID == artistId).Select(l => l.BusinessEntityID).ToListAsync();
        return this.Ok(await this.DescribeAsync(ids, userId.Value));
    }

    /// <summary>The businesses linked to a venue. For people who can manage the venue.</summary>
    [HttpGet("for-venue/{venueId:int}")]
    public async Task<ActionResult<IEnumerable<LinkedBusinessDto>>> ForVenue(int venueId)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        if (!await VenueAccess.CanManageAsync(this.context, venueId, userId.Value))
        {
            return this.NotFound();
        }

        var ids = await this.context.BusinessEntityVenues.AsNoTracking()
            .Where(l => l.VenueID == venueId).Select(l => l.BusinessEntityID).ToListAsync();
        return this.Ok(await this.DescribeAsync(ids, userId.Value));
    }

    /// <summary>Links a business to an artist. Needs management rights on both. Linking twice is not an error.</summary>
    [HttpPost("{businessId:int}/artists/{artistId:int}")]
    public async Task<IActionResult> LinkArtist(int businessId, int artistId)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        if (!await this.context.Artists.AnyAsync(a => a.ArtistID == artistId)
            || !await BusinessAccess.CanManageArtistAsync(this.context, artistId, userId.Value)
            || !await this.CanManageExistingBusinessAsync(businessId, userId.Value))
        {
            return this.NotFound();
        }

        if (!await this.context.BusinessEntityArtists.AnyAsync(l => l.BusinessEntityID == businessId && l.ArtistID == artistId))
        {
            this.context.BusinessEntityArtists.Add(new BusinessEntityArtist { BusinessEntityID = businessId, ArtistID = artistId, LinkedByUserID = userId });
            await this.context.SaveChangesAsync();
        }

        return this.NoContent();
    }

    /// <summary>Links a business to a venue. Needs management rights on both. Linking twice is not an error.</summary>
    [HttpPost("{businessId:int}/venues/{venueId:int}")]
    public async Task<IActionResult> LinkVenue(int businessId, int venueId)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        if (!await this.context.Venues.AnyAsync(v => v.VenueID == venueId)
            || !await VenueAccess.CanManageAsync(this.context, venueId, userId.Value)
            || !await this.CanManageExistingBusinessAsync(businessId, userId.Value))
        {
            return this.NotFound();
        }

        if (!await this.context.BusinessEntityVenues.AnyAsync(l => l.BusinessEntityID == businessId && l.VenueID == venueId))
        {
            this.context.BusinessEntityVenues.Add(new BusinessEntityVenue { BusinessEntityID = businessId, VenueID = venueId, LinkedByUserID = userId });
            await this.context.SaveChangesAsync();
        }

        return this.NoContent();
    }

    /// <summary>Removes a link. Allowed for people who manage the business or the artist.</summary>
    [HttpDelete("{businessId:int}/artists/{artistId:int}")]
    public async Task<IActionResult> UnlinkArtist(int businessId, int artistId)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        var link = await this.context.BusinessEntityArtists.FirstOrDefaultAsync(l => l.BusinessEntityID == businessId && l.ArtistID == artistId);
        if (link == null
            || !(await BusinessAccess.CanManageAsync(this.context, businessId, userId.Value)
                || await BusinessAccess.CanManageArtistAsync(this.context, artistId, userId.Value)))
        {
            return this.NotFound();
        }

        this.context.BusinessEntityArtists.Remove(link);
        await this.context.SaveChangesAsync();
        return this.NoContent();
    }

    /// <summary>Removes a link. Allowed for people who manage the business or the venue.</summary>
    [HttpDelete("{businessId:int}/venues/{venueId:int}")]
    public async Task<IActionResult> UnlinkVenue(int businessId, int venueId)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        var link = await this.context.BusinessEntityVenues.FirstOrDefaultAsync(l => l.BusinessEntityID == businessId && l.VenueID == venueId);
        if (link == null
            || !(await BusinessAccess.CanManageAsync(this.context, businessId, userId.Value)
                || await VenueAccess.CanManageAsync(this.context, venueId, userId.Value)))
        {
            return this.NotFound();
        }

        this.context.BusinessEntityVenues.Remove(link);
        await this.context.SaveChangesAsync();
        return this.NoContent();
    }

    private async Task<bool> CanManageExistingBusinessAsync(int businessId, int userId) =>
        await this.context.BusinessEntities.AnyAsync(b => b.BusinessEntityID == businessId)
        && await BusinessAccess.CanManageAsync(this.context, businessId, userId);

    // Only the name, status and whether the caller may open it: the details belong to the business's own managers.
    private async Task<List<LinkedBusinessDto>> DescribeAsync(IReadOnlyCollection<int> businessIds, int userId)
    {
        var businesses = await this.context.BusinessEntities.AsNoTracking()
            .Where(b => businessIds.Contains(b.BusinessEntityID))
            .OrderBy(b => b.LegalName)
            .Select(b => new { b.BusinessEntityID, b.PublicName, b.LegalName, b.Status })
            .ToListAsync();

        var result = new List<LinkedBusinessDto>();
        foreach (var business in businesses)
        {
            result.Add(new LinkedBusinessDto(
                business.BusinessEntityID,
                business.PublicName ?? business.LegalName,
                business.Status,
                await BusinessAccess.CanManageAsync(this.context, business.BusinessEntityID, userId)));
        }

        return result;
    }
}

public record LinkedArtistDto(int ArtistId, string Title, string Path);

public record LinkedVenueDto(int VenueId, string Name);

public record BusinessLinksDto(List<LinkedArtistDto> Artists, List<LinkedVenueDto> Venues);

public record LinkedBusinessDto(int BusinessEntityId, string Name, string Status, bool CanManage);
