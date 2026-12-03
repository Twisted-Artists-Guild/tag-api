// <copyright file="news-service.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TAGWEBAPI.Data;
using TAGWEBAPI.DTOs;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Services;

public interface INewsService
{
    Task<NewsMediaAccessResponse> MediaAccessAsync(ClaimsPrincipal user, int id, CancellationToken cancellationToken);
    Task<NewsStoryResponse> AddGalleryVideoAsync(ClaimsPrincipal user, int id, AddNewsGalleryVideoRequest request, CancellationToken cancellationToken);
    Task<NewsListResponse> ListAsync(int? cursor, int pageSize, CancellationToken cancellationToken);
    Task<NewsStoryResponse> GetAsync(int? id, string? path, CancellationToken cancellationToken);
    Task<NewsListResponse> ListWorkspaceAsync(ClaimsPrincipal user, int? cursor, int pageSize, NewsStatus? status, CancellationToken cancellationToken, bool mine = false);
    Task<NewsStoryResponse> GetWorkspaceAsync(ClaimsPrincipal user, int id, CancellationToken cancellationToken);
    Task<NewsStoryResponse> CreateAsync(ClaimsPrincipal user, CreateNewsRequest request, CancellationToken cancellationToken);
    Task<NewsStoryResponse> UpdateAsync(ClaimsPrincipal user, int id, UpdateNewsRequest request, CancellationToken cancellationToken);
    Task<NewsStoryResponse> ReviseAsync(ClaimsPrincipal user, int id, UpdateNewsRequest request, CancellationToken cancellationToken);
    Task<NewsStoryResponse> UpdateMediaAsync(ClaimsPrincipal user, int id, UpdateNewsMediaRequest request, CancellationToken cancellationToken);
    Task<NewsStoryResponse> ChangeStatusAsync(ClaimsPrincipal user, int id, ChangeNewsStatusRequest request, CancellationToken cancellationToken);
    Task<NewsAccessResponse> AccessAsync(ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<NewsMyApplicationResponse> MyApplicationAsync(ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<NewsApplicationResponse> SubmitApplicationAsync(ClaimsPrincipal user, SubmitNewsApplicationRequest request, CancellationToken cancellationToken);
    Task<NewsApplicationResponse> UpdateApplicationAsync(ClaimsPrincipal user, UpdateNewsApplicationRequest request, CancellationToken cancellationToken);
    Task<NewsApplicationListResponse> ListApplicationsAsync(ClaimsPrincipal user, int? cursor, int pageSize, CancellationToken cancellationToken);
    Task<NewsApplicationResponse> ReviewApplicationAsync(ClaimsPrincipal user, int userId, ReviewNewsApplicationRequest request, CancellationToken cancellationToken);
    Task<NewsMediaListResponse> MediaAsync(ClaimsPrincipal user, string type, int? storyId, int? cursor, int pageSize, CancellationToken cancellationToken);
}

public sealed class NewsService(TAGDBContext context) : INewsService
{
    public async Task<NewsMediaAccessResponse> MediaAccessAsync(ClaimsPrincipal user, int id, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        var story = await FindAsync(id, cancellationToken);
        RequireEditable(story, actor);
        return new(actor.Id, true);
    }

    public async Task<NewsStoryResponse> AddGalleryVideoAsync(ClaimsPrincipal user, int id, AddNewsGalleryVideoRequest request, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        var story = await FindAsync(id, cancellationToken);
        RequireEditable(story, actor);
        ValidateRevision(story, request.Revision);
        if (request.Provider is not ("vimeo" or "youtube")
            || new[] { request.Url, request.EmbedURL, request.ThumbnailURL }.Where(url => url != null)
                .Any(url => !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
            throw Error(400, "Use HTTPS URLs and a supported video provider.");
        var normalizedEmbed = request.EmbedURL.Trim().ToLowerInvariant();
        var existingItem = story.Gallery?.GalleryItems.FirstOrDefault(item => item.Video?.NormalizedEmbedURL == normalizedEmbed);
        if (existingItem != null) return await DetailAsync(story, cancellationToken);
        if (story.Gallery?.GalleryItems.Count >= 100) throw Error(400, "A news gallery can contain up to 100 items.");
        await CreditEditAsync(story, actor.Id, request.Editor, cancellationToken);
        var now = DateTime.UtcNow;
        var video = await context.Videos.FirstOrDefaultAsync(candidate => candidate.NormalizedEmbedURL == normalizedEmbed
            && (candidate.UserID == actor.Id || candidate.UserID == story.CreatedByUserID), cancellationToken)
            ?? new Video
            {
                UserID = actor.Id, URL = request.Url.Trim(), EmbedURL = request.EmbedURL.Trim(),
                ThumbnailURL = request.ThumbnailURL, Provider = request.Provider, ProviderVideoID = request.ProviderVideoID,
                Title = request.Title, Byline = request.Byline, Description = request.Description,
                NormalizedEmbedURL = normalizedEmbed, Created = now, Updated = now,
            };
        var gallery = EnsureGallery(story);
        gallery.GalleryItems.Add(new GalleryItem
        {
            Video = video, SortOrder = gallery.GalleryItems.Select(item => item.SortOrder).DefaultIfEmpty(-1).Max() + 1,
            AddedByUserID = actor.Id, Created = now,
        });
        gallery.Updated = now;
        Touch(story);
        await SaveAsync(cancellationToken);
        return await DetailAsync(story, cancellationToken);
    }

    public Task<NewsListResponse> ListAsync(int? cursor, int pageSize, CancellationToken cancellationToken) =>
        ListQueryAsync(Stories().Where(story => story.Status == NewsStatus.Published || story.Status == NewsStatus.Archived), cursor, pageSize, cancellationToken);

    public async Task<NewsStoryResponse> GetAsync(int? id, string? path, CancellationToken cancellationToken)
    {
        var story = await Details().AsNoTracking().FirstOrDefaultAsync(
            story => (id.HasValue ? story.NewsStoryID == id.Value : story.Path == path)
                && (story.Status == NewsStatus.Published || story.Status == NewsStatus.Archived), cancellationToken)
            ?? throw Error(404, "News story not found.");
        return await DetailAsync(story, cancellationToken);
    }

    public async Task<NewsListResponse> ListWorkspaceAsync(ClaimsPrincipal user, int? cursor, int pageSize, NewsStatus? status, CancellationToken cancellationToken, bool mine = false)
    {
        var actor = await ActorAsync(user, cancellationToken);
        var query = Stories();
        if (!actor.CanEdit && !actor.CanPublish)
        {
            Require(actor.CanCreate);
            query = query.Where(story => story.CreatedByUserID == actor.Id);
        }
        if (mine) query = query.Where(story => story.CreatedByUserID == actor.Id);
        if (status.HasValue)
        {
            if (!Enum.IsDefined(status.Value)) throw Error(400, "Invalid news status.");
            query = query.Where(story => story.Status == status.Value);
        }
        return await ListQueryAsync(query, cursor, pageSize, cancellationToken);
    }

    public async Task<NewsStoryResponse> GetWorkspaceAsync(ClaimsPrincipal user, int id, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        var story = await FindAsync(id, cancellationToken);
        Require(actor.CanEdit || actor.CanPublish || (actor.CanCreate && story.CreatedByUserID == actor.Id));
        return await DetailAsync(story, cancellationToken);
    }

    public async Task<NewsStoryResponse> CreateAsync(ClaimsPrincipal user, CreateNewsRequest request, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        Require(actor.CanCreate);
        await ValidateIdentityAsync(actor.Id, request.Author, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var story = new NewsStory
        {
            Path = request.Path, CreatedByUserID = actor.Id, CreatedAt = now, UpdatedAt = now,
            Contributors = new List<Linker_NewsToContributor> { Contributor("author", actor.Id, request.Author) },
        };
        SetContent(story, request.Title, request.Byline, request.Body);
        if (await context.NewsStories.AnyAsync(candidate => candidate.Path == story.Path, cancellationToken))
            throw Error(409, "This news path is already in use.");
        context.NewsStories.Add(story);
        await SaveAsync(cancellationToken);
        return await DetailAsync(story, cancellationToken);
    }

    public Task<NewsStoryResponse> UpdateAsync(ClaimsPrincipal user, int id, UpdateNewsRequest request, CancellationToken cancellationToken) =>
        SaveContentAsync(user, id, request, false, cancellationToken);

    public Task<NewsStoryResponse> ReviseAsync(ClaimsPrincipal user, int id, UpdateNewsRequest request, CancellationToken cancellationToken) =>
        SaveContentAsync(user, id, request, true, cancellationToken);

    private async Task<NewsStoryResponse> SaveContentAsync(ClaimsPrincipal user, int id, UpdateNewsRequest request, bool revision, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        var story = await FindAsync(id, cancellationToken);
        var isPublic = story.Status is NewsStatus.Published or NewsStatus.Archived;
        if (revision)
        {
            if (!isPublic) throw Error(409, "Only public stories can receive a published revision.");
            Require(actor.CanEdit);
        }
        else RequireEditable(story, actor);
        ValidateRevision(story, request.Revision);
        if (isPublic) await SetEditorAsync(story, actor.Id, request.Editor, cancellationToken);
        else await CreditEditAsync(story, actor.Id, request.Editor, cancellationToken);
        SetContent(story, request.Title, request.Byline, request.Body);
        Touch(story);
        await SaveAsync(cancellationToken);
        return await DetailAsync(story, cancellationToken);
    }

    public async Task<NewsStoryResponse> ChangeStatusAsync(ClaimsPrincipal user, int id, ChangeNewsStatusRequest request, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        var story = await FindAsync(id, cancellationToken);
        var allowed = (story.Status, request.Status) switch
        {
            (NewsStatus.Draft, NewsStatus.InReview) => actor.CanCreate && story.CreatedByUserID == actor.Id,
            (NewsStatus.InReview, NewsStatus.Draft) => actor.CanEdit,
            (NewsStatus.InReview, NewsStatus.Published) => actor.CanEdit && actor.CanPublish,
            (NewsStatus.Published, NewsStatus.Archived) => actor.CanPublish,
            (NewsStatus.Archived, NewsStatus.Published) => actor.CanEdit && actor.CanPublish,
            (_, NewsStatus.Removed) when story.Status != NewsStatus.Removed => actor.CanPublish,
            _ => throw Error(409, "This news status transition is not allowed."),
        };
        Require(allowed);
        ValidateRevision(story, request.Revision);
        if (request.Status == NewsStatus.Published)
        {
            await SetEditorAsync(story, actor.Id, request.Editor, cancellationToken);
            story.PublishedAt ??= DateTimeOffset.UtcNow;
        }
        else if (request.Editor != null) throw Error(400, "Editor credit can only be assigned when editing or publishing.");
        story.Status = request.Status;
        Touch(story);
        await SaveAsync(cancellationToken);
        return await DetailAsync(story, cancellationToken);
    }

    public async Task<NewsStoryResponse> UpdateMediaAsync(ClaimsPrincipal user, int id, UpdateNewsMediaRequest request, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        var story = await FindAsync(id, cancellationToken);
        RequireEditable(story, actor);
        ValidateRevision(story, request.Revision);
        var pictureIds = request.GalleryItems.Where(item => item.PictureID.HasValue).Select(item => item.PictureID!.Value).ToList();
        var videoIds = request.GalleryItems.Where(item => item.VideoID.HasValue).Select(item => item.VideoID!.Value).ToList();
        if (request.GalleryItems.Count > 100
            || request.GalleryItems.Any(item => item.PictureID.HasValue == item.VideoID.HasValue)
            || pictureIds.Distinct().Count() != pictureIds.Count || videoIds.Distinct().Count() != videoIds.Count)
            throw Error(400, "Gallery items must contain one distinct picture or video each, up to 100 items.");
        var selectedPictureIds = pictureIds.Concat(new[] { request.CoverPicID, request.ProfilePicID }.OfType<int>()).Distinct().ToList();
        var pictures = await context.Pictures.Where(picture => selectedPictureIds.Contains(picture.PictureID)).ToListAsync(cancellationToken);
        var videos = await context.Videos.Where(video => videoIds.Contains(video.VideoID)).ToListAsync(cancellationToken);
        if (pictures.Count != selectedPictureIds.Count || videos.Count != videoIds.Count) throw Error(400, "Selected news media was not found.");
        var artistIds = await context.Set<Linker_UserToArtist>().Where(link => link.UserID == actor.Id)
            .Select(link => link.ArtistID).ToListAsync(cancellationToken);
        var authorArtistId = story.Contributors.Single(link => link.Role == "author") is { EntityType: LinkedEntityTypes.Artist } author ? author.EntityID : (int?)null;
        bool CanUseMedia(int? userId, int? artistId) => userId == actor.Id || userId == story.CreatedByUserID
            || (artistId.HasValue && (artistIds.Contains(artistId.Value) || artistId == authorArtistId));
        Require(pictures.All(picture => CanUseMedia(picture.UserID, picture.ArtistID))
            && videos.All(video => CanUseMedia(video.UserID, video.ArtistID)));
        await CreditEditAsync(story, actor.Id, request.Editor, cancellationToken);

        // Delete old order positions before inserting replacements; keep both saves atomic.
        await using var transaction = context.Database.IsRelational() ? await context.Database.BeginTransactionAsync(cancellationToken) : null;
        if (story.Gallery != null)
        {
            context.Set<GalleryItem>().RemoveRange(story.Gallery.GalleryItems);
            story.Gallery.GalleryItems.Clear();
            await SaveAsync(cancellationToken);
        }
        else
        {
            EnsureGallery(story);
        }
        story.CoverPic = pictures.SingleOrDefault(picture => picture.PictureID == request.CoverPicID);
        story.CoverPicID = request.CoverPicID;
        story.ProfilePic = pictures.SingleOrDefault(picture => picture.PictureID == request.ProfilePicID);
        story.ProfilePicID = request.ProfilePicID;
        foreach (var (item, index) in request.GalleryItems.Select((item, index) => (item, index)))
        {
            story.Gallery.GalleryItems.Add(new GalleryItem
            {
                PictureID = item.PictureID, VideoID = item.VideoID, SortOrder = index, CaptionOverride = item.Caption,
                Picture = pictures.SingleOrDefault(picture => picture.PictureID == item.PictureID),
                Video = videos.SingleOrDefault(video => video.VideoID == item.VideoID),
                AddedByUserID = actor.Id, Created = DateTime.UtcNow,
            });
        }
        story.Gallery.Updated = DateTime.UtcNow;
        Touch(story);
        await SaveAsync(cancellationToken);
        if (transaction != null) await transaction.CommitAsync(cancellationToken);
        return await DetailAsync(story, cancellationToken);
    }

    private IQueryable<NewsStory> Stories() => context.NewsStories.Include(story => story.Contributors)
        .Include(story => story.CoverPic).Include(story => story.ProfilePic);

    private static Gallery EnsureGallery(NewsStory story) => story.Gallery ??= new Gallery
    {
        ScopeType = "news", ScopeEntityID = story.NewsStoryID, OwnerUserID = story.CreatedByUserID, IsPrimary = true,
        Title = "News gallery", Created = DateTime.UtcNow, Updated = DateTime.UtcNow,
    };

    private IQueryable<NewsStory> Details() => Stories()
        .Include(story => story.Gallery).ThenInclude(gallery => gallery!.GalleryItems).ThenInclude(item => item.Picture)
        .Include(story => story.Gallery).ThenInclude(gallery => gallery!.GalleryItems).ThenInclude(item => item.Video);

    private async Task<NewsStory> FindAsync(int id, CancellationToken cancellationToken) =>
        await Details().FirstOrDefaultAsync(story => story.NewsStoryID == id, cancellationToken)
        ?? throw Error(404, "News story not found.");

    private async Task<NewsListResponse> ListQueryAsync(IQueryable<NewsStory> query, int? cursor, int pageSize, CancellationToken cancellationToken)
    {
        if (pageSize is < 1 or > 100 || cursor is <= 0) throw Error(400, "Page size must be 1-100 and the cursor must be positive.");
        if (cursor.HasValue) query = query.Where(story => story.NewsStoryID < cursor.Value);
        var stories = await query.AsNoTracking().OrderByDescending(story => story.NewsStoryID).Take(pageSize + 1).ToListAsync(cancellationToken);
        var hasMore = stories.Count > pageSize;
        var items = await SummariesAsync(stories.Take(pageSize).ToList(), cancellationToken);
        return new NewsListResponse(items, hasMore ? items[^1].NewsStoryID : null);
    }

    private async Task<NewsStoryResponse> DetailAsync(NewsStory story, CancellationToken cancellationToken)
    {
        var summary = (await SummariesAsync(new[] { story }, cancellationToken))[0];
        var gallery = story.Gallery?.GalleryItems.OrderBy(item => item.SortOrder).Select(item => new NewsGalleryItemResponse(
            item.PictureID, item.VideoID, item.Picture?.URL ?? item.Video?.URL,
            item.Picture?.ThumbnailURL ?? item.Video?.ThumbnailURL,
            item.Video?.EmbedURL, item.CaptionOverride ?? item.Picture?.Description ?? item.Video?.Description)).ToList()
            ?? new List<NewsGalleryItemResponse>();
        return new(summary, story.Body, story.GalleryID, gallery);
    }

    private async Task<IReadOnlyList<NewsSummaryResponse>> SummariesAsync(IReadOnlyList<NewsStory> stories, CancellationToken cancellationToken)
    {
        if (stories.Count == 0) return Array.Empty<NewsSummaryResponse>();
        var links = stories.SelectMany(story => story.Contributors).ToList();
        var userIds = links.Where(link => link.EntityType == LinkedEntityTypes.User).Select(link => link.EntityID).Distinct().ToList();
        var artistIds = links.Where(link => link.EntityType == LinkedEntityTypes.Artist).Select(link => link.EntityID).Distinct().ToList();
        var users = await context.Users.AsNoTracking().Include(user => user.ProfilePic).Where(user => userIds.Contains(user.UserID)).ToDictionaryAsync(user => user.UserID, cancellationToken);
        var artists = await context.Artists.AsNoTracking().Include(artist => artist.ProfilePic).Where(artist => artistIds.Contains(artist.ArtistID)).ToDictionaryAsync(artist => artist.ArtistID, cancellationToken);
        var bylines = await context.NewsAuthorApplications.AsNoTracking()
            .Where(application => userIds.Contains(application.UserID) && application.ApprovedAt != null)
            .Select(application => new { application.UserID, application.ApprovedByline })
            .ToDictionaryAsync(application => application.UserID, application => application.ApprovedByline, cancellationToken);
        NewsIdentityResponse Identity(Linker_NewsToContributor link)
        {
            if (link.EntityType == LinkedEntityTypes.Artist && artists.TryGetValue(link.EntityID, out var artist))
                return new(NewsIdentityType.Artist, artist.ArtistID, artist.Title_Plaintext ?? artist.Title,
                    $"/artists/{Uri.EscapeDataString(artist.Path)}", artist.ProfilePic?.URL);
            if (link.EntityType == LinkedEntityTypes.User && users.TryGetValue(link.EntityID, out var user))
                return new(NewsIdentityType.User, user.UserID, string.IsNullOrWhiteSpace(user.PreferredName) ? user.Username! : user.PreferredName,
                    $"/user/{Uri.EscapeDataString(user.Username!)}", user.ProfilePic?.URL,
                    bylines.GetValueOrDefault(user.UserID));
            throw new InvalidOperationException("News contributor attribution is missing.");
        }
        return stories.Select(story => new NewsSummaryResponse(
            story.NewsStoryID, story.Path, story.Title, story.Byline, Picture(story.CoverPic), Picture(story.ProfilePic),
            story.Status, story.CreatedAt, story.UpdatedAt, story.PublishedAt, story.Revision,
            Identity(story.Contributors.Single(link => link.Role == "author")),
            story.Contributors.SingleOrDefault(link => link.Role == "editor") is { } editor ? Identity(editor) : null,
            story.CreatedByUserID)).ToList();
    }

    private static NewsPictureResponse? Picture(Picture? picture) =>
        picture == null ? null : new(picture.PictureID, picture.URL, picture.ThumbnailURL, picture.AltText);

    private async Task<NewsActor> ActorAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var claim = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        if (user.Identity?.IsAuthenticated != true || !int.TryParse(claim, out var id) || id <= 0) throw Error(401, "A valid signed-in user is required.");
        var account = await context.Users.AsNoTracking().Where(candidate => candidate.UserID == id)
            .Select(candidate => new { candidate.Username, candidate.MembershipBanned, candidate.IsModerationBlocked })
            .SingleOrDefaultAsync(cancellationToken);
        Require(account != null && !account.MembershipBanned && !account.IsModerationBlocked);
        if (string.IsNullOrWhiteSpace(account?.Username))
            throw Error(400, "Complete your user registration before using the news workspace.");
        var isAdmin = user.IsInRole("admin") || user.HasClaim("roles", "admin");
        var canCreate = isAdmin || user.HasClaim("permissions", "news:create")
            || await context.NewsAuthorApplications.AnyAsync(application => application.UserID == id
                && application.ApprovedAt != null, cancellationToken);
        var canEdit = isAdmin || user.HasClaim("permissions", "news:update");
        return new(id, canCreate, canEdit, isAdmin || user.HasClaim("permissions", "news:publish"),
            canEdit, isAdmin);
    }

    public async Task<NewsAccessResponse> AccessAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        var account = await context.Users.AsNoTracking().Where(candidate => candidate.UserID == actor.Id)
            .Select(candidate => new { candidate.Username, candidate.PreferredName, Image = candidate.ProfilePic == null ? null : candidate.ProfilePic.URL })
            .SingleAsync(cancellationToken);
        var identities = new List<NewsIdentityResponse>
        {
            new(NewsIdentityType.User, actor.Id, string.IsNullOrWhiteSpace(account.PreferredName) ? account.Username! : account.PreferredName,
                $"/user/{Uri.EscapeDataString(account.Username!)}", account.Image,
                await context.NewsAuthorApplications.AsNoTracking()
                    .Where(application => application.UserID == actor.Id && application.ApprovedAt != null)
                    .Select(application => application.ApprovedByline).SingleOrDefaultAsync(cancellationToken)),
        };
        var artists = await context.Artists.AsNoTracking().Include(artist => artist.ProfilePic)
            .Where(artist => !artist.IsModerationBlocked && context.Set<Linker_UserToArtist>()
                .Any(link => link.UserID == actor.Id && link.ArtistID == artist.ArtistID))
            .ToListAsync(cancellationToken);
        identities.AddRange(artists.Select(artist => new NewsIdentityResponse(NewsIdentityType.Artist,
            artist.ArtistID, artist.Title_Plaintext ?? artist.Title, $"/artists/{Uri.EscapeDataString(artist.Path)}", artist.ProfilePic?.URL)));
        return new(actor.Id, actor.CanCreate, actor.CanEdit, actor.CanPublish, actor.CanReviewApplications, identities, actor.IsAdmin);
    }

    public async Task<NewsMyApplicationResponse> MyApplicationAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        var application = await Applications().AsNoTracking().SingleOrDefaultAsync(candidate => candidate.UserID == actor.Id, cancellationToken);
        return new(application == null ? null : ApplicationResponse(application));
    }

    public async Task<NewsApplicationResponse> SubmitApplicationAsync(ClaimsPrincipal user, SubmitNewsApplicationRequest request, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        ValidateApplication(request);
        var application = await Applications().SingleOrDefaultAsync(candidate => candidate.UserID == actor.Id, cancellationToken);
        if (application != null && application.Status != NewsApplicationStatus.Declined)
            throw Error(409, "An application is already pending or approved.");
        if (application == null)
        {
            application = new NewsAuthorApplication { UserID = actor.Id };
            context.NewsAuthorApplications.Add(application);
        }
        else application.Revision++;
        SetApplication(application, request);
        await SaveAsync(cancellationToken);
        await context.Entry(application).Reference(candidate => candidate.Applicant).LoadAsync(cancellationToken);
        return ApplicationResponse(application);
    }

    public async Task<NewsApplicationResponse> UpdateApplicationAsync(ClaimsPrincipal user, UpdateNewsApplicationRequest request, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        ValidateApplication(request.Application);
        var application = await Applications().SingleOrDefaultAsync(candidate => candidate.UserID == actor.Id, cancellationToken)
            ?? throw Error(404, "News author application not found.");
        if (application.Revision != request.Revision)
            throw Error(409, "This application has changed. Reload it before editing.");
        SetApplication(application, request.Application);
        application.Revision++;
        await SaveAsync(cancellationToken);
        return ApplicationResponse(application);
    }

    private static void ValidateApplication(SubmitNewsApplicationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Byline) || string.IsNullOrWhiteSpace(request.ProposedScope))
            throw Error(400, "Provide an author byline and proposed writing scope.");
        if (request.Byline.Length > 300 || request.ProposedScope.Length > 4000)
            throw Error(400, "Author byline or proposed scope exceeds the allowed length.");
        if (!request.TermsAccepted || string.IsNullOrWhiteSpace(request.Interests) || request.WritingSample == null
            || (string.IsNullOrWhiteSpace(request.WritingSample) && string.IsNullOrWhiteSpace(request.SampleUrl)))
            throw Error(400, "Accept the terms and provide writing interests and a writing sample or HTTPS sample link.");
        if (request.Interests.Length > 4000 || request.WritingSample.Length > 10000 || request.SampleUrl?.Length > 2048)
            throw Error(400, "Application fields exceed the allowed length.");
        if (!string.IsNullOrWhiteSpace(request.SampleUrl)
            && (!Uri.TryCreate(request.SampleUrl, UriKind.Absolute, out var sample) || sample.Scheme != Uri.UriSchemeHttps))
            throw Error(400, "The sample link must use HTTPS.");
    }

