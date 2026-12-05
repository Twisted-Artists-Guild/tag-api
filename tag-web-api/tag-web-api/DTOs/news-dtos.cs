// <copyright file="news-dtos.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using System.ComponentModel.DataAnnotations;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.DTOs;

/// <summary>A user or artist identity represented by the authenticated contributor.</summary>
public sealed record NewsIdentityRequest
{
    [Required, EnumDataType(typeof(NewsIdentityType))]
    public required NewsIdentityType Type { get; init; }

    [Range(1, int.MaxValue)]
    public required int Id { get; init; }
}

/// <summary>Creates a draft; ownership, timestamps and status are assigned by the server.</summary>
public sealed record CreateNewsRequest
{
    [Required, StringLength(160), RegularExpression(@"^[a-z0-9](?:[a-z0-9\-]*[a-z0-9])?$")]
    public required string Path { get; init; }

    [Required, StringLength(1000)]
    public required string Title { get; init; }

    [Required, StringLength(1000)]
    public required string Byline { get; init; }

    [Required, StringLength(200000)]
    public required string Body { get; init; }

    [Required]
    public required NewsIdentityRequest Author { get; init; }
}

/// <summary>Updates draft or in-review content using an optimistic concurrency revision.</summary>
public sealed record UpdateNewsRequest
{
    [Required, StringLength(1000)]
    public required string Title { get; init; }

    [Required, StringLength(1000)]
    public required string Byline { get; init; }

    [Required, StringLength(200000)]
    public required string Body { get; init; }

    [Range(1, int.MaxValue)]
    public required int Revision { get; init; }

    public NewsIdentityRequest? Editor { get; init; }

}

/// <summary>Requests a permitted workflow transition; editor attribution is required on publication.</summary>
public sealed record ChangeNewsStatusRequest
{
    [Required, EnumDataType(typeof(NewsStatus))]
    public required NewsStatus Status { get; init; }

    [Range(1, int.MaxValue)]
    public required int Revision { get; init; }

    public NewsIdentityRequest? Editor { get; init; }

}

/// <summary>A public contributor credit without private user data.</summary>
public sealed record NewsIdentityResponse(NewsIdentityType Type, int Id, string Name, string Href, string? ImageUrl, string? Byline = null);

/// <summary>A news cover or profile picture using the existing picture store.</summary>
public sealed record NewsPictureResponse(int PictureID, string? Url, string? ThumbnailUrl, string? AltText);

/// <summary>A picture or video in a news gallery.</summary>
public sealed record NewsGalleryItemResponse(int? PictureID, int? VideoID, string? Url, string? ThumbnailUrl, string? EmbedUrl, string? Caption);

/// <summary>Selects one picture or video for the story gallery.</summary>
public sealed record NewsGalleryItemRequest
{
    [Range(1, int.MaxValue)]
    public int? PictureID { get; init; }

    [Range(1, int.MaxValue)]
    public int? VideoID { get; init; }

    [StringLength(4000)]
    public string? Caption { get; init; }
}

/// <summary>Replaces the news cover, profile picture and ordered gallery; null pointers clear pictures.</summary>
public sealed record UpdateNewsMediaRequest
{
    [Range(1, int.MaxValue)]
    public int? CoverPicID { get; init; }

    [Range(1, int.MaxValue)]
    public int? ProfilePicID { get; init; }

    [Required, MaxLength(100)]
    public required IReadOnlyList<NewsGalleryItemRequest> GalleryItems { get; init; }

    [Range(1, int.MaxValue)]
    public required int Revision { get; init; }

    public NewsIdentityRequest? Editor { get; init; }
}

/// <summary>News metadata and attribution, used by public and authorized workspace listings.</summary>
public sealed record NewsSummaryResponse(
    int NewsStoryID, string Path, string Title, string Byline, NewsPictureResponse? CoverPic, NewsPictureResponse? ProfilePic,
    NewsStatus Status, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? PublishedAt,
    int Revision, NewsIdentityResponse Author, NewsIdentityResponse? Editor, int CreatedByUserID);

/// <summary>A news story with its rich-text body and metadata.</summary>
public sealed record NewsStoryResponse(NewsSummaryResponse Story, string Body, int? GalleryID, IReadOnlyList<NewsGalleryItemResponse> GalleryItems);

