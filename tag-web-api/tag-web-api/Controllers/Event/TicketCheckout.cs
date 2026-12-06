// <copyright file="TicketCheckout.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Controllers
{
    using System.Security.Cryptography;
    using Microsoft.EntityFrameworkCore;
    using TAGWEBAPI.Data;
    using TAGWEBAPI.Integrations.ModernTreasury;
    using TAGWEBAPI.Integrations.Payments;
    using TAGWEBAPI.Models;

    public sealed record TicketOrderResult(Order Order, int TicketCount);

    /// <summary>
    /// Places the buyer's cart of tickets as an order and issues the tickets. A free order needs nothing more. A paid order is
    /// only placed against a payment the server started itself and has verified with the payment provider (paid, the right
    /// amount, the right buyer, never used before); the price always comes from the database.
    /// </summary>
    public class TicketCheckout
    {
        private readonly TAGDBContext _context;
        private readonly TicketInventory _inventory;
        private readonly NotificationPinger? _pinger;
        private readonly IPaymentGateway? _gateway;
        private readonly IModernTreasuryLedgerService? _ledger;

        public TicketCheckout(TAGDBContext context, NotificationPinger? pinger = null, IPaymentGateway? gateway = null, IModernTreasuryLedgerService? ledger = null)
        {
            _context = context;
            _inventory = new TicketInventory(context);
            _pinger = pinger;
            _gateway = gateway;
            _ledger = ledger;
        }

        /// <summary>True when the cart has any ticket line.</summary>
        public static bool HasTickets(Cart cart) => cart.Items.Any(i => i.EventTicketTypeId.HasValue);

        /// <summary>What the cart costs, worked out from the database's prices.</summary>
        public static int TotalCents(IEnumerable<TicketLineContext> lines) => lines.Sum(l => l.Type.PriceCents * l.Line.Quantity);

        public async Task<(TicketOrderResult? Result, TicketProblem? Problem)> PlaceAsync(int userId, DateTime now, string? paymentIntentId = null, CancellationToken cancellationToken = default)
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

            var totalCents = TotalCents(contexts);
            TicketPayment? payment = null;
            GatewayIntent? intent = null;
            if (totalCents > 0)
            {
                (payment, intent, var paymentProblem) = await VerifyPaymentAsync(userId, paymentIntentId, totalCents, cancellationToken).ConfigureAwait(false);
                if (paymentProblem != null)
                {
                    return (null, paymentProblem);
                }
            }

            var buyer = await _context.NextAuthUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId).ConfigureAwait(false);
            var lockIds = await _inventory.EventIdsToLockAsync(userId, contexts).ConfigureAwait(false);

            var placed = await _inventory.RunLockedAsync(lockIds, async () =>
            {
                // Checked again inside the lock, so the same payment can't be turned into two orders by two requests at once.
                if (payment != null)
                {
                    await _context.Entry(payment).ReloadAsync().ConfigureAwait(false);
                    if (payment.Status != TicketPaymentStatus.Created)
                    {
                        return ((TicketOrderResult?)null, (TicketProblem?)new TicketProblem(409, "This payment has already been used."));
                    }
                }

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
                    TotalCents = totalCents,
                    StripePaymentIntentId = payment?.PaymentIntentID,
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
                var grosses = contexts.Select(c => c.Type.PriceCents * c.Line.Quantity).ToList();
                var processorShares = TicketPricing.AllocateProcessorFee(intent?.ProcessorFeeCents ?? 0, grosses);
                for (var lineIndex = 0; lineIndex < contexts.Count; lineIndex++)
                {
                    var line = contexts[lineIndex];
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
                        ProcessorFeeCents = processorShares[lineIndex],
                        NetCents = TicketPricing.NetCents(gross, processorShares[lineIndex]),
                        OwnerType = line.Event.ArtistID.HasValue ? "Artist" : "Venue",
                        OwnerID = line.Event.ArtistID ?? line.Event.VenueID,
                        CreatedAt = now,
                    });
                }

                _context.CartItems.RemoveRange(cart.Items);
                cart.UpdatedAt = now;
                if (payment != null)
                {
                    payment.Status = TicketPaymentStatus.Fulfilled;
                    payment.OrderID = order.Id;
                    payment.FulfilledAt = now;
                    payment.LedgerStatus = LedgerPostStatus.Pending;
                }

                await _context.SaveChangesAsync().ConfigureAwait(false);
                return ((TicketOrderResult?)new TicketOrderResult(order, ticketCount), (TicketProblem?)null);
            }).ConfigureAwait(false);

            // The seats went before the money was used: give the buyer's money back rather than keep it for nothing.
            if (placed.Item1 == null && payment != null && placed.Item2 != null && placed.Item2.Status == 409 && !placed.Item2.Message.Contains("already been used", StringComparison.Ordinal))
            {
                return (null, await RefundUnfulfilledAsync(payment.TicketPaymentID, placed.Item2, cancellationToken).ConfigureAwait(false));
            }

            // Tell the buyer once the order is safely saved. A failure here never undoes the purchase.
            if (placed.Item1 != null)
            {
                await NotifyPurchasedAsync(userId, placed.Item1.Order).ConfigureAwait(false);
                if (payment != null)
                {
                    await PostLedgerAsync(payment.TicketPaymentID, cancellationToken).ConfigureAwait(false);
                }
            }

            return placed;
        }

        private async Task<(TicketPayment? Payment, GatewayIntent? Intent, TicketProblem? Problem)> VerifyPaymentAsync(int userId, string? paymentIntentId, int totalCents, CancellationToken cancellationToken)
        {
            var id = paymentIntentId?.Trim() ?? string.Empty;
            if (id.Length == 0 || id.Length > 100)
            {
                return (null, null, new TicketProblem(402, "These tickets need to be paid for."));
            }

            if (_gateway == null || !_gateway.IsConfigured)
            {
                return (null, null, new TicketProblem(503, "Payments are not set up on the server yet."));
            }

            var payment = await _context.TicketPayments.FirstOrDefaultAsync(p => p.PaymentIntentID == id, cancellationToken).ConfigureAwait(false);
            if (payment == null || payment.UserID != userId)
            {
                return (null, null, new TicketProblem(404, "We don't recognise that payment."));
            }

            if (payment.Status != TicketPaymentStatus.Created)
            {
                return (null, null, new TicketProblem(409, "This payment has already been used."));
            }

            GatewayIntent? intent;
            try
            {
                intent = await _gateway.GetIntentAsync(id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return (null, null, new TicketProblem(502, "We couldn't check your payment just now. Try again in a moment."));
            }

            if (intent == null || !intent.Succeeded)
            {
                return (null, null, new TicketProblem(402, "Your payment has not gone through."));
            }

            if (intent.AmountCents != payment.AmountCents || !string.Equals(intent.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase) || intent.UserId != userId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                return (null, null, new TicketProblem(409, "That payment doesn't match this order."));
            }

            // The cart changed after the payment was started, so what was paid is not what is being bought.
            if (payment.AmountCents != totalCents)
            {
                return (null, null, await RefundUnfulfilledAsync(payment.TicketPaymentID, new TicketProblem(409, "Your cart changed after you paid."), cancellationToken).ConfigureAwait(false));
            }

            return (payment, intent, null);
        }

        // Refunds a payment that could not be turned into tickets, and says so in the message. If the refund call fails the payment
        // stays open (not Refunded), so the refund can be retried.
        private async Task<TicketProblem> RefundUnfulfilledAsync(int paymentId, TicketProblem reason, CancellationToken cancellationToken)
        {
            var payment = await _context.TicketPayments.FirstOrDefaultAsync(p => p.TicketPaymentID == paymentId, cancellationToken).ConfigureAwait(false);
            if (payment == null || payment.Status != TicketPaymentStatus.Created || _gateway == null)
            {
                return reason;
            }

            try
            {
                await _gateway.RefundAsync(payment.PaymentIntentID, payment.AmountCents, $"refund-payment-{payment.TicketPaymentID}", cancellationToken).ConfigureAwait(false);
                payment.Status = TicketPaymentStatus.Refunded;
                await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return new TicketProblem(reason.Status, $"{reason.Message} Your payment was refunded.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or DbUpdateException)
            {
                return new TicketProblem(reason.Status, $"{reason.Message} We couldn't refund your payment automatically, so please contact support.");
            }
        }

        /// <summary>
        /// Posts a fulfilled payment to the ledger, one entry per owner (the artist, or the venue for a venue-hosted event). The result is
        /// written on the payment (Posted or Failed with the reason), so a failure is visible and <see cref="PostLedgerAsync"/> can be run again.
        /// </summary>
        public async Task<bool> PostLedgerAsync(int paymentId, CancellationToken cancellationToken = default)
        {
            var payment = await _context.TicketPayments.FirstOrDefaultAsync(p => p.TicketPaymentID == paymentId, cancellationToken).ConfigureAwait(false);
            if (payment == null || payment.Status != TicketPaymentStatus.Fulfilled || payment.LedgerStatus == LedgerPostStatus.Posted || _ledger == null)
            {
                return payment?.LedgerStatus == LedgerPostStatus.Posted;
            }

            payment.LedgerAttempts++;
            try
            {
                var rows = await _context.EventTicketTransactions.AsNoTracking().Where(t => t.OrderID == payment.OrderID).ToListAsync(cancellationToken).ConfigureAwait(false);
                var orderNumber = await _context.Orders.AsNoTracking().Where(o => o.Id == payment.OrderID).Select(o => o.OrderNumber).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                foreach (var owner in rows.GroupBy(r => (r.OwnerType, r.OwnerID)))
                {
                    var isVenue = owner.Key.OwnerType == "Venue";
                    await _ledger.PostStripeEventAsync(
                        new StripeEventAccountingRequest
                        {
                            StripeEventId = $"{payment.PaymentIntentID}_{(isVenue ? "v" : "a")}{owner.Key.OwnerID}",
                            StripeEventType = "payment_intent.succeeded",
                            StripePaymentIntentId = payment.PaymentIntentID,
                            OrderId = orderNumber,
                            AmountTotalCents = owner.Sum(r => r.GrossCents),
                            PlatformFeeCents = owner.Sum(r => r.PlatformFeeCents),
                            StripeFeeCents = owner.Sum(r => r.ProcessorFeeCents),
                            AmountTaxCents = 0,
                            AmountShippingCents = 0,
                            ShippingCostCents = 0,
                            SellerType = isVenue ? "vendor" : "artist",
                            Currency = "USD",
                            DryRun = false,
                            BuyerUserId = payment.UserID.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            SellerAccountId = isVenue ? $"venue_{owner.Key.OwnerID}" : owner.Key.OwnerID.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            Description = $"Tickets from order {orderNumber}",
                        },
                        cancellationToken).ConfigureAwait(false);
                }

                payment.LedgerStatus = LedgerPostStatus.Posted;
                payment.LedgerError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                payment.LedgerStatus = LedgerPostStatus.Failed;
                payment.LedgerError = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            }

            await _context.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            return payment.LedgerStatus == LedgerPostStatus.Posted;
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