    private static void SetApplication(NewsAuthorApplication application, SubmitNewsApplicationRequest request)
    {
        application.Byline = request.Byline.Trim();
        application.ProposedScope = request.ProposedScope.Trim();
        application.Interests = request.Interests.Trim();
        application.WritingSample = request.WritingSample.Trim();
        application.SampleUrl = string.IsNullOrWhiteSpace(request.SampleUrl) ? null : request.SampleUrl.Trim();
        application.Status = NewsApplicationStatus.Pending;
        application.SubmittedAt = application.TermsAcceptedAt = DateTimeOffset.UtcNow;
        application.ReviewedAt = null;
        application.ReviewedByUserID = null;
        application.ReviewNotes = null;
    }

    public async Task<NewsApplicationListResponse> ListApplicationsAsync(ClaimsPrincipal user, int? cursor, int pageSize, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        Require(actor.CanReviewApplications);
        if (pageSize is < 1 or > 100 || cursor is <= 0) throw Error(400, "Page size must be 1-100 and the cursor must be positive.");
        var query = Applications().AsNoTracking().Where(application => application.Status == NewsApplicationStatus.Pending);
        if (cursor.HasValue) query = query.Where(application => application.UserID < cursor.Value);
        var applications = await query.OrderByDescending(application => application.UserID).Take(pageSize + 1).ToListAsync(cancellationToken);
        var items = applications.Take(pageSize).Select(ApplicationResponse).ToList();
        return new(items, applications.Count > pageSize ? items[^1].UserID : null);
    }