/// <summary>A bounded news listing with an exclusive ID cursor for the next page.</summary>
public sealed record NewsListResponse(IReadOnlyList<NewsSummaryResponse> Items, int? NextCursor);

/// <summary>Current news capabilities and identities available to the authenticated account.</summary>
public sealed record NewsAccessResponse(int UserID, bool CanCreate, bool CanEdit, bool CanPublish,
    bool CanReviewApplications, IReadOnlyList<NewsIdentityResponse> Identities, bool CanReviewOwnApplication = false);

/// <summary>Applies for account-wide author access, including linked artist identities.</summary>
public sealed record SubmitNewsApplicationRequest
{
    [Required, StringLength(300)]
    public required string Byline { get; init; }

    [Required, StringLength(4000)]
    public required string ProposedScope { get; init; }

    [Required, StringLength(4000)]
    public required string Interests { get; init; }

    [Required(AllowEmptyStrings = true), StringLength(10000)]
    public string WritingSample { get; init; } = string.Empty;

    [StringLength(2048), Url]
    public string? SampleUrl { get; init; }

    public required bool TermsAccepted { get; init; }
}

/// <summary>Submits account-owned application changes while retaining its current approved values.</summary>
public sealed record UpdateNewsApplicationRequest
{
    [Range(1, int.MaxValue)]
    public required int Revision { get; init; }

    [Required]
    public required SubmitNewsApplicationRequest Application { get; init; }
}

/// <summary>Reviews a pending application using its current revision.</summary>
public sealed record ReviewNewsApplicationRequest
{
    [EnumDataType(typeof(NewsApplicationStatus))]
    public required NewsApplicationStatus Status { get; init; }

    [Range(1, int.MaxValue)]
    public required int Revision { get; init; }

    [StringLength(4000)]
    public string? Notes { get; init; }
}

/// <summary>An application visible only to its applicant or an authorized reviewer.</summary>
public sealed record NewsApplicationResponse(int UserID, string ApplicantName, string Interests,
    string WritingSample, string? SampleUrl, NewsApplicationStatus Status, DateTimeOffset SubmittedAt,
    int? ReviewedByUserID, DateTimeOffset? ReviewedAt, string? ReviewNotes, int Revision, string Byline, string ProposedScope,
    string? ApprovedByline = null, string? ApprovedProposedScope = null, DateTimeOffset? ApprovedAt = null);

/// <summary>The authenticated account's application, or null if it has not applied.</summary>
public sealed record NewsMyApplicationResponse(NewsApplicationResponse? Application);

/// <summary>A bounded application review queue with an exclusive user-ID cursor.</summary>
public sealed record NewsApplicationListResponse(IReadOnlyList<NewsApplicationResponse> Items, int? NextCursor);

/// <summary>A picture or video available for selection in a news draft.</summary>
public sealed record NewsMediaOptionResponse(int Id, string? Title, string? Url, string? ThumbnailUrl);

/// <summary>A bounded collection of owned or contributor-owned media.</summary>
public sealed record NewsMediaListResponse(IReadOnlyList<NewsMediaOptionResponse> Items, int? NextCursor);

/// <summary>Authorizes changes to a story's blob folders using the current account and workflow state.</summary>
public sealed record NewsMediaAccessResponse(int UserID, bool CanManage);

/// <summary>Adds an embedded video through the shared gallery manager, preserving the story revision.</summary>
public sealed record AddNewsGalleryVideoRequest
{
    [Required, Url, StringLength(2048)]
    public required string Url { get; init; }

    [Required, Url, StringLength(2048)]
    public required string EmbedURL { get; init; }

    [Url, StringLength(2048)]
    public string? ThumbnailURL { get; init; }

    [Required, StringLength(40)]
    public required string Provider { get; init; }

    [StringLength(200)]
    public string? ProviderVideoID { get; init; }

    [StringLength(1000)]
    public string? Title { get; init; }

    [StringLength(2000)]
    public string? Byline { get; init; }

    [StringLength(10000)]
    public string? Description { get; init; }

    [Range(1, int.MaxValue)]
    public required int Revision { get; init; }

    public NewsIdentityRequest? Editor { get; init; }
}
