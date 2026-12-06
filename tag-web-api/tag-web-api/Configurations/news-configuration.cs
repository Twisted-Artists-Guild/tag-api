// <copyright file="news-configuration.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Models.Configurations;

public class NewsConfiguration : IEntityTypeConfiguration<NewsStory>
{
    public void Configure(EntityTypeBuilder<NewsStory> builder)
    {
        builder.ToTable("NewsStories", table =>
        {
            table.HasCheckConstraint("CK_NewsStories_Status", "\"Status\" BETWEEN 0 AND 4");
            table.HasCheckConstraint("CK_NewsStories_Publication", "\"Status\" NOT IN (2, 3) OR \"PublishedAt\" IS NOT NULL");
        });
        builder.HasKey(story => story.NewsStoryID);
        builder.Property(story => story.Path).IsRequired().HasMaxLength(160);
        builder.HasIndex(story => story.Path).IsUnique();
        builder.Property(story => story.Title).IsRequired().HasMaxLength(1000);
        builder.Property(story => story.Byline).IsRequired().HasMaxLength(1000);
        builder.Property(story => story.Body).IsRequired();
        builder.Property(story => story.Revision).IsConcurrencyToken();
        builder.HasIndex(story => new { story.Status, story.NewsStoryID });
        builder.HasIndex(story => story.CreatedByUserID);
        builder.HasOne<User>().WithMany().HasForeignKey(story => story.CreatedByUserID).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(story => story.CoverPic).WithMany().HasForeignKey(story => story.CoverPicID).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne(story => story.ProfilePic).WithMany().HasForeignKey(story => story.ProfilePicID).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne(story => story.Gallery).WithMany().HasForeignKey(story => story.GalleryID).OnDelete(DeleteBehavior.SetNull);
    }
}

public class NewsContributorConfiguration : IEntityTypeConfiguration<Linker_NewsToContributor>
{
    public void Configure(EntityTypeBuilder<Linker_NewsToContributor> builder)
    {
        builder.ToTable("Linker_NewsToContributors", table =>
        {
            table.HasCheckConstraint("CK_NewsContributor_Role", "\"Role\" IN ('author', 'editor')");
            table.HasCheckConstraint("CK_NewsContributor_Identity", "\"EntityType\" IN ('User', 'Artist') AND \"EntityID\" > 0 AND (\"EntityType\" <> 'User' OR \"EntityID\" = \"UserID\")");
        });
        builder.HasKey(link => link.Linker_NewsToContributorID);
        builder.Property(link => link.Role).IsRequired().HasMaxLength(20);
        builder.Property(link => link.EntityType).IsRequired().HasMaxLength(50);
        builder.HasOne<NewsStory>().WithMany(story => story.Contributors).HasForeignKey(link => link.NewsStoryID).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(link => link.UserID).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(link => new { link.NewsStoryID, link.Role }).IsUnique();
        builder.HasIndex(link => new { link.EntityType, link.EntityID });
    }

}

public class NewsAuthorApplicationConfiguration : IEntityTypeConfiguration<NewsAuthorApplication>
{
    public void Configure(EntityTypeBuilder<NewsAuthorApplication> builder)
    {
        builder.ToTable("NewsAuthorApplications", table =>
        {
            table.HasCheckConstraint("CK_NewsApplications_Status", "\"Status\" BETWEEN 0 AND 2");
            table.HasCheckConstraint("CK_NewsApplications_Approval",
                "(\"ApprovedAt\" IS NULL AND \"ApprovedByline\" IS NULL AND \"ApprovedProposedScope\" IS NULL AND \"Status\" <> 1) OR "
                + "(\"ApprovedAt\" IS NOT NULL AND \"ApprovedByline\" IS NOT NULL AND \"ApprovedProposedScope\" IS NOT NULL)");
        });
        builder.HasKey(application => application.UserID);
        builder.Property(application => application.UserID).ValueGeneratedNever();
        builder.Property(application => application.Byline).IsRequired().HasMaxLength(300);
        builder.Property(application => application.ProposedScope).IsRequired().HasMaxLength(4000);
        builder.Property(application => application.ApprovedByline).HasMaxLength(300);
        builder.Property(application => application.ApprovedProposedScope).HasMaxLength(4000);
        builder.Property(application => application.Interests).IsRequired().HasMaxLength(4000);
        builder.Property(application => application.WritingSample).IsRequired().HasMaxLength(10000);
        builder.Property(application => application.SampleUrl).HasMaxLength(2048);
        builder.Property(application => application.ReviewNotes).HasMaxLength(4000);
        builder.Property(application => application.Revision).IsConcurrencyToken();
        builder.HasOne(application => application.Applicant).WithMany()
            .HasForeignKey(application => application.UserID).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(application => application.ReviewedByUserID)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(application => new { application.Status, application.UserID });
    }
}
