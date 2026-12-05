// <copyright file="FeedPostDTO.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

/// <summary>Shares a saved, public article to the authenticated author's or editor's own feed.</summary>
public sealed record ShareArticleRequest
{
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.RegularExpression("^(News|Blog)$")]
    public required string EntityType { get; init; }

    [System.ComponentModel.DataAnnotations.Range(1, int.MaxValue)]
    public required int EntityID { get; init; }

    [System.ComponentModel.DataAnnotations.Required, System.ComponentModel.DataAnnotations.StringLength(5000)]
    public required string Body { get; init; }
}

/// <summary>Saves blog content and optionally changes publication status.</summary>
public sealed record UpdateBlogRequest
{
    public int BlogID { get; init; }

    [System.ComponentModel.DataAnnotations.Required]
    public required string Path { get; init; }

    [System.ComponentModel.DataAnnotations.Required]
    public required string Title { get; init; }

    [System.ComponentModel.DataAnnotations.Required]
    public required string Byline { get; init; }

    [System.ComponentModel.DataAnnotations.Required]
    public required string Body { get; init; }

    [System.ComponentModel.DataAnnotations.Range(1, int.MaxValue)]
    public int? CoverPicID { get; init; }

    [System.ComponentModel.DataAnnotations.Range(1, int.MaxValue)]
    public int? GalleryID { get; init; }

    public BlogStatus? StatusID { get; init; }

    public DateTime? Modified { get; init; }

}

public class CreateFeedPostDTO
{
    public string? AuthorEntityType { get; set; }

    public int? AuthorEntityID { get; set; }

    public string PostType { get; set; } = "General";

    public string? Body { get; set; }

    public string? SharedEntityType { get; set; }

    public int? SharedEntityID { get; set; }

    public int? PictureID { get; set; }
}

public class FeedPostSummaryDTO
{
    public int FeedPostID { get; set; }

    public int AuthorUserID { get; set; }

    public string? AuthorName { get; set; }

    public string? AuthorImage { get; set; }

    public string? AuthorEntityType { get; set; }

    public int? AuthorEntityID { get; set; }

    public string? AuthorEntityName { get; set; }

    public string? AuthorEntityPath { get; set; }

    public string PostType { get; set; } = string.Empty;

    public string? Body { get; set; }

    public string? Body_Plaintext { get; set; }

    public string? SharedEntityType { get; set; }

    public int? SharedEntityID { get; set; }

    public string? SharedURL { get; set; }

    public object? SharedEntityPreview { get; set; }

    public int? PictureID { get; set; }

    public string? PictureURL { get; set; }

    public bool IsSuggestedPost { get; set; }

    public DateTime CreatedAt { get; set; }

    public int CommentCount { get; set; }

    public int ReactionCount { get; set; }
}

public class SuggestHelloWorldDTO
{
    public string? EntityType { get; set; }

    public int? EntityID { get; set; }
}