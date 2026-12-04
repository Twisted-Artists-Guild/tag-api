// <copyright file="TicketPaymentController.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Integrations.ModernTreasury;
using TAGWEBAPI.Integrations.Payments;
using TAGWEBAPI.Models;

namespace TAGWEBAPI.Controllers
{
    /// <summary>
    /// Starts the payment for a cart of tickets. The amount is worked out here from the database's prices, so what the buyer pays can
    /// never be set from the browser. Placing the order (OrderController.place-order) then checks the payment before issuing tickets.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("api/cart/tickets/payment")]
    public class TicketPaymentController : ControllerBase
    {
        private readonly TAGDBContext _context;
        private readonly IPaymentGateway _gateway;
        private readonly TimeProvider _time;

        public TicketPaymentController(TAGDBContext context, IPaymentGateway gateway, TimeProvider? time = null)
        {
            _context = context;
            _gateway = gateway;
            _time = time ?? TimeProvider.System;
        }

        [HttpPost]
        public async Task<IActionResult> Start(CancellationToken cancellationToken)
        {
            var userId = VenueAccess.GetUserId(User);
            if (userId == null)
            {
                return Unauthorized();
            }

            if (!_gateway.IsConfigured)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Payments are not set up on the server yet." });
            }

            var now = _time.GetUtcNow().UtcDateTime;
            var cart = await _context.Carts.Include(c => c.Items).FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
            if (cart == null || cart.Items.Count == 0 || cart.Items.Any(i => !i.EventTicketTypeId.HasValue))
            {
                return BadRequest(new { message = "There are no tickets to pay for." });
            }

            var contexts = new List<TicketLineContext>();
            foreach (var group in cart.Items.GroupBy(i => (Type: i.EventTicketTypeId!.Value, i.OccurrenceId)))
            {
                var (context, problem) = await TicketRules.CheckLineAsync(_context, new TicketLine(group.Key.Type, group.Key.OccurrenceId, group.Sum(i => i.Quantity)), now);
                if (problem != null)
                {
                    return StatusCode(problem.Status, new { message = problem.Message });
                }

                contexts.Add(context!);
            }

            var total = TicketCheckout.TotalCents(contexts);
            if (total <= 0)
            {
                return BadRequest(new { message = "These tickets are free; there is nothing to pay." });
            }

            // The tickets must be held, so the buyer isn't charged for tickets someone else can still take.
            var wanted = contexts.Sum(c => c.Line.Quantity);
            var held = await _context.EventTicketHolds
                .Where(h => h.UserID == userId && h.ReleasedAt == null && h.ConsumedAt == null && h.ExpiresAt > now)
                .SumAsync(h => (int?)h.Quantity, cancellationToken) ?? 0;
            if (held < wanted)
            {
                return Conflict(new { message = "Hold your tickets first, then pay." });
            }

            GatewayIntent intent;
            try
            {
                intent = await _gateway.CreateIntentAsync(
                    total,
                    "usd",
                    new Dictionary<string, string> { ["userId"] = userId.Value.ToString(CultureInfo.InvariantCulture), ["kind"] = "tickets" },
                    $"ticket-payment-{userId}-{Guid.NewGuid():N}",
                    cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return StatusCode(StatusCodes.Status502BadGateway, new { message = "We couldn't start your payment. Try again in a moment." });
            }

            _context.TicketPayments.Add(new TicketPayment { UserID = userId.Value, PaymentIntentID = intent.Id, AmountCents = total, Currency = "usd", CreatedAt = now });
            await _context.SaveChangesAsync(cancellationToken);
            return Ok(new { PaymentIntentId = intent.Id, ClientSecret = intent.ClientSecret, AmountCents = total, Currency = "usd" });
        }
    }

    /// <summary>
    /// Stripe's backup confirmation. If the buyer's browser never comes back after paying, a verified "payment succeeded" message from
    /// Stripe still turns the paid cart into tickets. The message is checked with the webhook signing secret (Stripe:WebhookSecret).
    /// </summary>
    [ApiController]
    [AllowAnonymous]
    [Route("api/webhooks/stripe/tickets")]
    public class TicketPaymentWebhookController : ControllerBase
    {
        private const int MaxBodyBytes = 64 * 1024;

        private readonly TAGDBContext _context;
        private readonly IPaymentGateway _gateway;
        private readonly IModernTreasuryLedgerService _ledger;
        private readonly IConfiguration _configuration;
        private readonly NotificationPinger? _pinger;
        private readonly TimeProvider _time;

        public TicketPaymentWebhookController(TAGDBContext context, IPaymentGateway gateway, IModernTreasuryLedgerService ledger, IConfiguration configuration, NotificationPinger? pinger = null, TimeProvider? time = null)
        {
            _context = context;
            _gateway = gateway;
            _ledger = ledger;
            _configuration = configuration;
            _pinger = pinger;
            _time = time ?? TimeProvider.System;
        }

        [HttpPost]
        public async Task<IActionResult> Receive(CancellationToken cancellationToken)
        {
            if (Request.ContentLength is > MaxBodyBytes)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            using var reader = new StreamReader(Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(cancellationToken);
            var now = _time.GetUtcNow().UtcDateTime;
            if (body.Length > MaxBodyBytes || !StripeWebhookVerifier.Verify(body, Request.Headers["Stripe-Signature"].ToString(), _configuration["Stripe:WebhookSecret"], now))
            {
                return BadRequest();
            }

            string? type;
            string? intentId;
            try
            {
                using var doc = JsonDocument.Parse(body);
                type = doc.RootElement.GetProperty("type").GetString();
                intentId = doc.RootElement.GetProperty("data").GetProperty("object").GetProperty("id").GetString();
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return BadRequest();
            }

            if (type != "payment_intent.succeeded" || string.IsNullOrEmpty(intentId))
            {
                return Ok();
            }

            var payment = await _context.TicketPayments.AsNoTracking().FirstOrDefaultAsync(p => p.PaymentIntentID == intentId, cancellationToken);
            if (payment == null || payment.Status != TicketPaymentStatus.Created)
            {
                return Ok();
            }

            // The same checks as the browser's call: the payment is looked up with Stripe again, never trusted from the message.
            var (_, problem) = await new TicketCheckout(_context, _pinger, _gateway, _ledger).PlaceAsync(payment.UserID, now, intentId, cancellationToken);

            // A temporary problem (Stripe or the database) is answered with an error so Stripe sends the message again.
            return problem is { Status: 502 or 503 } ? StatusCode(problem.Status) : Ok();
        }
    }
}
