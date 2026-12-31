// <copyright file="FavoritesController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers;

public class AddFavoriteRequest
{
    public string? TargetType { get; set; }

    public int TargetId { get; set; }
}

public class FavoriteItemDto
{
    public int FavoriteId { get; set; }

    public string TargetType { get; set; } = string.Empty;

    public int TargetId { get; set; }

    public DateTime FavoriteDate { get; set; }

    public string Label { get; set; } = string.Empty;

    public string Href { get; set; } = string.Empty;

    public string? ImageUrl { get; set; }
}

/// <summary>
/// A member's favorite artists, listings, venues and events. The member always comes from the token, so nobody can read or change
/// another member's favorites. Only public items can be favorited, and the navbar list leaves out items that are no longer public
/// and events that have ended.
/// </summary>
[ApiController]
[Route("api/favorites")]
[Authorize]
public class FavoritesController : ControllerBase
{
    public const int MaxFavoritesPerUser = 500;
    public const int NavbarItemsPerType = 20;

    private readonly TAGDBContext context;

    public FavoritesController(TAGDBContext context)
    {
        this.context = context;
    }

    /// <summary>My favorites as plain references (no display details), newest first. Optional type filter.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? type = null)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        var query = this.context.UserFavorites.AsNoTracking().Where(f => f.UserID == userId.Value);
        if (!string.IsNullOrWhiteSpace(type))
        {
            var normalized = UserFavorite.NormalizeTargetType(type);
            if (normalized == null)
            {
                return this.BadRequest(new { message = "Unknown favorite type." });
            }

            query = query.Where(f => f.TargetType == normalized);
        }