    public async Task<NewsApplicationResponse> ReviewApplicationAsync(ClaimsPrincipal user, int userId, ReviewNewsApplicationRequest request, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        Require(actor.CanReviewApplications && (actor.IsAdmin || actor.Id != userId));
        if (request.Status is not (NewsApplicationStatus.Approved or NewsApplicationStatus.Declined))
            throw Error(400, "Choose approved or declined.");
        if (request.Notes?.Length > 4000 || (request.Status == NewsApplicationStatus.Declined && string.IsNullOrWhiteSpace(request.Notes)))
            throw Error(400, "Declining an application requires review notes of up to 4000 characters.");
        var application = await Applications().SingleOrDefaultAsync(candidate => candidate.UserID == userId, cancellationToken)
            ?? throw Error(404, "News author application not found.");
        if (application.Status != NewsApplicationStatus.Pending || application.Revision != request.Revision)
            throw Error(409, "This application has changed. Reload it before reviewing.");
        application.Status = request.Status;
        application.ReviewedByUserID = actor.Id;
        application.ReviewedAt = DateTimeOffset.UtcNow;
        application.ReviewNotes = request.Notes?.Trim();
        if (request.Status == NewsApplicationStatus.Approved)
        {
            application.ApprovedByline = application.Byline;
            application.ApprovedProposedScope = application.ProposedScope;
            application.ApprovedAt = application.ReviewedAt;
        }
        application.Revision++;
        await SaveAsync(cancellationToken);
        return ApplicationResponse(application);
    }

