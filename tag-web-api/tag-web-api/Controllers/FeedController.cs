// <copyright file="FeedController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text.RegularExpressions;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using TAGWEBAPI.Services;

namespace TAGWEBAPI.Controllers;

[Route("api/[controller]")]
[ApiController]
public class FeedController : ControllerBase
{
    private readonly TAGDBContext _context;
    private readonly INewsService _news;
    private readonly ILogger<FeedController> _logger;
    private static readonly Random _rng = new();

    public FeedController(TAGDBContext context, INewsService news, ILogger<FeedController> logger)
    {
        _context = context;
        _news = news;
        _logger = logger;
    }

    // GET: api/Feed — Main bloomscroll feed (paginated, with sub-algorithm filtering)
    [HttpGet]
    public async Task<ActionResult<object>> GetFeed(
        [FromQuery] string? algorithm = "latest",
        [FromQuery] string? entityType = null,
        [FromQuery] int? entityId = null,
        [FromQuery] int? userId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        var query = _context.Set<FeedPost>()
            .Where(p => p.IsPublished && !p.IsModerationBlocked)
            .Include(p => p.Author)
            .Include(p => p.Picture)
            .AsQueryable();

        // Sub-algorithm filters
        if (!string.IsNullOrEmpty(entityType) && entityId.HasValue)
        {
            query = query.Where(p =>
                (p.AuthorEntityType != null && p.AuthorEntityType.ToLower() == entityType.ToLower() && p.AuthorEntityID == entityId.Value) ||
                (p.SharedEntityType != null && p.SharedEntityType.ToLower() == entityType.ToLower() && p.SharedEntityID == entityId.Value));
        }

        if (userId.HasValue)
        {
            query = query.Where(p => p.AuthorUserID == userId.Value);
        }

        // Sorting algorithm
        query = algorithm?.ToLower() switch
        {
            "trending" => query.OrderByDescending(p => p.Impressions.Count).ThenByDescending(p => p.CreatedAt),
            "oldest" => query.OrderBy(p => p.CreatedAt),
            _ => query.OrderByDescending(p => p.CreatedAt), // "latest" default
        };

        var totalCount = await query.CountAsync();

        var posts = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        var items = new List<FeedPostSummaryDTO>();
        foreach (var post in posts)
        {
            items.Add(await MapToSummary(post));
        }

        return new
        {
            items,
            totalCount,
            page,
            pageSize,
            totalPages = (int)Math.Ceiling((double)totalCount / pageSize),
            algorithm,
        };
    }

    // GET: api/Feed/{id}
    [HttpGet("{id}")]
    public async Task<ActionResult<FeedPostSummaryDTO>> GetById(int id)
    {
        var post = await _context.Set<FeedPost>()
            .Include(p => p.Author)
            .Include(p => p.Picture)
            .FirstOrDefaultAsync(p => p.FeedPostID == id && p.IsPublished && !p.IsModerationBlocked);

        if (post == null) return NotFound();
        return await MapToSummary(post);
    }

    // POST: api/Feed
    [HttpPost]
    public async Task<ActionResult<FeedPostSummaryDTO>> Create(CreateFeedPostDTO dto, [FromQuery] int authorUserId)
    {
        var post = new FeedPost
        {
            AuthorUserID = authorUserId,
            AuthorEntityType = dto.AuthorEntityType,
            AuthorEntityID = dto.AuthorEntityID,
            PostType = dto.PostType ?? "General",
            Body = dto.Body,
            Body_Plaintext = StripHtml(dto.Body),
            SharedEntityType = dto.SharedEntityType,
            SharedEntityID = dto.SharedEntityID,
            SharedURL = await BuildShareUrlAsync(dto.SharedEntityType, dto.SharedEntityID),
            PictureID = dto.PictureID,
            IsPublished = true,
            CreatedAt = DateTime.UtcNow,
        };

        _context.Set<FeedPost>().Add(post);
        await _context.SaveChangesAsync();

        // Reload with navigation
        var saved = await _context.Set<FeedPost>()
            .Include(p => p.Author)
            .Include(p => p.Picture)
            .FirstAsync(p => p.FeedPostID == post.FeedPostID);

        return CreatedAtAction(nameof(GetById), new { id = post.FeedPostID }, await MapToSummary(saved));
    }

