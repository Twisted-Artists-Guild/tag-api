// <copyright file="news-controller-tests.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.DTOs;
using TAGWEBAPI.Models;
using TAGWEBAPI.Services;
using Xunit;

namespace tagApiUnitTests;

public class NewsControllerTests
{
    private static ClaimsPrincipal Actor(int id, params string[] permissions) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id.ToString()) }
            .Concat(permissions.Select(permission => new Claim("permissions", permission))), "TestAuth"));

    private static CreateNewsRequest Draft(string path = "community-news", NewsIdentityRequest? author = null) => new()
    {
        Path = path, Title = "Community news", Byline = "A community story.", Body = "<p>The story.</p>",
        Author = author ?? new NewsIdentityRequest { Type = NewsIdentityType.User, Id = 7 },
    };

    private static UpdateNewsRequest Edit(int revision, NewsIdentityRequest? editor = null) => new()
    {
        Title = "Edited story", Byline = "Edited summary", Body = "<p>Edited body.</p>",
        Revision = revision, Editor = editor,
    };

    private sealed class Fixture
    {
        public string DatabaseName { get; } = Guid.NewGuid().ToString();
        public DbContextOptions<TAGDBContext> Options { get; }

        public Fixture(string? postgresConnection = null)
        {
            var builder = new DbContextOptionsBuilder<TAGDBContext>();
            if (postgresConnection == null) builder.UseInMemoryDatabase(DatabaseName);
            else builder.UseNpgsql(new NpgsqlConnectionStringBuilder(postgresConnection)
                { Database = $"news_test_{DatabaseName.Replace("-", "")}" }.ConnectionString);
            Options = builder.Options;
        }

        public async Task SeedAsync()
        {
            await using var context = new TAGDBContext(Options);
            if (context.Database.IsRelational()) await context.Database.EnsureCreatedAsync();
            context.Users.AddRange(
                new User { UserID = 7, EmailOne = "writer@example.test", Username = "writer", PreferredName = "Writer" },
                new User { UserID = 8, EmailOne = "editor@example.test", Username = "editor", PreferredName = "Editor" },
                new User { UserID = 9, EmailOne = "other@example.test", Username = "other" });
            context.Artists.AddRange(
                new Artist { ArtistID = 41, Title = "Writer studio", Path = "writer-studio", Applied = DateTime.UtcNow, Since = DateTime.UtcNow },
                new Artist { ArtistID = 42, Title = "Editor studio", Path = "editor-studio", Applied = DateTime.UtcNow, Since = DateTime.UtcNow });
            context.Set<Linker_UserToArtist>().AddRange(
                new Linker_UserToArtist { UserID = 7, ArtistID = 41, Role = "Member" },
                new Linker_UserToArtist { UserID = 8, ArtistID = 42, Role = "Member" });
            await context.SaveChangesAsync();
        }

        public async Task<T> RunAsync<T>(Func<NewsService, Task<T>> action)
        {
            await using var context = new TAGDBContext(Options);
            return await action(new NewsService(context));
        }
    }

    [Theory]
    [InlineData(NewsStatus.Draft, false)]
    [InlineData(NewsStatus.InReview, false)]
    [InlineData(NewsStatus.Published, true)]
    [InlineData(NewsStatus.Archived, true)]
    [InlineData(NewsStatus.Removed, false)]
    public async Task PublicReads_ExposeOnlyPublishedAndArchived(NewsStatus status, bool isPublic)
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        await using (var context = new TAGDBContext(fixture.Options))
        {
            context.NewsStories.Add(new NewsStory
            {
                NewsStoryID = 101, Path = "visibility-test", Title = "Story", Byline = "Summary", Body = "<p>Private or public.</p>",
                CreatedByUserID = 7, Status = status,
                Contributors = new List<Linker_NewsToContributor>
                {
                    new() { Role = "author", EntityType = LinkedEntityTypes.User, EntityID = 7, UserID = 7 },
                    new() { Role = "editor", EntityType = LinkedEntityTypes.User, EntityID = 8, UserID = 8 },
                },
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, PublishedAt = DateTimeOffset.UtcNow,
            });
            await context.SaveChangesAsync();
        }

        var list = await fixture.RunAsync(service => service.ListAsync(null, 20, default));
        Assert.Equal(isPublic ? 1 : 0, list.Items.Count);
        if (isPublic)
        {
            var byId = await fixture.RunAsync(service => service.GetAsync(101, null, default));
            var byPath = await fixture.RunAsync(service => service.GetAsync(null, "visibility-test", default));
            Assert.Equal(byId.Story, byPath.Story);
            Assert.Equal(byId.Body, byPath.Body);
            Assert.Equal(byId.GalleryID, byPath.GalleryID);
            Assert.Equal(byId.GalleryItems.ToArray(), byPath.GalleryItems.ToArray());
            Assert.Equal("/user/writer", byId.Story.Author.Href);
            Assert.Equal("/user/editor", byId.Story.Editor!.Href);
        }
        else
        {
            Assert.Equal(404, (await Assert.ThrowsAsync<NewsRequestException>(() =>
                fixture.RunAsync(service => service.GetAsync(101, null, default)))).StatusCode);
            Assert.Equal(404, (await Assert.ThrowsAsync<NewsRequestException>(() =>
                fixture.RunAsync(service => service.GetAsync(null, "visibility-test", default)))).StatusCode);
        }
    }

    [Fact]
    public async Task Workflow_LocksSubmittedContent_RequiresPublisher_AndRetainsArtistCredits()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var writer = Actor(7, "news:create");
        var editor = Actor(8, "news:update");
        var publisher = Actor(8, "news:update", "news:publish");
        var response = await fixture.RunAsync(service => service.CreateAsync(writer, Draft(author: new() { Type = NewsIdentityType.Artist, Id = 41 }), default));
        var id = response.Story.NewsStoryID;
        Assert.Equal(NewsStatus.Draft, response.Story.Status);
        Assert.Null(response.Story.PublishedAt);
        Assert.Equal("/artists/writer-studio", response.Story.Author.Href);
        response = await fixture.RunAsync(service => service.UpdateAsync(writer, id, Edit(response.Story.Revision), default));
        response = await fixture.RunAsync(service => service.ChangeStatusAsync(writer, id,
            new() { Status = NewsStatus.InReview, Revision = response.Story.Revision }, default));

        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.UpdateAsync(writer, id, Edit(response.Story.Revision), default)))).StatusCode);
        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.ChangeStatusAsync(editor, id,
                new() { Status = NewsStatus.Published, Revision = response.Story.Revision }, default)))).StatusCode);

        response = await fixture.RunAsync(service => service.UpdateAsync(editor, id,
            Edit(response.Story.Revision, new() { Type = NewsIdentityType.Artist, Id = 42 }), default));
        response = await fixture.RunAsync(service => service.ChangeStatusAsync(publisher, id,
            new() { Status = NewsStatus.Published, Revision = response.Story.Revision }, default));
        Assert.NotNull(response.Story.PublishedAt);
        Assert.Equal("/artists/editor-studio", response.Story.Editor!.Href);
        Assert.Equal("/artists/writer-studio", response.Story.Author.Href);
        response = await fixture.RunAsync(service => service.ChangeStatusAsync(publisher, id,
            new() { Status = NewsStatus.Archived, Revision = response.Story.Revision }, default));
        Assert.Equal(NewsStatus.Archived, (await fixture.RunAsync(service => service.GetAsync(id, null, default))).Story.Status);
        response = await fixture.RunAsync(service => service.ChangeStatusAsync(publisher, id,
            new() { Status = NewsStatus.Removed, Revision = response.Story.Revision }, default));
        Assert.Equal(NewsStatus.Removed, response.Story.Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.GetAsync(id, null, default)))).StatusCode);
        await using var saved = new TAGDBContext(fixture.Options);
        Assert.True(await saved.NewsStories.AnyAsync(story => story.NewsStoryID == id));
    }

    [Fact]
    public async Task Workspace_RejectsStrangersAndSpoofedContributorIdentities()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        foreach (var identity in new[]
        {
            new NewsIdentityRequest { Type = NewsIdentityType.User, Id = 8 },
            new NewsIdentityRequest { Type = NewsIdentityType.Artist, Id = 42 },
        })
        {
            Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() =>
                fixture.RunAsync(service => service.CreateAsync(Actor(7, "news:create"), Draft(author: identity), default)))).StatusCode);
        }

        var response = await fixture.RunAsync(service => service.CreateAsync(Actor(7, "news:create"), Draft(), default));
        var id = response.Story.NewsStoryID;
        Assert.Empty((await fixture.RunAsync(service => service.ListWorkspaceAsync(Actor(9, "news:create"), null, 20, null, default))).Items);
        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.GetWorkspaceAsync(Actor(9, "news:create"), id, default)))).StatusCode);
        response = await fixture.RunAsync(service => service.ChangeStatusAsync(Actor(7, "news:create"), id,
            new() { Status = NewsStatus.InReview, Revision = response.Story.Revision }, default));
        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.UpdateAsync(Actor(8, "news:update"), id,
                Edit(response.Story.Revision, new() { Type = NewsIdentityType.Artist, Id = 41 }), default)))).StatusCode);
    }

    [Fact]
    public async Task Workflow_RejectsStaleWritesAndPublishBypass_AllowsReturnAndSelfPublication()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var author = Actor(7, "news:create", "news:update", "news:publish");
        var response = await fixture.RunAsync(service => service.CreateAsync(author, Draft(), default));
        var id = response.Story.NewsStoryID;
        Assert.Equal(409, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.ChangeStatusAsync(author, id,
                new() { Status = NewsStatus.Published, Revision = 1 }, default)))).StatusCode);
        response = await fixture.RunAsync(service => service.UpdateAsync(author, id, Edit(1), default));
        Assert.Equal(409, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.UpdateAsync(author, id, Edit(1) with { Title = "Stale content" }, default)))).StatusCode);
        Assert.Equal("Edited story", (await fixture.RunAsync(service => service.GetWorkspaceAsync(author, id, default))).Story.Title);
        response = await fixture.RunAsync(service => service.ChangeStatusAsync(author, id,
            new() { Status = NewsStatus.InReview, Revision = response.Story.Revision }, default));
        response = await fixture.RunAsync(service => service.ChangeStatusAsync(author, id,
            new() { Status = NewsStatus.Draft, Revision = response.Story.Revision }, default));
        response = await fixture.RunAsync(service => service.ChangeStatusAsync(author, id,
            new() { Status = NewsStatus.InReview, Revision = response.Story.Revision }, default));
        response = await fixture.RunAsync(service => service.ChangeStatusAsync(author, id,
            new() { Status = NewsStatus.Published, Revision = response.Story.Revision }, default));
        Assert.Equal(7, response.Story.Editor!.Id);
        Assert.Equal(409, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.UpdateAsync(author, id, Edit(response.Story.Revision), default)))).StatusCode);
    }

    [Fact]
    public async Task Listing_UsesExclusiveCursor_AndRejectsInvalidSizesAndDuplicatePaths()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var actor = Actor(7, "news:create", "news:update", "news:publish");
        for (var i = 1; i <= 3; i++)
        {
            var response = await fixture.RunAsync(service => service.CreateAsync(actor, Draft($"news-{i}"), default));
            var id = response.Story.NewsStoryID;
            response = await fixture.RunAsync(service => service.ChangeStatusAsync(actor, id,
                new() { Status = NewsStatus.InReview, Revision = response.Story.Revision }, default));
            await fixture.RunAsync(service => service.ChangeStatusAsync(actor, id,
                new() { Status = NewsStatus.Published, Revision = response.Story.Revision }, default));
        }

        var first = await fixture.RunAsync(service => service.ListAsync(null, 2, default));
        var second = await fixture.RunAsync(service => service.ListAsync(first.NextCursor, 2, default));
        Assert.Equal(new[] { "news-3", "news-2", "news-1" }, first.Items.Concat(second.Items).Select(story => story.Path));
        Assert.Null(second.NextCursor);
        Assert.Equal(400, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.ListAsync(null, 101, default)))).StatusCode);
        Assert.Equal(409, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.CreateAsync(actor, Draft("news-1"), default)))).StatusCode);
    }

    [Fact]
    public async Task Applications_ApprovalUnlocksAccountAndLinkedArtistsWithoutNewToken()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var applicant = Actor(7);
        Assert.False((await fixture.RunAsync(service => service.AccessAsync(applicant, default))).CanCreate);
        var application = await fixture.RunAsync(service => service.SubmitApplicationAsync(applicant,
            new() { Byline = "  Community arts correspondent  ", ProposedScope = "  Local exhibitions and artist interviews.  ",
                Interests = "Community reporting", WritingSample = "An original writing sample.", TermsAccepted = true }, default));
        Assert.Equal(NewsApplicationStatus.Pending, application.Status);
        Assert.Equal("Community arts correspondent", application.Byline);
        Assert.Equal("Local exhibitions and artist interviews.", application.ProposedScope);
        Assert.Null((await fixture.RunAsync(service => service.AccessAsync(applicant, default))).Identities
            .Single(identity => identity.Type == NewsIdentityType.User).Byline);
        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.ReviewApplicationAsync(Actor(9), 7, new() { Status = NewsApplicationStatus.Approved, Revision = 1 }, default)))).StatusCode);
        await fixture.RunAsync(service => service.ReviewApplicationAsync(Actor(8, "news:update"), 7,
            new() { Status = NewsApplicationStatus.Approved, Revision = application.Revision }, default));
        var access = await fixture.RunAsync(service => service.AccessAsync(applicant, default));
        Assert.True(access.CanCreate);
        Assert.Equal(application.Byline, access.Identities.Single(identity => identity.Type == NewsIdentityType.User).Byline);
        Assert.Contains(access.Identities, identity => identity.Type == NewsIdentityType.Artist && identity.Id == 41);
        var userStory = await fixture.RunAsync(service => service.CreateAsync(applicant, Draft("user-story"), default));
        Assert.Equal(application.Byline, userStory.Story.Author.Byline);
        Assert.Equal("A community story.", userStory.Story.Byline);
        var artistStory = await fixture.RunAsync(service => service.CreateAsync(applicant,
            Draft("artist-story", new() { Type = NewsIdentityType.Artist, Id = 41 }), default));
        Assert.Null(artistStory.Story.Author.Byline);
        var drafts = await fixture.RunAsync(service => service.ListWorkspaceAsync(applicant, null, 20, NewsStatus.Draft, default, true));
        Assert.Equal(2, drafts.Items.Count);
        Assert.All(drafts.Items, story => Assert.Equal(7, story.CreatedByUserID));
        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.CreateAsync(applicant, Draft("spoofed", new() { Type = NewsIdentityType.Artist, Id = 42 }), default)))).StatusCode);
    }

    [Fact]
    public async Task Applications_ValidateTermsSamplesReviewsAndResubmission()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var request = new SubmitNewsApplicationRequest
            { Byline = "Arts correspondent", ProposedScope = "Artist interviews", Interests = "Reporting", WritingSample = "Sample", TermsAccepted = true };
        foreach (var invalid in new[] { request with { TermsAccepted = false },
            request with { Byline = " " }, request with { ProposedScope = "" },
            request with { Byline = new string('x', 301) }, request with { ProposedScope = new string('x', 4001) },
            request with { WritingSample = "" }, request with { SampleUrl = "javascript:alert(1)" } })
        {
            Assert.Equal(400, (await Assert.ThrowsAsync<NewsRequestException>(() =>
                fixture.RunAsync(service => service.SubmitApplicationAsync(Actor(7), invalid, default)))).StatusCode);
        }

        var application = await fixture.RunAsync(service => service.SubmitApplicationAsync(Actor(7), request, default));
        Assert.Equal(409, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.SubmitApplicationAsync(Actor(7), request, default)))).StatusCode);
        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.ReviewApplicationAsync(Actor(7, "news:update"), 7, new() { Status = NewsApplicationStatus.Approved, Revision = 1 }, default)))).StatusCode);
        var editor = Actor(8, "news:update");
        Assert.Equal(400, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.ReviewApplicationAsync(editor, 7, new() { Status = NewsApplicationStatus.Declined, Revision = 1 }, default)))).StatusCode);
        Assert.Equal(409, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.ReviewApplicationAsync(editor, 7, new() { Status = NewsApplicationStatus.Approved, Revision = 99 }, default)))).StatusCode);
        await fixture.RunAsync(service => service.ReviewApplicationAsync(editor, 7,
            new() { Status = NewsApplicationStatus.Declined, Revision = application.Revision, Notes = "Please provide more detail." }, default));
        Assert.False((await fixture.RunAsync(service => service.AccessAsync(Actor(7), default))).CanCreate);
        application = await fixture.RunAsync(service => service.SubmitApplicationAsync(Actor(7), request, default));
        Assert.Equal(NewsApplicationStatus.Pending, application.Status);
        Assert.Null(application.ReviewNotes);
        var admin = Actor(9);
        ((ClaimsIdentity)admin.Identity!).AddClaim(new Claim(ClaimTypes.Role, "admin"));
        Assert.Single((await fixture.RunAsync(service => service.ListApplicationsAsync(admin, null, 20, default))).Items);
        await fixture.RunAsync(service => service.ReviewApplicationAsync(admin, 7,
            new() { Status = NewsApplicationStatus.Approved, Revision = application.Revision }, default));
        Assert.Equal(NewsApplicationStatus.Approved,
            (await fixture.RunAsync(service => service.MyApplicationAsync(Actor(7), default))).Application!.Status);
    }

    [Fact]
    public async Task Applications_UpdatesKeepApprovedValuesLiveUntilSignoff()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var author = Actor(7);
        var editor = Actor(8, "news:update", "news:publish");
        var fields = new SubmitNewsApplicationRequest
        {
            Byline = "Arts correspondent", ProposedScope = "Artist interviews",
            Interests = "Reporting", WritingSample = "An original sample.", TermsAccepted = true,
        };
        var application = await fixture.RunAsync(service => service.SubmitApplicationAsync(author, fields, default));
        application = await fixture.RunAsync(service => service.ReviewApplicationAsync(editor, 7,
            new() { Status = NewsApplicationStatus.Approved, Revision = application.Revision }, default));
        var approvedAt = application.ApprovedAt;
        var story = await fixture.RunAsync(service => service.CreateAsync(author, Draft("approved-profile"), default));
        story = await fixture.RunAsync(service => service.ChangeStatusAsync(author, story.Story.NewsStoryID,
            new() { Status = NewsStatus.InReview, Revision = story.Story.Revision }, default));
        story = await fixture.RunAsync(service => service.ChangeStatusAsync(editor, story.Story.NewsStoryID,
            new() { Status = NewsStatus.Published, Revision = story.Story.Revision }, default));
        var updates = new UpdateNewsApplicationRequest
        {
            Revision = application.Revision,
            Application = fields with { Byline = "Arts and events correspondent", ProposedScope = "Artist interviews and events" },
        };
        application = await fixture.RunAsync(service => service.UpdateApplicationAsync(author, updates, default));
        Assert.Equal(NewsApplicationStatus.Pending, application.Status);
        Assert.Equal(updates.Application.Byline, application.Byline);
        Assert.Equal(fields.Byline, application.ApprovedByline);
        Assert.Equal(fields.ProposedScope, application.ApprovedProposedScope);
        Assert.Equal(approvedAt, application.ApprovedAt);
        Assert.Null(application.ReviewedAt);
        Assert.Null(application.ReviewedByUserID);
        Assert.Null(application.ReviewNotes);
        var access = await fixture.RunAsync(service => service.AccessAsync(author, default));
        Assert.True(access.CanCreate);
        Assert.Equal(fields.Byline, access.Identities.Single(identity => identity.Type == NewsIdentityType.User).Byline);
        Assert.Equal(fields.Byline, (await fixture.RunAsync(service => service.GetAsync(story.Story.NewsStoryID, null, default))).Story.Author.Byline);
        var queue = (await fixture.RunAsync(service => service.ListApplicationsAsync(editor, null, 20, default))).Items;
        Assert.Equal(updates.Application.ProposedScope, Assert.Single(queue).ProposedScope);
        Assert.Equal(409, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.UpdateApplicationAsync(author, updates, default)))).StatusCode);
        Assert.Equal(404, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.UpdateApplicationAsync(editor, updates with { Revision = application.Revision }, default)))).StatusCode);
        Assert.Equal(400, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.UpdateApplicationAsync(author, updates with
            { Revision = application.Revision, Application = fields with { TermsAccepted = false } }, default)))).StatusCode);
        application = await fixture.RunAsync(service => service.ReviewApplicationAsync(editor, 7,
            new() { Status = NewsApplicationStatus.Declined, Revision = application.Revision, Notes = "Narrow the new scope." }, default));
        Assert.True((await fixture.RunAsync(service => service.AccessAsync(author, default))).CanCreate);
        Assert.Equal(fields.Byline, (await fixture.RunAsync(service => service.GetAsync(story.Story.NewsStoryID, null, default))).Story.Author.Byline);
        application = await fixture.RunAsync(service => service.UpdateApplicationAsync(author,
            updates with { Revision = application.Revision }, default));
        application = await fixture.RunAsync(service => service.ReviewApplicationAsync(editor, 7,
            new() { Status = NewsApplicationStatus.Approved, Revision = application.Revision }, default));
        Assert.Equal(updates.Application.Byline, application.ApprovedByline);
        Assert.Equal(updates.Application.ProposedScope, application.ApprovedProposedScope);
        Assert.Equal(updates.Application.Byline, (await fixture.RunAsync(service => service.GetAsync(story.Story.NewsStoryID, null, default))).Story.Author.Byline);
    }

    [Fact]
    public async Task Applications_RejectConcurrentApplicantEdits()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var fields = new SubmitNewsApplicationRequest
        { Byline = "Arts correspondent", ProposedScope = "Artist interviews", Interests = "Reporting", WritingSample = "Sample", TermsAccepted = true };
        await fixture.RunAsync(service => service.SubmitApplicationAsync(Actor(7), fields, default));
        await using var first = new TAGDBContext(fixture.Options);
        await using var second = new TAGDBContext(fixture.Options);
        await first.NewsAuthorApplications.Include(application => application.Applicant).SingleAsync();
        await second.NewsAuthorApplications.Include(application => application.Applicant).SingleAsync();
        await new NewsService(first).UpdateApplicationAsync(Actor(7),
            new() { Revision = 1, Application = fields with { Byline = "New approved candidate" } }, default);
        Assert.Equal(409, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            new NewsService(second).UpdateApplicationAsync(Actor(7),
                new() { Revision = 1, Application = fields with { Byline = "Stale edit" } }, default))).StatusCode);
        Assert.Equal("New approved candidate",
            (await fixture.RunAsync(service => service.MyApplicationAsync(Actor(7), default))).Application!.Byline);
    }

    [Theory]
    [InlineData("roles")]
    [InlineData(ClaimTypes.Role)]
    public async Task AdminRole_OverridesNewsPermissionsAndAllowsOwnApplicationApproval(string roleClaimType)
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var admin = Actor(7);
        ((ClaimsIdentity)admin.Identity!).AddClaim(new Claim(roleClaimType, "admin"));
        var access = await fixture.RunAsync(service => service.AccessAsync(admin, default));
        Assert.True(access.CanCreate);
        Assert.True(access.CanEdit);
        Assert.True(access.CanPublish);
        Assert.True(access.CanReviewApplications);
        Assert.True(access.CanReviewOwnApplication);
        Assert.False(admin.HasClaim("permissions", "news:update"));
        var application = await fixture.RunAsync(service => service.SubmitApplicationAsync(admin,
            new() { Byline = "Guild news editor", ProposedScope = "Guild announcements", Interests = "Community",
                WritingSample = "An original sample.", TermsAccepted = true }, default));
        var draft = await fixture.RunAsync(service => service.CreateAsync(admin, Draft("admin-story"), default));
        Assert.Null(draft.Story.Author.Byline);
        Assert.Contains((await fixture.RunAsync(service => service.ListApplicationsAsync(admin, null, 20, default))).Items,
            item => item.UserID == 7);
        application = await fixture.RunAsync(service => service.ReviewApplicationAsync(admin, 7,
            new() { Status = NewsApplicationStatus.Approved, Revision = application.Revision }, default));
        Assert.Equal(7, application.ReviewedByUserID);
        draft = await fixture.RunAsync(service => service.ChangeStatusAsync(admin, draft.Story.NewsStoryID,
            new() { Status = NewsStatus.InReview, Revision = draft.Story.Revision }, default));
        draft = await fixture.RunAsync(service => service.UpdateAsync(admin, draft.Story.NewsStoryID, Edit(draft.Story.Revision), default));
        draft = await fixture.RunAsync(service => service.ChangeStatusAsync(admin, draft.Story.NewsStoryID,
            new() { Status = NewsStatus.Published, Revision = draft.Story.Revision }, default));
        var published = await fixture.RunAsync(service => service.GetAsync(draft.Story.NewsStoryID, null, default));
        Assert.Equal(application.Byline, published.Story.Author.Byline);
        Assert.Equal(application.Byline, published.Story.Editor!.Byline);
    }

    [Fact]
    public async Task MediaLibrary_PaginatesOwnedMediaAndPreservesGalleryOrder()
    {
        var fixture = new Fixture(Environment.GetEnvironmentVariable("TAG_NEWS_TEST_CONNECTION"));
        await fixture.SeedAsync();
        await using (var context = new TAGDBContext(fixture.Options))
        {
            context.Pictures.AddRange(
                new Picture { PictureID = 51, UserID = 7, URL = "https://example.test/author.jpg" },
                new Picture { PictureID = 52, ArtistID = 41, URL = "https://example.test/artist.jpg" },
                new Picture { PictureID = 53, UserID = 8, URL = "https://example.test/editor.jpg" },
                new Picture { PictureID = 54, ArtistID = 42, URL = "https://example.test/editor-artist.jpg" },
                new Picture { PictureID = 55, UserID = 9, URL = "https://example.test/other.jpg" });
            context.Videos.Add(new Video { VideoID = 72, ArtistID = 41, URL = "https://example.test/video", EmbedURL = "https://example.test/embed" });
            await context.SaveChangesAsync();
        }
        var author = Actor(7);
        var editor = Actor(8, "news:update");
        var application = await fixture.RunAsync(service => service.SubmitApplicationAsync(author,
            new() { Byline = "Artist correspondent", ProposedScope = "Artist news", Interests = "Artist news", WritingSample = "An original sample.", TermsAccepted = true }, default));
        await fixture.RunAsync(service => service.ReviewApplicationAsync(editor, 7,
            new() { Status = NewsApplicationStatus.Approved, Revision = application.Revision }, default));
        Assert.True((await fixture.RunAsync(service => service.AccessAsync(author, default))).CanCreate);
        var record = await fixture.RunAsync(service => service.CreateAsync(author,
            Draft(author: new() { Type = NewsIdentityType.Artist, Id = 41 }), default));
        var first = await fixture.RunAsync(service => service.MediaAsync(author, "picture", null, null, 1, default));
        Assert.Equal(52, Assert.Single(first.Items).Id);
        var second = await fixture.RunAsync(service => service.MediaAsync(author, "picture", null, first.NextCursor, 1, default));
        Assert.Equal(51, Assert.Single(second.Items).Id);
        Assert.Null(second.NextCursor);
        var editorialMedia = await fixture.RunAsync(service => service.MediaAsync(editor, "picture", record.Story.NewsStoryID, null, 20, default));
        Assert.Equal(new[] { 54, 53, 52, 51 }, editorialMedia.Items.Select(item => item.Id).ToArray());
        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.MediaAsync(Actor(9, "news:create"), "picture", record.Story.NewsStoryID, null, 20, default)))).StatusCode);
        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.UpdateMediaAsync(author, record.Story.NewsStoryID, new()
            { CoverPicID = 55, Revision = record.Story.Revision, GalleryItems = Array.Empty<NewsGalleryItemRequest>() }, default)))).StatusCode);
        var media = new UpdateNewsMediaRequest
        {
            CoverPicID = 52, ProfilePicID = 51, Revision = record.Story.Revision,
            GalleryItems = new NewsGalleryItemRequest[] { new() { PictureID = 51, Caption = "Author photograph" }, new() { VideoID = 72 } },
        };
        record = await fixture.RunAsync(service => service.UpdateMediaAsync(author, record.Story.NewsStoryID, media, default));
        record = await fixture.RunAsync(service => service.UpdateMediaAsync(author, record.Story.NewsStoryID,
            media with { Revision = record.Story.Revision, GalleryItems = media.GalleryItems.Reverse().ToArray() }, default));
        Assert.Equal(72, record.GalleryItems[0].VideoID);
        Assert.Equal(51, record.GalleryItems[1].PictureID);
        Assert.Equal("Author photograph", record.GalleryItems[1].Caption);
        Assert.Equal(52, record.Story.CoverPic!.PictureID);
        Assert.Equal(2, (await fixture.RunAsync(service => service.GetWorkspaceAsync(author, record.Story.NewsStoryID, default))).GalleryItems.Count);
    }

    [Fact]
    public async Task Applications_RejectConcurrentReviewsAndUnregisteredAccounts()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        await using (var context = new TAGDBContext(fixture.Options))
        {
            context.Users.Add(new User { UserID = 99, Username = "", EmailOne = "unfinished@example.test" });
            await context.SaveChangesAsync();
        }
        Assert.Equal(400, (await Assert.ThrowsAsync<NewsRequestException>(() =>
            fixture.RunAsync(service => service.AccessAsync(Actor(99), default)))).StatusCode);
        await fixture.RunAsync(service => service.SubmitApplicationAsync(Actor(7),
            new() { Byline = "News correspondent", ProposedScope = "Community news", Interests = "News", WritingSample = "Sample", TermsAccepted = true }, default));
        await using var first = new TAGDBContext(fixture.Options);
        await using var second = new TAGDBContext(fixture.Options);
        await first.NewsAuthorApplications.Include(application => application.Applicant).SingleAsync();
        await second.NewsAuthorApplications.Include(application => application.Applicant).SingleAsync();
        await new NewsService(first).ReviewApplicationAsync(Actor(8, "news:update"), 7,
            new() { Status = NewsApplicationStatus.Approved, Revision = 1 }, default);
        Assert.Equal(409, (await Assert.ThrowsAsync<NewsRequestException>(() => new NewsService(second)
            .ReviewApplicationAsync(Actor(8, "news:update"), 7,
                new() { Status = NewsApplicationStatus.Declined, Revision = 1, Notes = "Stale review." }, default))).StatusCode);
        Assert.Equal(NewsApplicationStatus.Approved,
            (await fixture.RunAsync(service => service.MyApplicationAsync(Actor(7), default))).Application!.Status);
    }

    [Fact]
    public async Task SharedGallery_AddsOwnedVideoAndRejectsStaleOrInvalidChanges()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var author = Actor(7, "news:create");
        var story = await fixture.RunAsync(service => service.CreateAsync(author, Draft(), default));
        var id = story.Story.NewsStoryID;
        var request = new AddNewsGalleryVideoRequest
        {
            Url = "https://vimeo.com/123456789", EmbedURL = "https://player.vimeo.com/video/123456789",
            ThumbnailURL = "https://vumbnail.com/123456789.jpg", Provider = "vimeo", Revision = story.Story.Revision,
        };
        var access = await fixture.RunAsync(service => service.MediaAccessAsync(author, id, default));
        Assert.True(access.CanManage);
        Assert.Equal(7, access.UserID);
        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.AddGalleryVideoAsync(Actor(9, "news:create"), id, request, default)))).StatusCode);
        Assert.Equal(400, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.AddGalleryVideoAsync(author, id, request with { EmbedURL = "http://example.com/video" }, default)))).StatusCode);
        var updated = await fixture.RunAsync(service => service.AddGalleryVideoAsync(author, id, request, default));
        Assert.Equal(2, updated.Story.Revision);
        Assert.Single(updated.GalleryItems);
        Assert.Equal(request.EmbedURL, updated.GalleryItems[0].EmbedUrl);
        await using (var context = new TAGDBContext(fixture.Options))
        {
            var video = await context.Videos.SingleAsync();
            Assert.Equal(7, video.UserID);
            Assert.Equal(video.VideoID, updated.GalleryItems[0].VideoID);
        }
        Assert.Equal(409, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.AddGalleryVideoAsync(author, id, request, default)))).StatusCode);
        var repeated = await fixture.RunAsync(service => service.AddGalleryVideoAsync(author, id,
            request with { Revision = updated.Story.Revision }, default));
        Assert.Single(repeated.GalleryItems);
        Assert.Equal(updated.Story.Revision, repeated.Story.Revision);
    }

    [Fact]
    public async Task SharedGallery_RespectsReviewAccessAndPreservesEditorAttribution()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var author = Actor(7, "news:create");
        var editor = Actor(8, "news:update");
        var story = await fixture.RunAsync(service => service.CreateAsync(author, Draft(), default));
        var id = story.Story.NewsStoryID;
        story = await fixture.RunAsync(service => service.ChangeStatusAsync(author, id,
            new() { Status = NewsStatus.InReview, Revision = story.Story.Revision }, default));
        Assert.Equal(403, (await Assert.ThrowsAsync<NewsRequestException>(() => fixture.RunAsync(service =>
            service.MediaAccessAsync(author, id, default)))).StatusCode);
        Assert.True((await fixture.RunAsync(service => service.MediaAccessAsync(editor, id, default))).CanManage);
        story = await fixture.RunAsync(service => service.AddGalleryVideoAsync(editor, id, new()
        {
            Url = "https://www.youtube.com/watch?v=test", EmbedURL = "https://www.youtube.com/embed/test",
            Provider = "youtube", Revision = story.Story.Revision,
            Editor = new() { Type = NewsIdentityType.Artist, Id = 42 },
        }, default));
        Assert.Equal(NewsIdentityType.Artist, story.Story.Editor!.Type);
        Assert.Equal(42, story.Story.Editor.Id);
    }

    [Fact]
    public async Task HttpApi_ValidatesJwtPermissionsPayloadsAndPublicVisibility()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddDbContext<TAGDBContext>(options => options.UseInMemoryDatabase(fixture.DatabaseName));
                services.AddScoped<INewsService, NewsService>();
                services.AddControllers().AddApplicationPart(typeof(NewsController).Assembly);
                services.AddProblemDetails();
                services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
                {
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuerSigningKey = true, IssuerSigningKey = key,
                        ValidateIssuer = false, ValidateAudience = false,
                    };
                });
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseExceptionHandler();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            })).StartAsync();
        using var client = host.GetTestClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/news", Draft())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/news/applications/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/news/1/media/access")).StatusCode);

        void SignIn(params string[] permissions)
        {
            var token = new JwtSecurityToken(claims: new[] { new Claim("sub", "7") }
                .Concat(permissions.Select(permission => new Claim("permissions", permission))),
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        }

        SignIn();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/news", Draft())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/news/applications")).StatusCode);
        var applied = await client.PostAsJsonAsync("/api/news/applications",
            new SubmitNewsApplicationRequest { Byline = "Community correspondent", ProposedScope = "Local guild news",
                Interests = "Community news", WritingSample = "A sample.", TermsAccepted = true });
        Assert.Equal(HttpStatusCode.Created, applied.StatusCode);
        Assert.NotNull(applied.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(applied.Headers.Location)).StatusCode);
        SignIn("news:create");
        var updateApplication = new UpdateNewsApplicationRequest
        {
            Revision = 1,
            Application = new()
            {
                Byline = "Updated community correspondent", ProposedScope = "Local arts and events", Interests = "Community",
                WritingSample = "An original sample.", TermsAccepted = true,
            },
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/news/applications/me",
            updateApplication with { Application = updateApplication.Application with { Byline = new string('x', 301) } })).StatusCode);
        var amended = await client.PutAsJsonAsync("/api/news/applications/me", updateApplication);
        Assert.Equal(HttpStatusCode.OK, amended.StatusCode);
        var amendedApplication = (await amended.Content.ReadFromJsonAsync<NewsApplicationResponse>())!;
        Assert.Equal(2, amendedApplication.Revision);
        Assert.Equal(NewsApplicationStatus.Pending, amendedApplication.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync("/api/news/applications/me", updateApplication)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/news/workspace?status=0&mine=true")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/news/workspace?status=&mine=true")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/news/workspace?status=99")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/news/workspace?status=not-a-status")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/news", Draft() with { Path = "../bad" })).StatusCode);
        var created = await client.PostAsJsonAsync("/api/news", Draft());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.NotNull(created.Headers.Location);
        var response = (await created.Content.ReadFromJsonAsync<NewsStoryResponse>())!;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/news/{response.Story.NewsStoryID}/media/access")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/news/{response.Story.NewsStoryID}/gallery/video",
            new AddNewsGalleryVideoRequest
            {
                Url = "https://vimeo.com/123", EmbedURL = "http://player.vimeo.com/video/123",
                Provider = "vimeo", Revision = response.Story.Revision,
            })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/news/{response.Story.NewsStoryID}/media",
            new UpdateNewsMediaRequest { CoverPicID = -1, GalleryItems = Array.Empty<NewsGalleryItemRequest>(), Revision = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(created.Headers.Location)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/news/{response.Story.NewsStoryID}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/news/path/community-news")).StatusCode);
        var invalid = await client.PatchAsJsonAsync($"/api/news/{response.Story.NewsStoryID}/status", new { status = 99, revision = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/news?pageSize=101")).StatusCode);
        var json = await created.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"draft\"", json);
        Assert.DoesNotContain("email", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("proposedScope", json, StringComparison.OrdinalIgnoreCase);
        SignIn("news:create", "news:update", "news:publish");
        var submitted = await client.PatchAsJsonAsync($"/api/news/{response.Story.NewsStoryID}/status", new { status = "in-review", revision = 1 });
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var submissions = await client.GetAsync("/api/news/workspace?status=in-review&mine=true");
        Assert.Equal(HttpStatusCode.OK, submissions.StatusCode);
        var submissionList = (await submissions.Content.ReadFromJsonAsync<NewsListResponse>())!;
        Assert.Single(submissionList.Items);
        Assert.Equal(response.Story.NewsStoryID, submissionList.Items[0].NewsStoryID);
        Assert.Equal(NewsStatus.InReview, submissionList.Items[0].Status);
        var unfiltered = (await client.GetFromJsonAsync<NewsListResponse>("/api/news/workspace?mine=true"))!;
        Assert.Single(unfiltered.Items);
        var drafts = (await client.GetFromJsonAsync<NewsListResponse>("/api/news/workspace?status=0&mine=true"))!;
        Assert.Empty(drafts.Items);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/news/workspace?status=InReview&mine=true")).StatusCode);
        var published = await client.PatchAsJsonAsync($"/api/news/{response.Story.NewsStoryID}/status", new { status = "published", revision = 2 });
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/news/path/community-news")).StatusCode);
    }
}
