// <copyright file="article-feed-tests.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using TAGWEBAPI.Controllers;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using TAGWEBAPI.Services;
using Xunit;

namespace tagApiUnitTests;

public class ArticleFeedTests
{
    private static ClaimsPrincipal Actor(int id, params string[] permissions) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id.ToString()) }
            .Concat(permissions.Select(permission => new Claim("permissions", permission))), "Test"));

    private sealed class Fixture
    {
        public string DatabaseName { get; } = Guid.NewGuid().ToString();
        public DbContextOptions<TAGDBContext> Options => new DbContextOptionsBuilder<TAGDBContext>()
            .UseInMemoryDatabase(DatabaseName).Options;

        public async Task SeedAsync()
        {
            await using var context = new TAGDBContext(Options);
            context.Users.AddRange(
                new User { UserID = 7, Username = "writer", EmailOne = "writer@example.test" },
                new User { UserID = 8, Username = "editor", EmailOne = "editor@example.test" },
                new User { UserID = 9, Username = "stranger", EmailOne = "stranger@example.test" });
            context.Pictures.Add(new Picture { PictureID = 10, URL = "https://example.test/cover.jpg", AltText = "Cover" });
            context.NewsStories.Add(new NewsStory
            {
                NewsStoryID = 101, Title = "Saved news", Byline = "News summary", Body = "<p>Body</p>",
                Path = "saved-news", CreatedByUserID = 7, Status = NewsStatus.Published, CoverPicID = 10,
                PublishedAt = DateTimeOffset.UtcNow,
                Contributors = new List<Linker_NewsToContributor>
                {
                    new() { Role = "author", EntityType = LinkedEntityTypes.User, EntityID = 7, UserID = 7 },
                },
            });
            context.Blogs.Add(new Blog
            {
                BlogID = 201, UserID = 7, Title = "Saved blog", Body = "<p>Body</p>", Byline = "Blog summary",
                Path = "saved-blog", StatusID = BlogStatus.Published, CoverPicID = 10,
                Modified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            await context.SaveChangesAsync();
        }

        public FeedController Feed(TAGDBContext context, ClaimsPrincipal? user = null) =>
            new(context, new NewsService(context), NullLogger<FeedController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user ?? Actor(7, "news:create") } },
            };
    }

    private static ShareArticleRequest Share(string type) => new()
    {
        EntityType = type, EntityID = type == "News" ? 101 : 201, Body = "Read my article.",
    };

    [Theory]
    [InlineData("News", 7)]
    [InlineData("News", 8)]
    [InlineData("Blog", 7)]
    [InlineData("Blog", 8)]
    public async Task AuthorsAndEditors_ShareToTheirOwnFeed_AndMayPostAgain(string type, int userId)
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        await using var context = new TAGDBContext(fixture.Options);
        var actor = userId == 7 ? Actor(7, "news:create") : Actor(8, "news:update", "blog:update");
        var controller = fixture.Feed(context, actor);
        for (var index = 0; index < 2; index++)
        {
            var result = await controller.ShareArticle(Share(type), default);
            var response = Assert.IsType<FeedPostSummaryDTO>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
            Assert.Equal(userId, response.AuthorUserID);
            Assert.Equal("Read my article.", response.Body);
            Assert.Equal($"Share{type}", response.PostType);
            Assert.Contains("cover.jpg", JsonSerializer.Serialize(response.SharedEntityPreview));
        }
        Assert.Equal(2, await context.Set<FeedPost>().CountAsync());
        Assert.Equal("Saved news", (await context.NewsStories.SingleAsync()).Title);
        Assert.Equal("Saved blog", (await context.Blogs.SingleAsync()).Title);
    }

    [Theory]
    [InlineData("News")]
    [InlineData("Blog")]
    public async Task Shares_ResolveCurrentDatabaseContent_AndHideWithdrawnCards(string type)
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        await using var context = new TAGDBContext(fixture.Options);
        var controller = fixture.Feed(context);
        await controller.ShareArticle(Share(type), default);
        var post = await context.Set<FeedPost>().SingleAsync();
        var news = await context.NewsStories.SingleAsync();
        var blog = await context.Blogs.SingleAsync();
        if (type == "News") news.Title = "Latest saved title";
        else blog.Title = "Latest saved title";
        await context.SaveChangesAsync();
        var current = await controller.GetById(post.FeedPostID);
        Assert.Contains("Latest saved title", JsonSerializer.Serialize(current.Value!.SharedEntityPreview));
        if (type == "News") news.Status = NewsStatus.Removed;
        else blog.StatusID = BlogStatus.Archived;
        await context.SaveChangesAsync();
        var hidden = JsonSerializer.Serialize((await controller.GetById(post.FeedPostID)).Value);
        Assert.Contains("no longer available", hidden);
        Assert.DoesNotContain("cover.jpg", hidden);
        Assert.DoesNotContain("Latest saved title", hidden);
        Assert.DoesNotContain("saved-news", hidden);
        Assert.DoesNotContain("saved-blog", hidden);
        var unavailable = (await controller.ShareArticle(Share(type), default)).Result;
        Assert.Equal(404, (unavailable as ObjectResult)?.StatusCode ?? (unavailable is NotFoundResult ? 404 : 0));
    }

    [Theory]
    [InlineData("News")]
    [InlineData("Blog")]
    public async Task Sharing_RejectsStrangersAndDrafts(string type)
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        await using var context = new TAGDBContext(fixture.Options);
        var stranger = await fixture.Feed(context, Actor(9, "news:create")).ShareArticle(Share(type), default);
        Assert.Equal(403, (stranger.Result as ObjectResult)?.StatusCode ?? (stranger.Result is ForbidResult ? 403 : 0));
        if (type == "News") (await context.NewsStories.SingleAsync()).Status = NewsStatus.Draft;
        else (await context.Blogs.SingleAsync()).StatusID = BlogStatus.Draft;
        await context.SaveChangesAsync();
        var result = await fixture.Feed(context).ShareArticle(Share(type), default);
        Assert.Equal(404, (result.Result as ObjectResult)?.StatusCode ?? (result.Result is NotFoundResult ? 404 : 0));
        Assert.Empty(await context.Set<FeedPost>().ToListAsync());
    }

    [Fact]
    public async Task ArticleSavesAndPublication_DoNotAutomaticallyCreateFeedPosts()
    {
        var fixture = new Fixture();
        await fixture.SeedAsync();
        await using var context = new TAGDBContext(fixture.Options);
        var news = await context.NewsStories.SingleAsync();
        news.Status = NewsStatus.InReview;
        news.PublishedAt = null;
        await context.SaveChangesAsync();
        var service = new NewsService(context);
        var editor = Actor(8, "news:update", "news:publish");
        await service.ChangeStatusAsync(editor, 101, new() { Status = NewsStatus.Published, Revision = 1 }, default);
        await service.ReviseAsync(editor, 101, new()
        {
            Title = "Corrected", Byline = "Summary", Body = "<p>Changed</p>", Revision = 2,
        }, default);
        var controller = new BlogController(context, NullLogger<BlogController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Actor(7) } },
        };
        Assert.IsType<NoContentResult>(await controller.PutBlog(201, new()
        {
            BlogID = 201, Title = "Revised", Body = "<p>Changed</p>", Byline = "Summary", Path = "saved-blog",
            Modified = (await context.Blogs.SingleAsync()).Modified, StatusID = BlogStatus.Published,
        }));
        Assert.Empty(await context.Set<FeedPost>().ToListAsync());
    }

    [Fact]
    public async Task HttpSharing_AuthenticatesValidatesAndIgnoresSpoofedFeedIdentity()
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
                services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuerSigningKey = true, IssuerSigningKey = key,
                        ValidateIssuer = false, ValidateAudience = false,
                    });
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            })).StartAsync();
        using var client = host.GetTestClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/feed/articles", Share("News"))).StatusCode);
        var token = new JwtSecurityToken(claims: new[] { new Claim("sub", "8"), new Claim("permissions", "news:update") },
            expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        foreach (var invalid in new[]
        {
            Share("News") with { Body = " " }, Share("News") with { Body = new string('x', 5001) },
            Share("News") with { EntityID = 0 }, Share("News") with { EntityType = "Other" },
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/feed/articles", invalid)).StatusCode);
        var result = await client.PostAsJsonAsync("/api/feed/articles?authorUserId=7",
            new { entityType = "News", entityID = 101, body = "From the editor.", authorUserID = 7 });
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        var post = await result.Content.ReadFromJsonAsync<FeedPostSummaryDTO>();
        Assert.Equal(8, post!.AuthorUserID);
        Assert.NotNull(result.Headers.Location);
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(result.Headers.Location)).StatusCode);
    }
}