    /// <summary>Shares current public article content as the signed-in author or editor, independently of article saves.</summary>
    [Authorize, HttpPost("articles")]
    [ProducesResponseType<FeedPostSummaryDTO>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FeedPostSummaryDTO>> ShareArticle(ShareArticleRequest request, CancellationToken cancellationToken)
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (!int.TryParse(claim, out var userId) || userId <= 0) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request.Body) || request.Body.Length > 5000
            || request.EntityID <= 0 || request.EntityType is not ("News" or "Blog"))
            return Problem(statusCode: 400, title: "Choose an article and enter a Post Body of 1-5000 characters.");
        var account = await _context.Users.FirstOrDefaultAsync(user => user.UserID == userId, cancellationToken);
        if (account == null || account.MembershipBanned || account.IsModerationBlocked) return Forbid();
        try
        {
            string path;
            if (request.EntityType == "News")
            {
                await _news.GetWorkspaceAsync(User, request.EntityID, cancellationToken);
                var article = await _news.GetAsync(request.EntityID, null, cancellationToken);
                path = $"/news/{Uri.EscapeDataString(article.Story.Path)}";
            }
            else
            {
                var article = await _context.Blogs.AsNoTracking().FirstOrDefaultAsync(
                    blog => blog.BlogID == request.EntityID && blog.StatusID == BlogStatus.Published, cancellationToken);
                if (article == null) return NotFound();
                if (article.UserID != userId && !User.IsInRole("admin") && !User.HasClaim("roles", "admin")
                    && !User.IsInRole("staff") && !User.HasClaim("roles", "staff") && !User.HasClaim("permissions", "blog:update"))
                    return Forbid();
                path = $"/blogs/{Uri.EscapeDataString(article.Path)}";
            }
            var post = new FeedPost
            {
                AuthorUserID = userId, Author = account, PostType = $"Share{request.EntityType}",
                Body = request.Body.Trim(), Body_Plaintext = request.Body.Trim(),
                SharedEntityType = request.EntityType, SharedEntityID = request.EntityID, SharedURL = path,
            };
            _context.Set<FeedPost>().Add(post);
            await _context.SaveChangesAsync(cancellationToken);
            return CreatedAtAction(nameof(GetById), new { id = post.FeedPostID }, await MapToSummary(post));
        }
        catch (NewsRequestException exception)
        {
            _logger.LogWarning("Article share rejected: {Status} {Reason}", exception.StatusCode, exception.Message);
            return Problem(statusCode: exception.StatusCode, title: exception.Message);
        }
        catch (DbUpdateException exception)
        {
            _logger.LogError(exception, "Failed to share article to feed.");
            return Problem(statusCode: 500, title: "Unable to post to the feed.");
        }
    }

    // DELETE: api/Feed/{id}
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id, [FromQuery] int userId)
    {
        var post = await _context.Set<FeedPost>().FindAsync(id);
        if (post == null) return NotFound();
        if (post.AuthorUserID != userId) return Forbid();

        post.IsPublished = false;
        post.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    // POST: api/Feed/suggest-hello-world — Generate a quirky first post
    [HttpPost("suggest-hello-world")]
    public async Task<ActionResult<FeedPostSummaryDTO>> SuggestHelloWorld(SuggestHelloWorldDTO dto, [FromQuery] int userId)
    {
        string entityName = "the universe";
        string entityPath = "";
        string? authorEntityType = dto.EntityType;
        int? authorEntityID = dto.EntityID;

        if (string.Equals(dto.EntityType, "Artist", StringComparison.OrdinalIgnoreCase) && dto.EntityID.HasValue)
        {
            var artist = await _context.Artists.FindAsync(dto.EntityID.Value);
            if (artist != null)
            {
                entityName = StripHtml(artist.Title) ?? "this artist";
                entityPath = $"/artists/{artist.Path}";
            }
        }
        else if (string.Equals(dto.EntityType, "Listing", StringComparison.OrdinalIgnoreCase) && dto.EntityID.HasValue)
        {
            var listing = await _context.Listings.Include(l => l.Artist).FirstOrDefaultAsync(l => l.ListingID == dto.EntityID.Value);
            if (listing != null)
            {
                entityName = StripHtml(listing.Title) ?? "this masterpiece";
                entityPath = $"/artists/{listing.Artist?.Path}/listings/{listing.Path}";
                authorEntityType = "Artist";
                authorEntityID = listing.ArtistID;
            }
        }

        var quips = new[]
        {
            $"🎨 *clears throat* \n\nHello world, it's {entityName}. We've arrived and we brought art. You're welcome.",
            $"🌱 {entityName} just sprouted from the creative void. Please water us with follows and reactions. We thrive on validation.",
            $"📢 BREAKING: {entityName} has officially joined the feed. Local art scene reportedly \"shook.\" More at 11.",
            $"✨ Plot twist: {entityName} exists now. The main character energy is immaculate. No notes.",
            $"🚀 Houston, {entityName} has launched. Trajectory: straight into your bloomscroll. ETA: right now.",
            $"🎭 {entityName} enters stage left. The audience gasps. A single rose is thrown. This is our origin story.",
            $"🖼️ Someone told {entityName} to \"put yourself out there.\" So here we are. Out here. Thriving. Slightly nervous.",
            $"🌊 {entityName} is making waves. Tiny ones, for now. But every tsunami starts with a vibe check.",
            $"🎪 Roll up, roll up! {entityName} has joined the guild. Tricks include: making art and pretending to be chill about it.",
            $"🔮 The algorithm whispered: \"{entityName} is about to do something cool.\" We don't know what yet. But stay tuned.",
        };

        var body = quips[_rng.Next(quips.Length)];

        var post = new FeedPost
        {
            AuthorUserID = userId,
            AuthorEntityType = authorEntityType,
            AuthorEntityID = authorEntityID,
            PostType = "HelloWorld",
            Body = body,
            Body_Plaintext = body,
            SharedEntityType = dto.EntityType,
            SharedEntityID = dto.EntityID,
            SharedURL = entityPath,
            IsPublished = true,
            IsSuggestedPost = true,
            CreatedAt = DateTime.UtcNow,
        };

        _context.Set<FeedPost>().Add(post);
        await _context.SaveChangesAsync();

        var saved = await _context.Set<FeedPost>()
            .Include(p => p.Author)
            .Include(p => p.Picture)
            .FirstAsync(p => p.FeedPostID == post.FeedPostID);

        return CreatedAtAction(nameof(GetById), new { id = post.FeedPostID }, await MapToSummary(saved));
    }

    // ── Helpers ──────────────────────────────────────────────────────

    private async Task<string?> BuildShareUrlAsync(string? entityType, int? entityId)
    {
        if (string.IsNullOrEmpty(entityType) || !entityId.HasValue) return null;

        return entityType.ToLower() switch
        {
            "listing" => $"/listings/{entityId.Value}",
            "artist" => $"/artists/{entityId.Value}",
            "event" => $"/events/{entityId.Value}",
            "vendor" => $"/vendors/{entityId.Value}",
            "venue" => await GetPublicVenuePathAsync(entityId.Value),
            _ => null,
        };
    }

    // The venue page lives at /venue/{slug}, and the slug comes from the venue name. Venues that are not public have no link.
    private async Task<string?> GetPublicVenuePathAsync(int venueId)
    {
        var name = await _context.Venues.AsNoTracking()
            .Where(v => v.VenueID == venueId && v.IsPublished && !v.IsModerationBlocked)
            .Select(v => v.Name)
            .FirstOrDefaultAsync();

        var slug = name == null ? string.Empty : VenueController.ToSlug(name);
        return slug.Length == 0 ? null : $"/venue/{slug}";
    }

    private async Task<FeedPostSummaryDTO> MapToSummary(FeedPost post)
    {
        string? authorEntityName = null;
        string? authorEntityPath = null;
        object? sharedPreview = null;

        // Resolve author entity name
        if (!string.IsNullOrEmpty(post.AuthorEntityType) && post.AuthorEntityID.HasValue)
        {
            if (string.Equals(post.AuthorEntityType, "Artist", StringComparison.OrdinalIgnoreCase))
            {
                var artist = await _context.Artists.AsNoTracking().Include(a => a.ProfilePic)
                    .FirstOrDefaultAsync(a => a.ArtistID == post.AuthorEntityID.Value);
                if (artist != null) { authorEntityName = StripHtml(artist.Title); authorEntityPath = $"/artists/{artist.Path}"; }
            }
            else if (string.Equals(post.AuthorEntityType, "Vendor", StringComparison.OrdinalIgnoreCase))
            {
                var vendor = await _context.Vendors.AsNoTracking().FirstOrDefaultAsync(v => v.VendorID == post.AuthorEntityID.Value);
                if (vendor != null) { authorEntityName = StripHtml(vendor.CompanyName); }
            }
            else if (string.Equals(post.AuthorEntityType, "Venue", StringComparison.OrdinalIgnoreCase))
            {
                // A venue that is not public shows no name and no link, so a draft venue is never revealed.
                var venue = await _context.Venues.AsNoTracking()
                    .FirstOrDefaultAsync(v => v.VenueID == post.AuthorEntityID.Value && v.IsPublished && !v.IsModerationBlocked);
                if (venue != null)
                {
                    authorEntityName = StripHtml(venue.Name);
                    authorEntityPath = $"/venue/{VenueController.ToSlug(venue.Name)}";
                }
            }
        }

        // Resolve shared entity preview
        if (!string.IsNullOrEmpty(post.SharedEntityType) && post.SharedEntityID.HasValue)
        {
            sharedPreview = await BuildSharedPreview(post.SharedEntityType, post.SharedEntityID.Value);
        }

        // Posts saved before the venue page link was fixed hold an old /venues/{id} address, so it is rebuilt each time.
        var sharedUrl = string.Equals(post.SharedEntityType, "Venue", StringComparison.OrdinalIgnoreCase) && post.SharedEntityID.HasValue
            ? await GetPublicVenuePathAsync(post.SharedEntityID.Value)
            : post.SharedURL;

        var reactionCount = await _context.Set<FeedPostImpression>()
            .CountAsync(i => i.FeedPostId == post.FeedPostID);

        var commentCount = await _context.Comments
            .CountAsync(c => c.TargetType == CommentTargetType.FeedPost && c.TargetId == post.FeedPostID && !c.IsDeleted);

        var isArticle = string.Equals(post.SharedEntityType, "News", StringComparison.OrdinalIgnoreCase)
            || string.Equals(post.SharedEntityType, "Blog", StringComparison.OrdinalIgnoreCase);
        return new FeedPostSummaryDTO
        {
            FeedPostID = post.FeedPostID,
            AuthorUserID = post.AuthorUserID,
            AuthorName = post.Author?.PreferredName ?? post.Author?.Username ?? post.Author?.FirstName,
            AuthorImage = post.Author?.ProfilePic?.URL,
            AuthorEntityType = post.AuthorEntityType,
            AuthorEntityID = post.AuthorEntityID,
            AuthorEntityName = authorEntityName,
            AuthorEntityPath = authorEntityPath,
            PostType = post.PostType,
            Body = post.Body,
            Body_Plaintext = post.Body_Plaintext,
            SharedEntityType = post.SharedEntityType,
            SharedEntityID = post.SharedEntityID,
            SharedURL = isArticle ? null : post.SharedURL,
            SharedEntityPreview = sharedPreview,
            PictureID = post.PictureID,
            PictureURL = post.Picture?.URL,
            IsSuggestedPost = post.IsSuggestedPost,
            CreatedAt = post.CreatedAt,
            CommentCount = commentCount,
            ReactionCount = reactionCount,
        };
    }

    private async Task<object?> BuildSharedPreview(string entityType, int entityId)
    {
        if (string.Equals(entityType, "News", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var detail = await _news.GetAsync(entityId, null, HttpContext.RequestAborted);
                return new
                {
                    type = "News", news = detail.Story,
                    images = detail.GalleryItems.Where(item => item.PictureID.HasValue && item.Url != null)
                        .Where(item => item.PictureID != detail.Story.CoverPic?.PictureID).Take(4)
                        .Select(item => new { url = item.Url, alt = item.Caption }),
                };
            }
            catch (NewsRequestException exception) when (exception.StatusCode == 404)
            {
                return new { type = "News", unavailable = true, title = "This news article is no longer available." };
            }
        }

        if (string.Equals(entityType, "Blog", StringComparison.OrdinalIgnoreCase))
        {
            var blog = await _context.Blogs.AsNoTracking().Include(item => item.CoverPic)
                .Include(item => item.User).ThenInclude(user => user.ProfilePic)
                .Include(item => item.Gallery!).ThenInclude(gallery => gallery.GalleryItems).ThenInclude(item => item.Picture)
                .FirstOrDefaultAsync(item => item.BlogID == entityId && item.StatusID == BlogStatus.Published);
            if (blog == null)
                return new { type = "Blog", unavailable = true, title = "This blog article is no longer available." };
            return new
            {
                type = "Blog",
                blog = new
                {
                    blog.BlogID, title = StripHtml(blog.Title), byline = StripHtml(blog.Byline), blog.Path, blog.Created,
                    coverPic = blog.CoverPic == null ? null : new { url = blog.CoverPic.URL, altText = blog.CoverPic.AltText },
                    image = blog.CoverPic?.URL ?? blog.Gallery?.GalleryItems.OrderBy(item => item.SortOrder)
                        .FirstOrDefault(item => item.Picture != null)?.Picture?.URL,
                    user = new { username = blog.User?.Username, preferredName = blog.User?.PreferredName,
                        profilePic = new { url = blog.User?.ProfilePic?.URL } },
                },
                images = blog.Gallery?.GalleryItems.Where(item => item.Picture != null && item.PictureID != blog.CoverPicID)
                    .OrderBy(item => item.SortOrder).Take(4)
                    .Select(item => new { url = item.Picture!.URL, alt = item.CaptionOverride ?? item.Picture.AltText }),
            };
        }

        if (string.Equals(entityType, "Listing", StringComparison.OrdinalIgnoreCase))
        {
            var listing = await _context.Listings.AsNoTracking().Include(l => l.CoverPic).Include(l => l.Artist)
                .FirstOrDefaultAsync(l => l.ListingID == entityId && l.IsPublished && !l.IsModerationBlocked);
            if (listing == null) return null;
            return new { type = "Listing", id = listing.ListingID, title = StripHtml(listing.Title), image = listing.CoverPic?.URL, price = listing.Price, artistName = StripHtml(listing.Artist?.Title), path = $"/artists/{listing.Artist?.Path}/listings/{listing.Path}" };
        }

        if (string.Equals(entityType, "Artist", StringComparison.OrdinalIgnoreCase))
        {
            var artist = await _context.Artists.AsNoTracking().Include(a => a.ProfilePic)
                .FirstOrDefaultAsync(a => a.ArtistID == entityId && a.IsPublished && !a.IsModerationBlocked);
            if (artist == null) return null;
            return new { type = "Artist", id = artist.ArtistID, title = StripHtml(artist.Title), image = artist.ProfilePic?.URL, byline = StripHtml(artist.Byline), path = $"/artists/{artist.Path}" };
        }

        if (string.Equals(entityType, "Event", StringComparison.OrdinalIgnoreCase))
        {
            var evt = await _context.Events.AsNoTracking().Include(e => e.Venue)
                .FirstOrDefaultAsync(e => e.EventID == entityId && e.StatusID == EventStatus.Published);
            if (evt == null) return null;
            return new { type = "Event", id = evt.EventID, title = StripHtml(evt.Title), venue = StripHtml(evt.Venue?.Name), startTime = evt.StartTime, path = $"/events/{evt.Path}" };
        }

        if (string.Equals(entityType, "Venue", StringComparison.OrdinalIgnoreCase))
        {
            var venue = await _context.Venues.AsNoTracking().Include(v => v.LogoPic)
                .FirstOrDefaultAsync(v => v.VenueID == entityId && v.IsPublished && !v.IsModerationBlocked);
            if (venue == null) return null;

            var description = VenueController.CoalescePlaintext(venue.Description_Plaintext, venue.Description);
            if (description != null && description.Length > 160) description = description[..160].TrimEnd() + "…";
            return new { type = "Venue", id = venue.VenueID, title = VenueController.CoalescePlaintext(venue.Name_Plaintext, venue.Name), image = venue.LogoPic?.URL, byline = description, path = $"/venue/{VenueController.ToSlug(venue.Name)}" };
        }

        return null;
    }

    private static string? StripHtml(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        var noTags = Regex.Replace(value, "(?is)<[^>]+>", " ");
        return noTags.Replace("&nbsp;", " ").Replace("&amp;", "&").Trim();
    }
}