// <copyright file="TicketCheckout.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Controllers
{
    using System.Security.Cryptography;
    using Microsoft.EntityFrameworkCore;
    using TAGWEBAPI.Data;
    using TAGWEBAPI.Models;

    public sealed record TicketOrderResult(Order Order, int TicketCount);

    /// <summary>
    /// Places the buyer's cart of tickets as an order and issues the tickets. For now only free tickets can be bought this
    /// way: a paid order needs a verified payment, which comes with the secure checkout story.
    /// </summary>
    public class TicketCheckout
    {
        private readonly TAGDBContext _context;
        private readonly TicketInventory _inventory;
        private readonly NotificationPinger? _pinger;

        public TicketCheckout(TAGDBContext context, NotificationPinger? pinger = null)
        {
            _context = context;
            _inventory = new TicketInventory(context);
            _pinger = pinger;
        }

        /// <summary>True when the cart has any ticket line.</summary>
        public static bool HasTickets(Cart cart) => cart.Items.Any(i => i.EventTicketTypeId.HasValue);

        public async Task<(TicketOrderResult? Result, TicketProblem? Problem)> PlaceAsync(int userId, DateTime now)
        {
            var cart = await _context.Carts.Include(c => c.Items).FirstOrDefaultAsync(c => c.UserId == userId).ConfigureAwait(false);
            if (cart == null || cart.Items.Count == 0)
            {
                return (null, new TicketProblem(400, "Cart is empty or not found."));
            }

            if (cart.Items.Any(i => i.ListingId.HasValue))
            {
                return (null, new TicketProblem(409, "Tickets have to be bought in a separate order from other items for now."));
            }

            var lines = cart.Items
                .GroupBy(i => (Type: i.EventTicketTypeId!.Value, i.OccurrenceId))
                .Select(g => new TicketLine(g.Key.Type, g.Key.OccurrenceId, g.Sum(i => i.Quantity)))
                .ToList();

            var contexts = new List<TicketLineContext>();
            foreach (var line in lines)
            {
                var (context, problem) = await TicketRules.CheckLineAsync(_context, line, now).ConfigureAwait(false);
                if (problem != null)
                {
                    return (null, problem);
                }

                contexts.Add(context!);
            }

            if (contexts.Any(c => c.Type.PriceCents > 0))
            {
                return (null, new TicketProblem(409, "Paid tickets can't be bought yet. Free tickets only for now."));
            }

            var buyer = await _context.NextAuthUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId).ConfigureAwait(false);
            var lockIds = await _inventory.EventIdsToLockAsync(userId, contexts).ConfigureAwait(false);

            var placed = await _inventory.RunLockedAsync(lockIds, async () =>
            {
                var sold = await _inventory.SellAsync(userId, contexts, lockIds, now).ConfigureAwait(false);
                if (sold != null)
                {
                    _context.ChangeTracker.Clear();
                    return ((TicketOrderResult?)null, sold);
                }

                var order = new Order
                {
                    UserId = userId,
                    OrderNumber = $"TAG-{Guid.NewGuid():N}"[..10].ToUpperInvariant(),
                    TotalCents = 0,
                    Status = "Completed",
                    CreatedAt = now,
                };
                var itemByContext = new Dictionary<TicketLineContext, OrderItem>();
                foreach (var line in contexts)
                {
                    var item = new OrderItem
                    {
                        EventTicketTypeId = line.Type.EventTicketTypeID,
                        OccurrenceId = line.Occurrence?.EventOccurrenceID,
                        Quantity = line.Line.Quantity,
                        UnitPriceCents = line.Type.PriceCents,
                    };
                    order.Items.Add(item);
                    itemByContext[line] = item;
                }

                _context.Orders.Add(order);
                await _context.SaveChangesAsync().ConfigureAwait(false);

                var ticketCount = 0;
                foreach (var line in contexts)
                {
                    var item = itemByContext[line];
                    for (var i = 0; i < line.Line.Quantity; i++)
                    {
                        var code = NewTicketCode();
                        _context.EventTickets.Add(new EventTicket
                        {
                            EventID = line.Event.EventID,
                            OccurrenceID = line.Occurrence?.EventOccurrenceID,
                            EventTicketTypeID = line.Type.EventTicketTypeID,
                            OwnerUserID = userId,
                            AttendeeName = buyer?.Name is { Length: > 0 } name ? name[..Math.Min(name.Length, 200)] : null,
                            TicketCode = code,
                            TicketIdentifier = TicketIdentity.Build(line.Occurrence?.StartTime ?? line.Event.StartTime, line.Event.Path, code),
                            UnitPriceCents = line.Type.PriceCents,
                            OrderItemID = item.Id,
                            CreatedAt = now,
                        });
                        ticketCount++;
                    }

                    var gross = line.Type.PriceCents * line.Line.Quantity;
                    _context.EventTicketTransactions.Add(new EventTicketTransaction
                    {
                        OrderID = order.Id,
                        OrderItemID = item.Id,
                        EventID = line.Event.EventID,
                        OccurrenceID = line.Occurrence?.EventOccurrenceID,
                        EventTicketTypeID = line.Type.EventTicketTypeID,
                        Quantity = line.Line.Quantity,
                        GrossCents = gross,
                        PlatformFeeCents = TicketPricing.PlatformFeeCents(gross),
                        NetCents = TicketPricing.NetCents(gross),
                        OwnerType = line.Event.ArtistID.HasValue ? "Artist" : "Venue",
                        OwnerID = line.Event.ArtistID ?? line.Event.VenueID,
                        CreatedAt = now,
                    });
                }

                _context.CartItems.RemoveRange(cart.Items);
                cart.UpdatedAt = now;
                await _context.SaveChangesAsync().ConfigureAwait(false);
                return ((TicketOrderResult?)new TicketOrderResult(order, ticketCount), (TicketProblem?)null);
            }).ConfigureAwait(false);

            // Tell the buyer once the order is safely saved. A failure here never undoes the purchase.
            if (placed.Item1 != null)
            {
                await NotifyPurchasedAsync(userId, placed.Item1.Order).ConfigureAwait(false);
            }

            return placed;
        }

        private async Task NotifyPurchasedAsync(int userId, Order order)
        {
            try
            {
                var itemIds = order.Items.Select(i => i.Id).ToList();
                var tickets = await _context.EventTickets.AsNoTracking()
                    .Where(t => t.OrderItemID != null && itemIds.Contains(t.OrderItemID.Value))
                    .Select(t => new { t.EventTicketID, t.EventID, t.OccurrenceID })
                    .ToListAsync().ConfigureAwait(false);
                var notifier = new EventNotifier(_context, _pinger);
                foreach (var group in tickets.GroupBy(t => (t.EventID, t.OccurrenceID)))
                {
                    await notifier.PurchasedAsync(userId, order.Id, group.Key.EventID, group.Key.OccurrenceID, group.Select(t => t.EventTicketID).OrderBy(i => i).ToList()).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // The tickets are issued; the notification is a courtesy.
            }
        }

        // 128 random bits as hex: unique and not guessable.
        private static string NewTicketCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }
}