        var favorites = await query
            .OrderByDescending(f => f.FavoriteDate)
            .ThenByDescending(f => f.UserFavoriteID)
            .Select(f => new { favoriteId = f.UserFavoriteID, targetType = f.TargetType, targetId = f.TargetID, favoriteDate = f.FavoriteDate })
            .ToListAsync()
            .ConfigureAwait(false);
        return this.Ok(favorites);
    }

    /// <summary>My favorites with labels, links and images, grouped by type, for the navbar.</summary>
    [HttpGet("seed-navbar")]
    public async Task<IActionResult> SeedNavbar()
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        var favorites = await this.context.UserFavorites.AsNoTracking()
            .Where(f => f.UserID == userId.Value)
            .OrderByDescending(f => f.FavoriteDate)
            .ThenByDescending(f => f.UserFavoriteID)
            .ToListAsync()
            .ConfigureAwait(false);

        var groups = new Dictionary<string, List<FavoriteItemDto>>();
        foreach (var type in UserFavorite.TargetTypes)
        {
            var ofType = favorites.Where(f => f.TargetType == type).ToList();
            var resolved = await this.ResolveAsync(type, ofType.Select(f => f.TargetID).ToList(), includeEndedEvents: false).ConfigureAwait(false);
            var items = new List<FavoriteItemDto>();
            foreach (var favorite in ofType)
            {
                if (resolved.TryGetValue(favorite.TargetID, out var item))
                {
                    item.FavoriteId = favorite.UserFavoriteID;
                    item.FavoriteDate = favorite.FavoriteDate;
                    items.Add(item);
                    if (items.Count == NavbarItemsPerType)
                    {
                        break;
                    }
                }
            }

            groups[ToGroupName(type)] = items;
        }

        return this.Ok(groups);
    }

    /// <summary>Adds a favorite. Adding the same item again is harmless and returns the existing favorite.</summary>
    [HttpPost]
    public async Task<IActionResult> Add([FromBody] AddFavoriteRequest request)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        var type = UserFavorite.NormalizeTargetType(request?.TargetType);
        if (type == null || request!.TargetId <= 0)
        {
            return this.BadRequest(new { message = "A favorite type (Artist, Listing, Venue or Event) and an item id are required." });
        }

        var existing = await this.context.UserFavorites
            .FirstOrDefaultAsync(f => f.UserID == userId.Value && f.TargetType == type && f.TargetID == request.TargetId)
            .ConfigureAwait(false);
        if (existing != null)
        {
            return this.Ok(ToReference(existing));
        }

        var resolved = await this.ResolveAsync(type, new List<int> { request.TargetId }, includeEndedEvents: true).ConfigureAwait(false);
        if (!resolved.ContainsKey(request.TargetId))
        {
            return this.NotFound(new { message = "That item was not found." });
        }

        var count = await this.context.UserFavorites.CountAsync(f => f.UserID == userId.Value).ConfigureAwait(false);
        if (count >= MaxFavoritesPerUser)
        {
            return this.Conflict(new { message = $"You can save up to {MaxFavoritesPerUser} favorites. Remove some to add more." });
        }

        var favorite = new UserFavorite { UserID = userId.Value, TargetType = type, TargetID = request.TargetId, FavoriteDate = DateTime.UtcNow };
        this.context.UserFavorites.Add(favorite);
        try
        {
            await this.context.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // A concurrent request saved the same favorite first.
            this.context.Entry(favorite).State = EntityState.Detached;
            var saved = await this.context.UserFavorites.AsNoTracking()
                .FirstOrDefaultAsync(f => f.UserID == userId.Value && f.TargetType == type && f.TargetID == request.TargetId)
                .ConfigureAwait(false);
            if (saved == null)
            {
                throw;
            }

            return this.Ok(ToReference(saved));
        }

        return this.StatusCode(StatusCodes.Status201Created, ToReference(favorite));
    }

    /// <summary>Removes a favorite. Removing one that is not saved is harmless.</summary>
    [HttpDelete("{targetType}/{targetId:int}")]
    public async Task<IActionResult> Remove(string targetType, int targetId)
    {
        var userId = VenueAccess.GetUserId(this.User);
        if (userId == null)
        {
            return this.Unauthorized();
        }

        var type = UserFavorite.NormalizeTargetType(targetType);
        if (type == null)
        {
            return this.BadRequest(new { message = "Unknown favorite type." });
        }

        var favorite = await this.context.UserFavorites
            .FirstOrDefaultAsync(f => f.UserID == userId.Value && f.TargetType == type && f.TargetID == targetId)
            .ConfigureAwait(false);
        if (favorite != null)
        {
            this.context.UserFavorites.Remove(favorite);
            await this.context.SaveChangesAsync().ConfigureAwait(false);
        }

        return this.NoContent();
    }

    private static object ToReference(UserFavorite favorite) =>
        new { favoriteId = favorite.UserFavoriteID, targetType = favorite.TargetType, targetId = favorite.TargetID, favoriteDate = favorite.FavoriteDate };

    private static string ToGroupName(string type) => type switch
    {
        UserFavorite.Artist => "artists",
        UserFavorite.Listing => "listings",
        UserFavorite.Venue => "venues",
        _ => "events",
    };

    /// <summary>Display details of the public items among <paramref name="ids"/>, keyed by item id.</summary>
    private async Task<Dictionary<int, FavoriteItemDto>> ResolveAsync(string type, List<int> ids, bool includeEndedEvents)
    {
        var result = new Dictionary<int, FavoriteItemDto>();
        if (ids.Count == 0)
        {
            return result;
        }

        switch (type)
        {
            case UserFavorite.Artist:
                var artists = await this.context.Artists.AsNoTracking()
                    .Where(a => ids.Contains(a.ArtistID) && a.IsPublished && !a.IsModerationBlocked)
                    .Select(a => new
                    {
                        a.ArtistID,
                        a.Title,
                        a.Title_Plaintext,
                        a.Path,
                        Image = a.ProfilePic != null ? (a.ProfilePic.ThumbnailURL ?? a.ProfilePic.URL) : (a.LogoPic != null ? (a.LogoPic.ThumbnailURL ?? a.LogoPic.URL) : null),
                    })
                    .ToListAsync().ConfigureAwait(false);
                foreach (var a in artists)
                {
                    result[a.ArtistID] = Item(type, a.ArtistID, a.Title_Plaintext ?? a.Title, $"/artists/{Uri.EscapeDataString(a.Path ?? string.Empty)}", a.Image);
                }

                break;
            case UserFavorite.Listing:
                var listings = await this.context.Listings.AsNoTracking()
                    .Where(l => ids.Contains(l.ListingID) && l.IsPublished && !l.IsModerationBlocked && l.Artist.IsPublished && !l.Artist.IsModerationBlocked)
                    .Select(l => new
                    {
                        l.ListingID,
                        l.Title,
                        l.Title_Plaintext,
                        l.Path,
                        ArtistPath = l.Artist.Path,
                        Image = l.CoverPic != null ? (l.CoverPic.ThumbnailURL ?? l.CoverPic.URL) : null,
                    })
                    .ToListAsync().ConfigureAwait(false);
                foreach (var l in listings)
                {
                    result[l.ListingID] = Item(type, l.ListingID, l.Title_Plaintext ?? l.Title, $"/artists/{Uri.EscapeDataString(l.ArtistPath ?? string.Empty)}/listings/{Uri.EscapeDataString(l.Path ?? string.Empty)}", l.Image);
                }

                break;
            case UserFavorite.Venue:
                var venues = await this.context.Venues.AsNoTracking()
                    .Where(v => ids.Contains(v.VenueID) && v.IsPublished && !v.IsModerationBlocked)
                    .Select(v => new
                    {
                        v.VenueID,
                        v.Name,
                        v.Name_Plaintext,
                        Image = v.LogoPic != null ? (v.LogoPic.ThumbnailURL ?? v.LogoPic.URL) : (v.ProfilePic != null ? (v.ProfilePic.ThumbnailURL ?? v.ProfilePic.URL) : null),
                    })
                    .ToListAsync().ConfigureAwait(false);
                foreach (var v in venues)
                {
                    result[v.VenueID] = Item(type, v.VenueID, v.Name_Plaintext ?? v.Name, $"/venue/{Uri.EscapeDataString(VenueController.ToSlug(v.Name))}", v.Image);
                }

                break;
            default:
                var now = DateTime.UtcNow;
                var events = await this.context.Events.AsNoTracking()
                    .Where(e => ids.Contains(e.EventID) && e.StatusID == EventStatus.Published && (includeEndedEvents || e.EndTime >= now))
                    .Select(e => new
                    {
                        e.EventID,
                        e.Title,
                        e.Title_Plaintext,
                        e.Path,
                        Image = e.CoverPic != null ? (e.CoverPic.ThumbnailURL ?? e.CoverPic.URL) : null,
                    })
                    .ToListAsync().ConfigureAwait(false);
                foreach (var e in events)
                {
                    result[e.EventID] = Item(type, e.EventID, e.Title_Plaintext ?? e.Title, $"/events/{Uri.EscapeDataString(e.Path ?? string.Empty)}", e.Image);
                }

                break;
        }

        return result;
    }

    private static FavoriteItemDto Item(string type, int id, string? label, string href, string? image) =>
        new() { TargetType = type, TargetId = id, Label = label ?? string.Empty, Href = href, ImageUrl = image };
}
