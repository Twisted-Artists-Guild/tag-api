// <copyright file="news-controller.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.DTOs;
using TAGWEBAPI.Models;
using TAGWEBAPI.Services;

namespace TAGWEBAPI.Controllers;

[ApiController]
[Authorize]
[Route("api/news")]
public class NewsController(INewsService service, ILogger<NewsController> logger) : ControllerBase
{
    /// <summary>Lists only published and archived stories, newest ID first.</summary>
    [HttpGet, AllowAnonymous]
    [ProducesResponseType<NewsListResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<NewsListResponse>> List(
        [FromQuery, Range(1, int.MaxValue)] int? cursor,
        [FromQuery, Range(1, 100)] int pageSize = 20,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(() => service.ListAsync(cursor, pageSize, cancellationToken));

    /// <summary>Gets a public story; drafts, in-review and removed stories return 404.</summary>
    [HttpGet("{id:int:min(1)}"), AllowAnonymous]
    [ProducesResponseType<NewsStoryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<NewsStoryResponse>> Get(int id, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.GetAsync(id, null, cancellationToken));

    /// <summary>Gets a public story by its immutable URL path.</summary>
    [HttpGet("path/{path}"), AllowAnonymous]
    [ProducesResponseType<NewsStoryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<NewsStoryResponse>> GetByPath(string path, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.GetAsync(null, path, cancellationToken));

    /// <summary>Lists own submissions for writers, or the review workspace for editors/publishers.</summary>
    [HttpGet("workspace")]
    public async Task<ActionResult<NewsListResponse>> Workspace(
        [FromQuery, Range(1, int.MaxValue)] int? cursor,
        [FromQuery, Range(1, 100)] int pageSize = 20,
        [FromQuery] string? status = null,
        [FromQuery] bool mine = false,
        CancellationToken cancellationToken = default)
    {
        NewsStatus? filter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            var name = status.Equals("in-review", StringComparison.OrdinalIgnoreCase) ? nameof(NewsStatus.InReview) : status;
            if (!Enum.TryParse<NewsStatus>(name, true, out var parsed) || !Enum.IsDefined(parsed))
            {
                ModelState.AddModelError(nameof(status), "Choose a valid news status.");
                return ValidationProblem(ModelState);
            }
            filter = parsed;
        }
        return await ExecuteAsync(() => service.ListWorkspaceAsync(User, cursor, pageSize, filter, cancellationToken, mine));
    }

    /// <summary>Gets effective permissions and linked author/editor identities.</summary>
    [HttpGet("access")]
    [ProducesResponseType<NewsAccessResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<NewsAccessResponse>> Access(CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.AccessAsync(User, cancellationToken));

    /// <summary>Lists media owned by the account, linked artists or an accessible story's author.</summary>
    [HttpGet("media")]
    [ProducesResponseType<NewsMediaListResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<NewsMediaListResponse>> Media(
        [FromQuery] string type,
        [FromQuery, Range(1, int.MaxValue)] int? storyId,
        [FromQuery, Range(1, int.MaxValue)] int? cursor,
        [FromQuery, Range(1, 100)] int pageSize = 50,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(() => service.MediaAsync(User, type, storyId, cursor, pageSize, cancellationToken));

    /// <summary>Checks whether the current account may upload, archive or delete this story's blob media.</summary>
    [HttpGet("{id:int:min(1)}/media/access")]
    [ProducesResponseType<NewsMediaAccessResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<NewsMediaAccessResponse>> MediaAccess(int id, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.MediaAccessAsync(User, id, cancellationToken));

    /// <summary>Adds a supported embedded video through the existing gallery manager.</summary>
    [HttpPost("{id:int:min(1)}/gallery/video")]
    [ProducesResponseType<NewsStoryResponse>(StatusCodes.Status201Created)]
    public async Task<ActionResult<NewsStoryResponse>> AddGalleryVideo(int id, AddNewsGalleryVideoRequest request, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.AddGalleryVideoAsync(User, id, request, cancellationToken),
            response => CreatedAtAction(nameof(WorkspaceStory), new { id }, response));

    /// <summary>Gets the authenticated account's author application.</summary>
    [HttpGet("applications/me")]
    [ProducesResponseType<NewsMyApplicationResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<NewsMyApplicationResponse>> MyApplication(CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.MyApplicationAsync(User, cancellationToken));

    /// <summary>Resubmits the account's application edits for review without replacing its current approval.</summary>
    [HttpPut("applications/me")]
    [ProducesResponseType<NewsApplicationResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<NewsApplicationResponse>> UpdateApplication(UpdateNewsApplicationRequest request, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.UpdateApplicationAsync(User, request, cancellationToken));

    /// <summary>Submits or resubmits an author application for the authenticated account.</summary>
    [HttpPost("applications")]
    [ProducesResponseType<NewsApplicationResponse>(StatusCodes.Status201Created)]
    public async Task<ActionResult<NewsApplicationResponse>> Apply(SubmitNewsApplicationRequest request, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.SubmitApplicationAsync(User, request, cancellationToken),
            response => CreatedAtAction(nameof(MyApplication), response));

    /// <summary>Lists pending author applications for editors and administrators.</summary>
    [HttpGet("applications")]
    [ProducesResponseType<NewsApplicationListResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<NewsApplicationListResponse>> Applications(
        [FromQuery, Range(1, int.MaxValue)] int? cursor,
        [FromQuery, Range(1, 100)] int pageSize = 20,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(() => service.ListApplicationsAsync(User, cursor, pageSize, cancellationToken));

    /// <summary>Approves or declines pending applications; administrators may review their own.</summary>
    [HttpPatch("applications/{userId:int:min(1)}")]
    [ProducesResponseType<NewsApplicationResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<NewsApplicationResponse>> ReviewApplication(int userId, ReviewNewsApplicationRequest request, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.ReviewApplicationAsync(User, userId, request, cancellationToken));

    /// <summary>Gets a workspace story after checking contributor/editor access.</summary>
    [HttpGet("workspace/{id:int:min(1)}")]
    public async Task<ActionResult<NewsStoryResponse>> WorkspaceStory(int id, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.GetWorkspaceAsync(User, id, cancellationToken));

    /// <summary>Creates an attributed draft with news:create permission.</summary>
    [HttpPost]
    [ProducesResponseType<NewsStoryResponse>(StatusCodes.Status201Created)]
    public async Task<ActionResult<NewsStoryResponse>> Create(CreateNewsRequest request, CancellationToken cancellationToken)
    {
        return await ExecuteAsync(() => service.CreateAsync(User, request, cancellationToken),
            response => CreatedAtAction(nameof(WorkspaceStory), new { id = response.Story.NewsStoryID }, response));
    }

    /// <summary>Edits own drafts or performs permission-gated editorial changes in review.</summary>
    [HttpPut("{id:int:min(1)}")]
    public async Task<ActionResult<NewsStoryResponse>> Update(int id, UpdateNewsRequest request, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.UpdateAsync(User, id, request, cancellationToken));

    /// <summary>Corrects a published or archived article with news:update permission.</summary>
    [HttpPut("{id:int:min(1)}/revision")]
    [ProducesResponseType<NewsStoryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<NewsStoryResponse>> Revise(int id, UpdateNewsRequest request, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.ReviseAsync(User, id, request, cancellationToken));

    /// <summary>Replaces cover, profile and ordered gallery media under the same editing permissions.</summary>
    [HttpPut("{id:int:min(1)}/media")]
    public async Task<ActionResult<NewsStoryResponse>> UpdateMedia(int id, UpdateNewsMediaRequest request, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.UpdateMediaAsync(User, id, request, cancellationToken));

    /// <summary>Submits, returns, publishes, archives or soft-removes a story.</summary>
    [HttpPatch("{id:int:min(1)}/status")]
    public async Task<ActionResult<NewsStoryResponse>> ChangeStatus(int id, ChangeNewsStatusRequest request, CancellationToken cancellationToken) =>
        await ExecuteAsync(() => service.ChangeStatusAsync(User, id, request, cancellationToken));

    private async Task<ActionResult<T>> ExecuteAsync<T>(Func<Task<T>> operation, Func<T, ActionResult<T>>? success = null)
    {
        try
        {
            var response = await operation();
            return success == null ? Ok(response) : success(response);
        }
        catch (NewsRequestException exception)
        {
            logger.LogWarning("News request rejected: {Status} {Reason}", exception.StatusCode, exception.Message);
            return Problem(statusCode: exception.StatusCode, title: exception.Message);
        }
        catch (DbUpdateException exception)
        {
            logger.LogError(exception, "Failed to save news changes.");
            return Problem(statusCode: 500, title: "Unable to save news changes.");
        }
    }
}
