// <copyright file="UserPrivacyController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Controllers
{
    using Microsoft.AspNetCore.Authorization;
    using Microsoft.AspNetCore.Mvc;
    using Microsoft.EntityFrameworkCore;
    using TAGWEBAPI.Data;
    using TAGWEBAPI.Models;

    /// <summary>
    /// Privacy settings of users. Everything needs sign-in and the caller always comes from the token: a user id in the request is never
    /// trusted. A user's settings are for that user, admins, moderators and active staff; others get 403.
    /// </summary>
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class UserPrivacyController : ControllerBase
    {
        private readonly TAGDBContext context;

        public UserPrivacyController(TAGDBContext context)
        {
            this.context = context;
        }

        [HttpGet]
        public async Task<ActionResult<IEnumerable<UserPrivacy>>> GetUserPrivacies()
        {
            var callerId = VenueAccess.GetUserId(this.User);
            if (callerId == null)
            {
                return this.Unauthorized();
            }

            if (!await ModeratorAccess.CanAdministerAsync(this.context, this.User, callerId.Value).ConfigureAwait(false))
            {
                return this.Forbid();
            }

            return await this.context.Set<UserPrivacy>().ToListAsync().ConfigureAwait(false);
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<UserPrivacy>> GetUserPrivacy(int id)
        {
            var viewerId = VenueAccess.GetUserId(this.User);
            if (viewerId == null)
            {
                return this.Unauthorized();
            }

            var userPrivacy = await this.context.Set<UserPrivacy>().FindAsync(id).ConfigureAwait(false);

            if (userPrivacy == null)
            {
                return this.NotFound();
            }

            if (!await ModeratorAccess.CanAccessUserDataAsync(this.context, this.User, viewerId.Value, userPrivacy.UserID).ConfigureAwait(false))
            {
                return this.Forbid();
            }

            return userPrivacy;
        }

        [HttpGet("by-user/{userId}")]
        public async Task<ActionResult<UserPrivacy>> GetUserPrivacyByUserId(int userId)
        {
            var viewerId = VenueAccess.GetUserId(this.User);
            if (viewerId == null)
            {
                return this.Unauthorized();
            }

            if (!await ModeratorAccess.CanAccessUserDataAsync(this.context, this.User, viewerId.Value, userId).ConfigureAwait(false))
            {
                return this.Forbid();
            }

            var userPrivacy = await this.context.Set<UserPrivacy>()
                .FirstOrDefaultAsync(row => row.UserID == userId)
                .ConfigureAwait(false);

            if (userPrivacy == null)
            {
                return this.NotFound();
            }

            return userPrivacy;
        }

        [HttpPost]
        public async Task<ActionResult<UserPrivacy>> PostUserPrivacy(UserPrivacy userPrivacy)
        {
            ArgumentNullException.ThrowIfNull(userPrivacy);

            var viewerId = VenueAccess.GetUserId(this.User);
            if (viewerId == null)
            {
                return this.Unauthorized();
            }

            if (!await ModeratorAccess.CanAccessUserDataAsync(this.context, this.User, viewerId.Value, userPrivacy.UserID).ConfigureAwait(false))
            {
                return this.Forbid();
            }

            this.context.Set<UserPrivacy>().Add(userPrivacy);
            await this.context.SaveChangesAsync().ConfigureAwait(false);

            return this.CreatedAtAction(nameof(this.GetUserPrivacy), new { id = userPrivacy.UserPrivacyID }, userPrivacy);
        }

        [HttpPut("{id}")]
        public async Task<IActionResult> PutUserPrivacy(int id, UserPrivacy userPrivacy)
        {
            ArgumentNullException.ThrowIfNull(userPrivacy);

            var viewerId = VenueAccess.GetUserId(this.User);
            if (viewerId == null)
            {
                return this.Unauthorized();
            }

            if (id != userPrivacy.UserPrivacyID)
            {
                return this.BadRequest();
            }

            var existing = await this.context.Set<UserPrivacy>()
                .AsNoTracking()
                .FirstOrDefaultAsync(row => row.UserPrivacyID == id)
                .ConfigureAwait(false);
            if (existing == null)
            {
                return this.NotFound();
            }

            if (userPrivacy.UserID != existing.UserID)
            {
                return this.BadRequest("UserID cannot be changed.");
            }

            if (!await ModeratorAccess.CanAccessUserDataAsync(this.context, this.User, viewerId.Value, existing.UserID).ConfigureAwait(false))
            {
                return this.Forbid();
            }

            this.context.Entry(userPrivacy).State = EntityState.Modified;

            try
            {
                await this.context.SaveChangesAsync().ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                if (!this.UserPrivacyExists(id))
                {
                    return this.NotFound();
                }
                else
                {
                    throw;
                }
            }

            return this.NoContent();
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteUserPrivacy(int id)
        {
            var viewerId = VenueAccess.GetUserId(this.User);
            if (viewerId == null)
            {
                return this.Unauthorized();
            }

            var userPrivacy = await this.context.Set<UserPrivacy>().FindAsync(id).ConfigureAwait(false);
            if (userPrivacy == null)
            {
                return this.NotFound();
            }

            if (!await ModeratorAccess.CanAccessUserDataAsync(this.context, this.User, viewerId.Value, userPrivacy.UserID).ConfigureAwait(false))
            {
                return this.Forbid();
            }

            this.context.Set<UserPrivacy>().Remove(userPrivacy);
            await this.context.SaveChangesAsync().ConfigureAwait(false);

            return this.NoContent();
        }

        private bool UserPrivacyExists(int id)
        {
            return this.context.Set<UserPrivacy>().Any(e => e.UserPrivacyID == id);
        }
    }
}
