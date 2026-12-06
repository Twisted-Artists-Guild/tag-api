// <copyright file="news-author-application.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using System.Text.Json.Serialization;

namespace TAGWEBAPI.Models;

[JsonConverter(typeof(JsonStringEnumConverter<NewsApplicationStatus>))]
public enum NewsApplicationStatus
{
    [JsonStringEnumMemberName("pending")]
    Pending = 0,
    [JsonStringEnumMemberName("approved")]
    Approved = 1,
    [JsonStringEnumMemberName("declined")]
    Declined = 2,
}

public class NewsAuthorApplication
{
    public int UserID { get; set; }
    public string Byline { get; set; } = string.Empty;
    public string ProposedScope { get; set; } = string.Empty;
    public string? ApprovedByline { get; set; }
    public string? ApprovedProposedScope { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public string Interests { get; set; } = string.Empty;
    public string WritingSample { get; set; } = string.Empty;
    public string? SampleUrl { get; set; }
    public NewsApplicationStatus Status { get; set; }
    public DateTimeOffset SubmittedAt { get; set; }
    public DateTimeOffset TermsAcceptedAt { get; set; }
    public int? ReviewedByUserID { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewNotes { get; set; }
    public int Revision { get; set; } = 1;
    public User Applicant { get; set; } = null!;
}
