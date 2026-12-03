// <copyright file="EventDiscoveryController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers
{
    /// <summary>
    /// Public event discovery: a filterable list (one row per event, at its next date) and a calendar (one row per date).
    /// Only published events at public, unblocked venues are ever returned.
    /// </summary>
    [ApiController]
    [Route("api/event")]
    public class EventDiscoveryController : ControllerBase
    {
        public const int MaxPageSize = 50;
        public const int MaxCalendarDays = 62;
        public const int MaxCalendarRows = 500;
        private const int MaxCandidates = 1000;

        private readonly TAGDBContext _context;
        private readonly TimeProvider _time;

        public EventDiscoveryController(TAGDBContext context, TimeProvider? time = null)
        {
            _context = context;
            _time = time ?? TimeProvider.System;
        }

        public class DiscoveryDate
        {
            public DateTime StartUtc { get; set; }
            public DateTime EndUtc { get; set; }
            public DateTime StartTime { get; set; }
            public DateTime EndTime { get; set; }
            public int? OccurrenceID { get; set; }
        }

        /// <summary>The dates of an event: its live occurrences, or the event's own date when it has none.</summary>
        public static List<DiscoveryDate> DatesOf(Event e, IEnumerable<EventOccurrence> occurrences)
        {
            var list = occurrences
                .Where(o => o.Status == OccurrenceStatus.Scheduled)
                .Select(o =>
                {
                    var start = o.StartUtc ?? CheckInWindow.ToUtc(o.StartTime, e.TimeZoneId);
                    return new DiscoveryDate
                    {
                        StartUtc = start,
                        EndUtc = start + (o.EndTime - o.StartTime),
                        StartTime = o.StartTime,
                        EndTime = o.EndTime,
                        OccurrenceID = o.EventOccurrenceID,
                    };
                })
                .OrderBy(d => d.StartUtc)
                .ToList();

            if (list.Count == 0 && !occurrences.Any())
            {
                var start = CheckInWindow.ToUtc(e.StartTime, e.TimeZoneId);
                list.Add(new DiscoveryDate
                {
                    StartUtc = start,
                    EndUtc = start + (e.EndTime - e.StartTime),
                    StartTime = e.StartTime,
                    EndTime = e.EndTime,
                });
            }

            return list;
        }

        private async Task<(List<(Event E, List<DiscoveryDate> Dates, int? PriceFromCents)> Rows, int Total)> LoadAsync(
            string? q, int? categoryId, int? venueId, int? artistId, string? state, string? city, bool? free, decimal? minPrice, decimal? maxPrice,
            CancellationToken ct)
        {
            var query = _context.Events.AsNoTracking()
                .Where(e => e.StatusID == EventStatus.Published && e.Venue.IsPublished && !e.Venue.IsModerationBlocked);

            if (!string.IsNullOrWhiteSpace(q))
            {
                var needle = q.Trim().ToLower();
                query = query.Where(e => (e.Title != null && e.Title.ToLower().Contains(needle)) || e.Venue.Name.ToLower().Contains(needle));
            }

            if (categoryId.HasValue) query = query.Where(e => e.EventCategoryID == categoryId);
            if (venueId.HasValue) query = query.Where(e => e.VenueID == venueId);
            if (artistId.HasValue) query = query.Where(e => e.ArtistID == artistId);
            if (!string.IsNullOrWhiteSpace(state))
            {
                var s = state.Trim().ToLower();
                query = query.Where(e => e.Venue.Address != null && e.Venue.Address.State != null && e.Venue.Address.State.ToLower() == s);
            }

            if (!string.IsNullOrWhiteSpace(city))
            {
                var c = city.Trim().ToLower();
                query = query.Where(e => e.Venue.Address != null && e.Venue.Address.City != null && e.Venue.Address.City.ToLower() == c);
            }

            var events = await query
                .OrderBy(e => e.StartTime)
                .Take(MaxCandidates)
                .ToListAsync(ct);

            // Looked up separately so an event with no artist or category is never dropped by a join.
            var venueIds = events.Select(e => e.VenueID).Distinct().ToList();
            var venues = await _context.Venues.AsNoTracking().Where(v => venueIds.Contains(v.VenueID)).ToDictionaryAsync(v => v.VenueID, ct);
            var addressIds = venues.Values.Select(v => v.AddressID).Distinct().ToList();
            var addresses = await _context.Addresses.AsNoTracking().Where(a => addressIds.Contains(a.AddressID)).ToDictionaryAsync(a => a.AddressID, ct);
            var artistIds = events.Where(e => e.ArtistID != null).Select(e => e.ArtistID!.Value).Distinct().ToList();
            var artists = await _context.Artists.AsNoTracking().Where(a => artistIds.Contains(a.ArtistID)).ToDictionaryAsync(a => a.ArtistID, ct);
            var categories = await _context.Set<EventCategory>().AsNoTracking().ToDictionaryAsync(c => c.EventCategoryID, ct);
            foreach (var e in events)
            {
                if (venues.TryGetValue(e.VenueID, out var v))
                {
                    v.Address = addresses.GetValueOrDefault(v.AddressID);
                    e.Venue = v;
                }

                if (e.ArtistID != null) e.Artist = artists.GetValueOrDefault(e.ArtistID.Value);
                if (e.EventCategoryID != null) e.EventCategory = categories.GetValueOrDefault(e.EventCategoryID.Value);
            }

            var ids = events.Select(e => e.EventID).ToList();
            var occurrences = (await _context.EventOccurrences.AsNoTracking().Where(o => ids.Contains(o.EventID)).ToListAsync(ct))
                .GroupBy(o => o.EventID).ToDictionary(g => g.Key, g => g.ToList());
            var tiers = (await _context.EventTicketTypes.AsNoTracking()
                    .Where(t => ids.Contains(t.EventID) && t.Visibility == TicketVisibility.Public).ToListAsync(ct))
                .GroupBy(t => t.EventID).ToDictionary(g => g.Key, g => g.Min(t => t.PriceCents));

            var rows = new List<(Event, List<DiscoveryDate>, int?)>();
            foreach (var e in events)
            {
                int? priceFrom = tiers.TryGetValue(e.EventID, out var p) ? p : e.Cost > 0 ? (int)Math.Round(e.Cost * 100) : 0;
                if (free == true && priceFrom != 0) continue;
                if (free == false && priceFrom == 0) continue;
                if (minPrice.HasValue && priceFrom < (int)Math.Round(minPrice.Value * 100)) continue;
                if (maxPrice.HasValue && priceFrom > (int)Math.Round(maxPrice.Value * 100)) continue;
                rows.Add((e, DatesOf(e, occurrences.TryGetValue(e.EventID, out var os) ? os : new List<EventOccurrence>()), priceFrom));
            }

            return (rows, rows.Count);
        }

        private static object Shape(Event e, DiscoveryDate d, int? priceFrom, int dateCount) => new
        {
            eventID = e.EventID,
            title = e.Title,
            path = e.Path,
            categoryID = e.EventCategoryID,
            category = e.EventCategory?.Category,
            venueID = e.VenueID,
            venueName = e.Venue?.Name,
            city = e.Venue?.Address?.City,
            state = e.Venue?.Address?.State,
            artistID = e.ArtistID,
            artistName = e.Artist?.Title,
            coverPicID = e.CoverPicID,
            logoPicID = e.LogoPicID,
            startTime = d.StartTime,
            endTime = d.EndTime,
            startUtc = d.StartUtc,
            timeZoneId = e.TimeZoneId,
            occurrenceID = d.OccurrenceID,
            priceFromCents = priceFrom ?? 0,
            isFree = (priceFrom ?? 0) == 0,
            dateCount,
        };

        [HttpGet("discover")]
        public async Task<IActionResult> Discover(
            [FromQuery] string? q = null, [FromQuery] int? categoryId = null, [FromQuery] int? venueId = null, [FromQuery] int? artistId = null,
            [FromQuery] string? state = null, [FromQuery] string? city = null, [FromQuery] bool? free = null,
            [FromQuery] decimal? minPrice = null, [FromQuery] decimal? maxPrice = null,
            [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
            [FromQuery] int page = 1, [FromQuery] int pageSize = 12, CancellationToken cancellationToken = default)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
            var now = _time.GetUtcNow().UtcDateTime;
            var start = from?.ToUniversalTime() ?? now;
            var (rows, _) = await LoadAsync(q, categoryId, venueId, artistId, state, city, free, minPrice, maxPrice, cancellationToken);

            var items = new List<(Event E, DiscoveryDate Next, int? Price, int Count)>();
            foreach (var (e, dates, price) in rows)
            {
                var upcoming = dates.Where(d => d.EndUtc >= start && (to == null || d.StartUtc <= to.Value.ToUniversalTime())).ToList();
                if (upcoming.Count == 0) continue;
                items.Add((e, upcoming[0], price, upcoming.Count));
            }

            var ordered = items.OrderBy(i => i.Next.StartUtc).ThenBy(i => i.E.EventID).ToList();
            var pageItems = ordered.Skip((page - 1) * pageSize).Take(pageSize).Select(i => Shape(i.E, i.Next, i.Price, i.Count));
            return Ok(new { total = ordered.Count, page, pageSize, items = pageItems });
        }

        [HttpGet("calendar")]
        public async Task<IActionResult> Calendar(
            [FromQuery] DateTime from, [FromQuery] DateTime to,
            [FromQuery] string? q = null, [FromQuery] int? categoryId = null, [FromQuery] int? venueId = null, [FromQuery] int? artistId = null,
            [FromQuery] string? state = null, [FromQuery] string? city = null, [FromQuery] bool? free = null,
            CancellationToken cancellationToken = default)
        {
            var fromUtc = from.ToUniversalTime();
            var toUtc = to.ToUniversalTime();
            if (toUtc <= fromUtc) return BadRequest("The end of the range must be after its start.");
            if ((toUtc - fromUtc).TotalDays > MaxCalendarDays) return BadRequest($"The range can be at most {MaxCalendarDays} days.");

            var (rows, _) = await LoadAsync(q, categoryId, venueId, artistId, state, city, free, null, null, cancellationToken);
            var items = rows
                .SelectMany(r => r.Dates.Where(d => d.StartUtc >= fromUtc && d.StartUtc < toUtc).Select(d => (r.E, d, r.PriceFromCents, r.Dates.Count)))
                .OrderBy(i => i.d.StartUtc).ThenBy(i => i.E.EventID)
                .Take(MaxCalendarRows)
                .Select(i => Shape(i.E, i.d, i.PriceFromCents, i.Count));
            return Ok(new { items });
        }
    }
}
