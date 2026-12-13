// <copyright file="BusinessAccess.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Controllers
{
    using Microsoft.EntityFrameworkCore;
    using TAGWEBAPI.Data;
    using TAGWEBAPI.Services;

    /// <summary>
    /// What a user may do with a business. Staff, the person who created the business, and TAG members given the Administrator
    /// role can manage it. Ownership or employment never grants access by itself.
    /// </summary>
    public static class BusinessAccess
    {
        public static Task<bool> IsCreatorAsync(TAGDBContext context, int businessId, int userId)
        {
            return context.BusinessEntities
                .AsNoTracking()
                .AnyAsync(b => b.BusinessEntityID == businessId && b.CreatedByUserID == userId);
        }

        public static Task<bool> IsAdministratorAsync(TAGDBContext context, int businessId, int userId)
        {
            return context.BusinessPeople
                .AsNoTracking()
                .AnyAsync(p => p.BusinessEntityID == businessId && p.UserID == userId
                    && p.Roles.Any(r => r.RoleCode == BusinessPeopleValidator.AdministratorRole));
        }

        public static async Task<bool> CanManageAsync(TAGDBContext context, int businessId, int userId)
        {
            return await VenueAccess.IsStaffAsync(context, userId).ConfigureAwait(false)
                || await IsCreatorAsync(context, businessId, userId).ConfigureAwait(false)
                || await IsAdministratorAsync(context, businessId, userId).ConfigureAwait(false);
        }
    }
}