    private IQueryable<NewsAuthorApplication> Applications() => context.NewsAuthorApplications.Include(application => application.Applicant);

    public async Task<NewsMediaListResponse> MediaAsync(ClaimsPrincipal user, string type, int? storyId, int? cursor, int pageSize, CancellationToken cancellationToken)
    {
        var actor = await ActorAsync(user, cancellationToken);
        Require(actor.CanCreate || actor.CanEdit || actor.CanPublish);
        if (type is not ("picture" or "video") || pageSize is < 1 or > 100 || cursor is <= 0)
            throw Error(400, "Choose picture or video, a page size of 1-100 and a positive cursor.");
        var userIds = new List<int> { actor.Id };
        var artistIds = await context.Set<Linker_UserToArtist>().Where(link => link.UserID == actor.Id)
            .Select(link => link.ArtistID).ToListAsync(cancellationToken);
        if (storyId.HasValue)
        {
            var story = await FindAsync(storyId.Value, cancellationToken);
            Require(actor.CanEdit || actor.CanPublish || story.CreatedByUserID == actor.Id);
            userIds.Add(story.CreatedByUserID);
            artistIds.AddRange(story.Contributors.Where(link => link.Role == "author" && link.EntityType == LinkedEntityTypes.Artist).Select(link => link.EntityID));
        }
        var query = type == "picture"
            ? context.Pictures.AsNoTracking()
                .Where(picture => (picture.UserID.HasValue && userIds.Contains(picture.UserID.Value))
                    || (picture.ArtistID.HasValue && artistIds.Contains(picture.ArtistID.Value)))
                .Select(picture => new { Id = picture.PictureID, picture.Title, Url = picture.URL, ThumbnailUrl = picture.ThumbnailURL })
            : context.Videos.AsNoTracking()
                .Where(video => (video.UserID.HasValue && userIds.Contains(video.UserID.Value))
                    || (video.ArtistID.HasValue && artistIds.Contains(video.ArtistID.Value)))
                .Select(video => new { Id = video.VideoID, video.Title, Url = video.URL, ThumbnailUrl = video.ThumbnailURL });
        if (cursor.HasValue) query = query.Where(item => item.Id < cursor.Value);
        var media = await query.OrderByDescending(item => item.Id).Take(pageSize + 1).ToListAsync(cancellationToken);
        var items = media.Take(pageSize).Select(item => new NewsMediaOptionResponse(item.Id, item.Title, item.Url, item.ThumbnailUrl)).ToList();
        return new(items, media.Count > pageSize ? items[^1].Id : null);
    }

