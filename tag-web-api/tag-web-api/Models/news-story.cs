// <copyright file="news-story.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using System.Text.Json.Serialization;

namespace TAGWEBAPI.Models;

[JsonConverter(typeof(JsonStringEnumConverter<NewsStatus>))]
public enum NewsStatus
{
    [JsonStringEnumMemberName("draft")]
    Draft = 0,
    [JsonStringEnumMemberName("in-review")]
    InReview = 1,
    [JsonStringEnumMemberName("published")]
    Published = 2,
    [JsonStringEnumMemberName("archived")]
    Archived = 3,
    [JsonStringEnumMemberName("removed")]
    Removed = 4,
}

[JsonConverter(typeof(JsonStringEnumConverter<NewsIdentityType>))]
public enum NewsIdentityType
{
    [JsonStringEnumMemberName("user")]
    User = 0,
    [JsonStringEnumMemberName("artist")]
    Artist = 1,
}

public class NewsStory
{
    public int NewsStoryID { get; set; }
    public string Path { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Byline { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public NewsStatus Status { get; set; } = NewsStatus.Draft;
    public int CreatedByUserID { get; set; }
    public int? CoverPicID { get; set; }
    public int? ProfilePicID { get; set; }
    public int? GalleryID { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public int Revision { get; set; } = 1;

    public Picture? CoverPic { get; set; }
    public Picture? ProfilePic { get; set; }
    public Gallery? Gallery { get; set; }
    public ICollection<Linker_NewsToContributor> Contributors { get; set; } = new List<Linker_NewsToContributor>();
}
