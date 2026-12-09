// <copyright file="BusinessAccess.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Controllers
{
    using Microsoft.EntityFrameworkCore;
    using TAGWEBAPI.Data;

    /// <summary>
    /// What a user may do with a business. Staff and the person who created the business can manage it. Ownership or
    /// employment never grants access by itself; administrator roles will be added with the people stories.
    /// </summary>
    public static class BusinessAccess
    {
        public static Task<bool> IsCreatorAsync(TAGDBContext context, int businessId, int userId)
        {
            return context.BusinessEntities
                .AsNoTracking()
                .AnyAsync(b => b.BusinessEntityID == businessId && b.CreatedByUserID == userId);
        }

        public static async Task<bool> CanManageAsync(TAGDBContext context, int businessId, int userId)
        {
            return await VenueAccess.IsStaffAsync(context, userId).ConfigureAwait(false)
                || await IsCreatorAsync(context, businessId, userId).ConfigureAwait(false);
        }
    }
}