    private static NewsApplicationResponse ApplicationResponse(NewsAuthorApplication application) =>
        new(application.UserID, application.Applicant.PreferredName ?? application.Applicant.Username!,
            application.Interests, application.WritingSample, application.SampleUrl, application.Status, application.SubmittedAt,
            application.ReviewedByUserID, application.ReviewedAt, application.ReviewNotes, application.Revision,
            application.Byline, application.ProposedScope, application.ApprovedByline, application.ApprovedProposedScope, application.ApprovedAt);

    private async Task ValidateIdentityAsync(int actorId, NewsIdentityRequest identity, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(identity.Type) || identity.Id <= 0) throw Error(400, "Invalid contributor identity.");
        Require(identity.Type == NewsIdentityType.User ? identity.Id == actorId
            : await context.Set<Linker_UserToArtist>().AnyAsync(link => link.UserID == actorId && link.ArtistID == identity.Id, cancellationToken)
                && await context.Artists.AnyAsync(artist => artist.ArtistID == identity.Id && !artist.IsModerationBlocked, cancellationToken));
    }

    private async Task CreditEditAsync(NewsStory story, int actorId, NewsIdentityRequest? identity, CancellationToken cancellationToken)
    {
        if (story.Status == NewsStatus.InReview) await SetEditorAsync(story, actorId, identity, cancellationToken);
        else if (identity != null) throw Error(403, "Draft authors cannot assign editor credit.");
    }

    private async Task SetEditorAsync(NewsStory story, int actorId, NewsIdentityRequest? identity, CancellationToken cancellationToken)
    {
        var editor = story.Contributors.SingleOrDefault(link => link.Role == "editor");
        identity ??= editor?.UserID == actorId
            ? new() { Type = editor.EntityType == LinkedEntityTypes.Artist ? NewsIdentityType.Artist : NewsIdentityType.User, Id = editor.EntityID }
            : new() { Type = NewsIdentityType.User, Id = actorId };
        await ValidateIdentityAsync(actorId, identity, cancellationToken);
        var replacement = Contributor("editor", actorId, identity);
        if (editor == null) story.Contributors.Add(replacement);
        else { editor.EntityType = replacement.EntityType; editor.EntityID = replacement.EntityID; editor.UserID = actorId; }
    }

    private static Linker_NewsToContributor Contributor(string role, int userId, NewsIdentityRequest identity) => new()
    {
        Role = role, UserID = userId, EntityType = identity.Type == NewsIdentityType.Artist ? LinkedEntityTypes.Artist : LinkedEntityTypes.User, EntityID = identity.Id,
    };

    private static void RequireEditable(NewsStory story, NewsActor actor)
    {
        if (story.Status == NewsStatus.Draft) Require(actor.CanCreate && story.CreatedByUserID == actor.Id);
        else if (story.Status == NewsStatus.InReview) Require(actor.CanEdit);
        else throw Error(409, "Only drafts and in-review stories can be edited.");
    }

    private static void SetContent(NewsStory story, string title, string byline, string body)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(byline) || string.IsNullOrWhiteSpace(body)) throw Error(400, "Title, byline and body are required.");
        story.Title = title.Trim(); story.Byline = byline.Trim(); story.Body = body;
    }

    private static void ValidateRevision(NewsStory story, int revision)
    {
        if (story.Revision != revision) throw Error(409, "This story has changed. Reload it before saving.");
    }

    private static void Touch(NewsStory story)
    {
        story.Revision++; story.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { throw Error(409, "This story has changed. Reload it before saving."); }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { throw Error(409, "A news path, gallery item or application is already in use."); }
    }

    private static void Require(bool allowed)
    {
        if (!allowed) throw Error(403, "You do not have permission for this news action or identity.");
    }
    private static NewsRequestException Error(int statusCode, string message) => new(statusCode, message);
    private sealed record NewsActor(int Id, bool CanCreate, bool CanEdit, bool CanPublish, bool CanReviewApplications, bool IsAdmin);
}

public sealed class NewsRequestException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
