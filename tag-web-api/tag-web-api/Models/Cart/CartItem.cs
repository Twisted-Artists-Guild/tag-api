using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace TAGWEBAPI.Models
{
	[Table("cart_items", Schema = "public")]
	public class CartItem
	{
		[Key]
		[Column("id")]
		public int Id { get; set; }

		[Required]
		[Column("cart_id")]
		public int CartId { get; set; }

		// Set for a merchandise line. A ticket line has EventTicketTypeId instead (exactly one of the two).
		[Column("listing_id")]
		public int? ListingId { get; set; }

		[Column("event_ticket_type_id")]
		public int? EventTicketTypeId { get; set; }

		// The date of a recurring event. Empty for a one-time event.
		[Column("occurrence_id")]
		public int? OccurrenceId { get; set; }

		[ForeignKey("EventTicketTypeId")]
		[JsonIgnore]
		public EventTicketType? EventTicketType { get; set; }

		[Required]
		[Column("quantity")]
		public int Quantity { get; set; } = 1;

		[Column("added_at")]
		public DateTime AddedAt { get; set; } = DateTime.UtcNow;

		[ForeignKey("CartId")]
        [JsonIgnore]
        public Cart? Cart { get; set; }

		[ForeignKey("ListingId")]
		public Listing? Listing { get; set; }
	}
}