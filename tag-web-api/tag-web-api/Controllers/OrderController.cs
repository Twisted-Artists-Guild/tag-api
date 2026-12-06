using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TAGWEBAPI.Data;
using TAGWEBAPI.Models;
using TAGWEBAPI.Integrations.ModernTreasury;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;
using Microsoft.AspNetCore.Authorization;

namespace TAGWEBAPI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class OrderController : ControllerBase
    {
        private readonly TAGDBContext _context;
        private readonly IModernTreasuryLedgerService _ledgerService;
        private readonly NotificationPinger? _pinger;
        private readonly TAGWEBAPI.Integrations.Payments.IPaymentGateway? _gateway;

        public OrderController(TAGDBContext context, IModernTreasuryLedgerService ledgerService, NotificationPinger? pinger = null, TAGWEBAPI.Integrations.Payments.IPaymentGateway? gateway = null)
        {
            _context = context;
            _ledgerService = ledgerService;
            _pinger = pinger;
            _gateway = gateway;
        }

        // Orders are private to the buyer (and staff). Seller views are private to that artist's users (and staff).
        private async Task<bool> MayViewBuyerOrdersAsync(int userId)
        {
            var current = VenueAccess.GetUserId(User);
            return current.HasValue && (current.Value == userId || await VenueAccess.IsStaffAsync(_context, current.Value));
        }

        private async Task<bool> MayManageArtistAsync(int artistId)
        {
            var current = VenueAccess.GetUserId(User);
            return current.HasValue && await ArtistAccess.CanManageAsync(_context, artistId, current.Value);
        }

        private ObjectResult NotAllowed(string message) => StatusCode(StatusCodes.Status403Forbidden, new { message });

        // GET: api/order/user/5
        // Get all orders grouped for a specific buyer
        [HttpGet("user/{userId}")]
        public async Task<IActionResult> GetUserOrders(int userId)
        {
            if (!await MayViewBuyerOrdersAsync(userId))
            {
                return NotAllowed("Those are not your orders.");
            }

            var orders = await _context.Orders
                .Include(o => o.Items)
                    .ThenInclude(i => i.Listing)
                .Where(o => o.UserId == userId)
                .OrderByDescending(o => o.CreatedAt)
                .ToListAsync();

            return Ok(orders);
        }

        // GET: api/order/artist/10
        // Get all orders that include at least one item from the given artist
        [HttpGet("artist/{artistId}")]
        public async Task<IActionResult> GetArtistOrders(int artistId)
        {
            if (!await MayManageArtistAsync(artistId))
            {
                return NotAllowed("You can't see this artist's orders.");
            }

            var orders = await _context.Orders
                .Include(o => o.Items)
                    .ThenInclude(i => i.Listing)
                .Where(o => o.Items.Any(i => i.Listing != null && i.Listing.ArtistID == artistId))
                .OrderByDescending(o => o.CreatedAt)
                .Select(o => new {
                    o.Id,
                    o.OrderNumber,
                    o.CreatedAt,
                    o.Status,
                    // Filter the returned items so the Artist ONLY sees their own items from the order
                    ArtistItems = o.Items.Where(i => i.Listing != null && i.Listing.ArtistID == artistId).Select(i => new {
                        i.Id,
                        i.ListingId,
                        i.Quantity,
                        i.UnitPriceCents,
                        ListingTitle = i.Listing != null ? i.Listing.Title : "Unknown",
                        ImageUrl = i.Listing != null ? (i.Listing.CoverPic != null ? i.Listing.CoverPic.NormalizedURL : "") : ""
                    }),
                    // Compute a subtotal specifically for this artist's cut
                    ArtistSubtotalCents = o.Items.Where(i => i.Listing != null && i.Listing.ArtistID == artistId)
                                                 .Sum(i => i.Quantity * i.UnitPriceCents)
                })
                .ToListAsync();

            return Ok(orders);
        }

        // GET: api/order/5
        // Get a specific order containing full line item details (Securely handled based on caller)
        [HttpGet("{id}")]
        public async Task<IActionResult> GetOrderDetails(int id, [FromQuery] int? userId, [FromQuery] int? artistId)
        {
            if (userId == null && artistId == null) return BadRequest("Must provide userId or artistId to auth.");

            if (userId.HasValue && !await MayViewBuyerOrdersAsync(userId.Value)) return NotAllowed("Those are not your orders.");
            if (artistId.HasValue && !await MayManageArtistAsync(artistId.Value)) return NotAllowed("You can't see this artist's orders.");

            var query = _context.Orders
                .Include(o => o.Items)
                    .ThenInclude(i => i.Listing)
                        .ThenInclude(l => l.Artist)
                .Where(o => o.Id == id);

            if (userId.HasValue) 
            {
                query = query.Where(o => o.UserId == userId.Value);
            }
            
            if (artistId.HasValue)
            {
                query = query.Where(o => o.Items.Any(i => i.Listing != null && i.Listing.ArtistID == artistId.Value));
            }

            var order = await query.FirstOrDefaultAsync();

            if (order == null) return NotFound("Order not found or access denied.");

            return Ok(order);
        }

        public class PlaceOrderRequest 
        { 
            public int UserId { get; set; } 
            public string PaymentIntentId { get; set; } = string.Empty;
            public string? ShippingLabelUrl { get; set; }
            public string? TrackingNumber { get; set; }
        }

        [HttpPost("place-order")]
        public async Task<IActionResult> PlaceOrder([FromBody] PlaceOrderRequest request)
        {
            // The buyer is the signed-in user. A user id in the request is only accepted when it is the same person.
            var currentUserId = VenueAccess.GetUserId(User);
            if (currentUserId == null) return Unauthorized();
            if (request.UserId != 0 && request.UserId != currentUserId.Value) return NotAllowed("You can only place your own order.");
            request.UserId = currentUserId.Value;

            // A cart of tickets is a ticket order: it issues tickets, and a paid one only against a verified payment.
            var ticketCart = await _context.Carts.Include(c => c.Items).FirstOrDefaultAsync(c => c.UserId == request.UserId);
            if (ticketCart != null && TicketCheckout.HasTickets(ticketCart))
            {
                var (placed, problem) = await new TicketCheckout(_context, _pinger, _gateway, _ledgerService).PlaceAsync(request.UserId, DateTime.UtcNow, request.PaymentIntentId, HttpContext.RequestAborted);
                if (problem != null) return StatusCode(problem.Status, new { message = problem.Message });
                return Ok(new { OrderId = placed!.Order.Id, OrderNumber = placed.Order.OrderNumber, TotalCents = placed.Order.TotalCents, Status = placed.Order.Status, TicketCount = placed.TicketCount });
            }

            // 1. Fetch Cart
            var cart = await _context.Carts
                .Include(c => c.Items)
                .ThenInclude(i => i.Listing)
                .FirstOrDefaultAsync(c => c.UserId == request.UserId);

            if (cart == null || !cart.Items.Any())
                return BadRequest("Cart is empty or not found.");

            // 2. Separate Items by Artist to match Treasury payload expectations
            // In a real multi-vendor setup, you would create one Treasury Ledger request per Seller.
            var itemsByArtist = cart.Items.GroupBy(i => i.Listing?.ArtistID ?? 0).ToList();

            int totalOrderCents = 0;
            var orderItems = new List<OrderItem>();

            foreach (var item in cart.Items)
            {
                if (item.Listing == null) continue;

                int priceCents = (int)Math.Round((item.Listing.Price ?? 0) * 100);
                totalOrderCents += priceCents * item.Quantity;

                orderItems.Add(new OrderItem
                {
                    ListingId = item.ListingId,
                    Quantity = item.Quantity,
                    UnitPriceCents = priceCents
                });
            }

            // 3. Create the Database Order 
            string randomHash = Guid.NewGuid().ToString("N").Substring(0, 6).ToUpper();
            var orderNumber = $"TAG-{randomHash}";

            var order = new Order
            {
                UserId = request.UserId,
                OrderNumber = orderNumber,
                StripePaymentIntentId = request.PaymentIntentId,
                TotalCents = totalOrderCents,
                Status = "Processing",
                ShippingLabelUrl = request.ShippingLabelUrl, // <-- SAVES LABEL
                TrackingNumber = request.TrackingNumber,     // <-- SAVES TRACKING
                Items = orderItems
            };

            _context.Orders.Add(order);

            // 4. Empty the Cart
            _context.CartItems.RemoveRange(cart.Items);

            // 5. Save all DB changes atomically first (Ensure receipt is generated before ledgering)
            await _context.SaveChangesAsync();


            // 6. Push Ledger Events to Modern Treasury
            // Note: Loops through unique sellers and calculates ledger payouts dynamically using platform configuration constraints.
            try
            {
                foreach (var artistGroup in itemsByArtist)
                {
                    int artistGrossCents = 0;
                    foreach(var groupedItem in artistGroup)
                    {
                        artistGrossCents += (int)Math.Round((groupedItem.Listing?.Price ?? 0) * 100) * groupedItem.Quantity;
                    }

                    // Configuration assumptions (Aligning with your UI testing default constants)
                    int platformFee = (int)Math.Round(artistGrossCents * 0.065); // 6.5% platform fee
                    int stripeFee = (int)Math.Round(artistGrossCents * 0.029) + 30; // 2.9% + 30 cents per artist group
                    
                    var ledgerRequest = new StripeEventAccountingRequest
                    {
                        StripeEventId = $"{request.PaymentIntentId}_a{artistGroup.Key}",
                        StripeEventType = "payment_intent.succeeded",
                        StripePaymentIntentId = request.PaymentIntentId,
                        OrderId = orderNumber,
                        
                        AmountTotalCents = artistGrossCents,
                        PlatformFeeCents = platformFee,
                        StripeFeeCents = stripeFee,
                        
                        // Default shipping and tax assumptions right now (Shippo integrations usually append via webhooks later)
                        AmountTaxCents = 0, 
                        AmountShippingCents = 0, 
                        ShippingCostCents = 0,

                        SellerType = "artist",
                        Currency = "USD",
                        DryRun = false, 
                        
                        BuyerUserId = request.UserId.ToString(),
                        SellerAccountId = artistGroup.Key.ToString(),
                        Description = $"Purchase of {artistGroup.Sum(i => i.Quantity)} item(s) from Order #{orderNumber}"
                    };

                    await _ledgerService.PostStripeEventAsync(ledgerRequest, default);
                }
            }
            catch (Exception ex)
            {
                // The order is saved, so the buyer still gets their confirmation. But the failure is written to the log as a critical
                // entry (with the order number) so staff can see it and post the order again; it is never silent.
                try
                {
                    _context.Set<Log>().Add(new Log
                    {
                        ShortText = "Ledger posting failed",
                        Tags = "scope=ledger;entity=order;operation=post-ledger;result=failure;channel=db",
                        Critical = true,
                        LoggedData = $"orderNumber={orderNumber};paymentIntentId={request.PaymentIntentId};error={ex.Message}",
                        UserID = request.UserId,
                        LogTimestamp = DateTime.UtcNow,
                    });
                    await _context.SaveChangesAsync();
                }
                catch (DbUpdateException)
                {
                    Console.WriteLine($"[FATAL] Modern Treasury Sync Failed for Order {orderNumber}: {ex.Message}");
                }
            }

            return Ok(new { 
                OrderId = order.Id, 
                OrderNumber = order.OrderNumber,
                TotalCents = order.TotalCents,
                Status = order.Status
            });
        }

        [HttpPost("{id}/ship")]
        public async Task<IActionResult> MarkOrderAsShipped(int id, [FromQuery] int artistId)
        {
            if (!await MayManageArtistAsync(artistId)) return NotAllowed("You are not authorized to update this order.");

            var order = await _context.Orders
                .Include(o => o.Items)
                    .ThenInclude(i => i.Listing)
                .FirstOrDefaultAsync(o => o.Id == id);

            if (order == null) return NotFound("Order not found.");

            // Security: Ensure this artist actually sold an item in this order
            if (!order.Items.Any(i => i.Listing != null && i.Listing.ArtistID == artistId))
            {
                return Unauthorized("You are not authorized to update this order.");
            }

            order.Status = "Shipped";
            await _context.SaveChangesAsync();

            return Ok(new { order.Id, order.Status });
        }
    }
}