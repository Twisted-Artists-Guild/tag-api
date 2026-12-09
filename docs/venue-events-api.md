# Venue events API

Story #332. A venue can host events, and the people who run a venue manage them from the venue portal. This page covers who can
do what, the event lifecycle, and the endpoints. Later stories (#420 to #440, parent #411) added hosts and roles, recurring dates, ticket types,
buying, signed QR tickets, check-in, notifications, discovery, analytics, staff reporting and paid checkout; each has its own section below.

## Events feature at a glance (#411)

| Area | Where it is described | Main code |
| --- | --- | --- |
| Event model, time zone, sales window, check-in window (#420) | Endpoints, Lifecycle | `Models/Event/Event.cs`, `EventController` |
| Hosts and roles: Owner, Admin, Staff, CheckIn, ReadOnly (#421) | Who manages an event | `EventAccess`, `EventHostController` |
| Recurring events and dates (#422) | Recurring events | `RecurrenceEngine`, `EventOccurrenceController` |
| Ticket types and capacity (#423) | Ticket types and capacity | `EventTicketTypeController`, `TicketCapacity` |
| Buying through the cart, holds, no overselling (#424) | Buying tickets through the cart | `TicketCartController`, `TicketInventory`, `TicketCheckout` |
| Signed QR ticket, My Tickets, email (#425) | Ticket identifier, signed QR code | `TicketQrSigner`, `MyTicketsController` |
| Check-in at the door (#426) | Checking tickets in | `CheckInController` |
| Notifications and reminders (#427) | Notifications and reminders | `EventNotifier`, `ReminderService` |
| Discovery list and calendar (#428) | Finding events | `EventDiscoveryController` |
| Organizer analytics (#429) | Attendance and sales analytics | `EventAnalyticsController` |
| Staff report (#430) | Staff event report | `EventStaffReportController` |
| Secure paid checkout, refunds, fees, ledger (#440) | Secure paid ticket checkout | `TicketPaymentController`, `IPaymentGateway` |

## Definition of Done (#411): where each item is met

Checked by the automated tests (xUnit, `tests/20_` to `tests/31_`; node:test for the website) and by the manual walkthrough at the end of this page.

| Item | Status | Evidence |
| --- | --- | --- |
| One-time events can be created | Done for **venue-hosted** events (portal). Artist-owned events can be managed and have all the features, but the old generic artist create/edit pages (`/events/create`, `/events/update`) are still the broken legacy ones | `VenueEventForm`; API create works for artist or venue |
| Recurring events; rules generate dates correctly | Done | `RecurrenceEngine` tests (#422) |
| Owners edit details; ownership and permissions enforced | Done | role tests (#421), `EventAccess` used by every endpoint |
| Multiple and custom ticket tiers | Done | #423 tests |
| Capacity limits prevent overselling | Done | per-event database lock, `EventTicketInventory`; verified on PostgreSQL during #424 |
| RSVPs and purchases create unique ticket records | Done | #424 and #440 tests |
| Unique identifier, QR generated and validated; no double scan; permissions; scan window | Done | #425 and #426 tests |
| Confirmation email; tickets in the app; reminders at 24 h, 2 h and 30 min that link to the ticket | Done. Reminders are **in-app** (bell and `/notifications`); reminder **emails** are not sent (the API has no email sender) | #425 and #427 tests |
| Sales, revenue, attendance and check-in reporting | Done | #429 and #430 tests |
| PostgreSQL schema deployed | Numbered scripts (below), run by hand | `sql_scripts/420` to `427`, `440` |
| **EF Core migrations** | **Not used, by decision.** This repository has no EF migrations; schema changes are idempotent SQL scripts | `sql_scripts/` |
| Payment abstraction layer | Done | `IPaymentGateway` (Stripe, and a fake in tests) |
| API endpoints documented | Done | this page |
| End-to-end testing | Automated tests plus the manual walkthrough below. The API could not be started on the development machine (Windows Application Control), so the walkthrough must be run against a deployed or local API before launch | below |

Known gaps, none blocking the soft launch: reminder emails; merchandise checkout still trusts the client payment (separate from tickets);
posting refunds back to the ledger; automatic refunds when a whole event is cancelled; event images on the discovery cards; a sales
trendline chart (the sales-over-time numbers are there).

## Who manages an event

The **owner** of an event is its artist (that artist's users), or the venue for an event the venue hosts (the venue's owners).
Platform staff count as owner on every event. There is always exactly one owner. Anyone else involved is a **host** with a role
(story #421, table `EventHosts`).

| Event | Owner |
| --- | --- |
| Has an artist (`artistID` set) | That artist's users, and staff |
| Hosted by the venue (`artistID` empty) | The venue's owners, and staff |

| Role | See the event (also drafts) | Check tickets in | Edit, publish, cancel | Delete, manage hosts |
| --- | --- | --- | --- | --- |
| `Owner` (never stored) | yes | yes | yes | yes |
| `Admin` | yes | yes | yes | no |
| `Staff` | yes | yes | no | no |
| `CheckIn` | yes | yes | no | no |
| `ReadOnly` | yes | no | no | no |

- A host is a **user**, an **artist** (all of the artist's users) or a **venue** (all of the venue's owners). Someone with several
  roles gets the highest one. `Owner` can't be assigned.
- `GET /api/event/{id}` returns `myRole` next to `canManage` (true from `Admin` up).
- A venue's owners can **see** an artist's published event at their venue, but cannot change it, unless they are added as a host.
- Events at an unowned venue can only be hosted by staff.
- An artist's user can create an event for their own artist at any **public** venue (it tags the venue). A venue that is still a
  draft can only be tagged by its own owners.
- The user always comes from the sign-in token. A user id in a request is never trusted.

`GET /api/event/{id}` and the list endpoints return `canManage` (only set where the caller is known) so a page can show view-only
events differently.

### Hosts endpoints

| Method and path | Who | Notes |
| --- | --- | --- |
| `GET /api/event/{id}/hosts` | Anyone involved in the event | `myRole`, `canManageHosts`, the `owner`, and the `hosts` with their names |
| `POST /api/event/{id}/hosts` | Owner, staff | Body `{ "hostType": "User" \| "Artist" \| "Venue", "hostID": 5, "role": "Admin" \| "Staff" \| "CheckIn" \| "ReadOnly" }`. 409 if already a host, 400 for an unknown host, an unassignable role or the owner, at most 50 hosts |
| `PUT /api/event/{id}/hosts/{hostRowId}` | Owner, staff | Body `{ "role": "..." }` |
| `DELETE /api/event/{id}/hosts/{hostRowId}` | Owner, staff | Ends that host's access |

An event that doesn't exist, or that the caller has nothing to do with, returns 404 in the same way. Every change writes an audit
log row (`event=host`).

## Lifecycle

`Draft` (private) → `Published` (public) → `Cancelled`. Only published events appear in `GET /api/event` and on the venue page.

| Action | Endpoint | From | To |
| --- | --- | --- | --- |
| Publish | `POST /api/event/{id}/publish` | Draft, PendingReview | Published |
| Unpublish | `POST /api/event/{id}/unpublish` | Published, PendingReview | Draft |
| Cancel | `POST /api/event/{id}/cancel` | Draft, Published, PendingReview | Cancelled |

- Repeating an action that already holds returns 200. Any other state returns 409. Once an event is cancelled, archived or blocked
  by moderation, only staff can change it.
- Staff can run all three on any event. That is how a disputed event is pulled.
- **Publish needs the minimum information.** If something is missing the response is 400 with `problems`, a list of plain sentences:
  a title, a description, a point of contact, an end time after the start time, doors at or before the start, an event that has not
  already ended, and a public venue.
- A published event has to stay complete: an edit that would break these rules is refused with the same `problems` list.
- Every status change, create and update writes an audit log row (`entity=event`).

## Endpoints

| Method and path | Who | Notes |
| --- | --- | --- |
| `GET /api/event?venueId=&upcoming=&limit=` | Anyone | Published events only (from #334) |
| `GET /api/event/{id}` | Anyone for public events | A draft or an event in review is only returned to its managers (404 for everyone else) |
| `GET /api/event/venue/{venueId}/manage` | The venue's owners, staff | The venue's own events in any state, other people's events once published, newest first, at most 200. Staff also see blocked events |
| `POST /api/event/artist/{artistId}` | The artist's users, staff | Creates an **artist-owned draft** at a public venue chosen in the body (`venueID`, plus the same details as the venue version). 403 for anyone else, 400 for a venue that doesn't exist or isn't public. The artist's users then edit, publish, cancel and run it like any event; the venue's owners can only view it |
| `GET /api/event/artist/{artistId}/manage` | The artist's users, staff | The artist's events in any state, newest first |
| `POST /api/event/venue/{venueId}` | The venue's owners, staff | Creates a venue-hosted **draft**. Needs `title`, `startTime`, `endTime`. The path is made from the title and made unique |
| `PUT /api/event/{id}/details` | Event managers | Changes only the fields that are sent |
| `POST /api/event` | Signed-in, see below | Creates an event. With no `artistID` it is venue-hosted. Non-staff events always start as drafts |
| `PUT /api/event/{id}` | Event managers | Replaces the event's fields. Only staff can change `artistID` or `statusID` |
| `DELETE /api/event/{id}` | Event owner | Owners can delete drafts only. Staff can delete any event |
| `POST /api/event/reserve-slug`, `PATCH /api/event/{id}/update-slug` | Same rules as create and edit | `artistID` is optional on reserve. A path that is taken returns 409 |

`POST /api/event` and `reserve-slug` check the same rule: an `artistID` needs that artist's user, no `artistID` needs the venue's owner.

### Event details body

```json
{
  "title": "Open Mic Night",
  "description": "<p>Rich text (HTML)</p>",
  "pointOfContact": "events@example.com",
  "startTime": "2026-12-01T19:00:00Z",
  "endTime": "2026-12-01T22:00:00Z",
  "doors": "2026-12-01T18:30:00Z",
  "cost": 10,
  "minimumAge": 18,
  "maxOccupancy": 120,
  "timeZoneId": "America/New_York",
  "salesStart": "2026-11-20T14:00:00Z",
  "salesEnd": "2026-12-01T22:00:00Z",
  "checkInWindowMinutes": 60
}
```

- Times are stored as UTC. A time with no zone is taken as UTC, which is how the site shows event times.
- The title is stored as text-safe markup with its plain text beside it, and the description's plain text is worked out on the server.
- Limits: title 255 characters, point of contact 1000, cost 0 to 1,000,000, minimum age 0 to 120, occupancy 0 to 1,000,000.
- `timeZoneId` is an IANA zone id; an unknown one is rejected and a blank one clears it. Events created before it existed have none.
- `salesStart` / `salesEnd` bound ticket sales (both optional). Sales must end after they start and before the event ends. A time that is left out is kept as it was.
- `checkInWindowMinutes` is how long before the event check-in staff may start scanning: 0 to 360, default 60.

## Recurring events (story #422)

An event with no rule is one-time. Setting a rule creates one **occurrence** per date, the first included (table
`EventOccurrences`). Times are wall-clock, the same way event times are stored, so "6 PM every Wednesday" stays at 6 PM across
daylight saving. `startUtc` is the real moment, filled in when the event has a `timeZoneId`.

```json
{ "frequency": "Weekly", "interval": 1, "daysOfWeek": ["Wednesday"], "count": 10 }
{ "frequency": "Monthly", "interval": 1, "nthWeekday": 3, "until": "2027-06-30T00:00:00Z" }
```

- `frequency` is `Weekly` or `Monthly`; `interval` is every 1 to 12 weeks or months.
- Weekly: `daysOfWeek` (empty = the weekday of the first date). The first date must fall on one of the days.
- Monthly: `nthWeekday` 1 to 4, or -1 for the last, on the weekday of the first date. Left out, it repeats on the same day of the
  month; a month without that day (the 31st) is skipped.
- It ends at `count` (total, including the first) and/or `until` (inclusive). With neither, it runs for one year. Never more than 260 dates.
- Setting the rule again keeps dates that were changed or cancelled by hand and past dates; the others follow the new rule.

| Method and path | Who | Notes |
| --- | --- | --- |
| `GET /api/event/{id}/occurrences` | Anyone for public events; hosts for drafts | `recurrence`, `canManage`, `occurrences` |
| `PUT /api/event/{id}/recurrence` | Admin and above | Sets the rule and creates the dates. 400 with a reason for a bad rule |
| `DELETE /api/event/{id}/recurrence` | Admin and above | Back to one-time. Removes untouched dates, keeps changed or cancelled ones |
| `POST /api/event/{id}/occurrences/{occurrenceId}/cancel` | Admin and above | Cancels one date |
| `PUT /api/event/{id}/occurrences/{occurrenceId}` | Admin and above | Moves one date (`startTime`, `endTime`, `doors`) and/or sets `capacityOverride` (not above the event's capacity; `clearCapacityOverride` removes it). 409 if another date starts then |

Changing the event's own start or end later does not move dates that already exist; set the rule again to regenerate untouched ones.

## Ticket types and capacity (story #423)

An event's ticket tiers live in `EventTicketTypes` (the older `TicketTypes` table is for listing sales and is untouched).

- A tier has a `name` (unique per event, ignoring case), `description`, `priceCents` (0 to 1,000,000; 0 is free), either a fixed
  `quantity` **or** a `percent` of the event's capacity (never both), an optional sales window (`salesStart` / `salesEnd`, which must
  end before the event ends), `maxPerOrder` (1 to 100, default 10) and `visibility` (`Public` or `Hidden`; hidden tiers are only
  listed to people involved in the event). At most 30 tiers per event.
- **Capacity:** the tiers can never add up to more than the event's `maxOccupancy`. A percentage rounds down. A percentage needs a
  capacity; with no capacity set, tiers use fixed quantities and are not capped. Lowering the event's capacity below what the tiers
  hand out is refused (`PUT /api/event/{id}/details`, 400).
- `sold` is kept by ticket sales (#424). A tier can't go below what is sold and can't be deleted once anything sold (409).
- A tier is `onSale` when both its own window and the event's sales window (from #420) are open and tickets remain.

| Method and path | Who | Notes |
| --- | --- | --- |
| `GET /api/event/ticket-type-templates` | Anyone | Suggested names and descriptions (General Admission, VIP, Early Bird, Student, Member Exclusive, Weekend Pass, Donation) |
| `GET /api/event/{id}/ticket-types` | Anyone for public events; hosts for drafts | `capacity`, `allocated`, `unallocated`, `canManage` and the tiers with `allocation`, `sold`, `remaining`, `onSale` |
| `POST /api/event/{id}/ticket-types` | Admin and above | Needs `name` and `quantity` or `percent` |
| `PUT /api/event/{id}/ticket-types/{typeId}` | Admin and above | Changes only what is sent. `clearSalesStart` / `clearSalesEnd` remove a time |
| `DELETE /api/event/{id}/ticket-types/{typeId}` | Admin and above | Only while nothing is sold |

## Buying tickets through the cart (story #424)

Tickets go through the same cart as merchandise, with these rules:

- A cart line is a **ticket line** (`eventTicketTypeId`, plus `occurrenceId` for a recurring event) or a merchandise line, never both in one cart.
- A ticket can be added only if the event is published at a public venue, the tier is `Public`, on sale (tier and event windows), the
  date exists and hasn't been cancelled or finished, and the quantity is within `maxPerOrder` (counting what is already in the cart).
  A recurring event needs a date; a one-time event refuses one.
- **Paid tickets** are paid for first (story #440, see below). A free cart needs no payment.
- **No overselling.** Sold and held tickets are counted per ticket type **and per date** (`EventTicketInventory`). Every change runs
  under a per-event database lock, so two buyers can't both take the last ticket. A date can also have a smaller capacity
  (`capacityOverride`, #422) shared by all its ticket types.
- **Holds.** `POST /api/cart/checkout/start` reserves the tickets for 15 minutes (replacing any earlier hold). Expired holds are given
  back automatically. Placing the order turns the hold into sold tickets; with no hold (or an expired one) it still works while tickets remain.
- `POST /api/order/place-order` on a ticket cart issues one ticket per seat (`EventTickets`, a random 128-bit `ticketCode`, the buyer's
  name), records an `EventTicketTransactions` row (gross, the 6.5% platform fee, processor fee, net, and the settling owner: the
  event's artist, or the venue for a venue-hosted event) and empties the cart. The platform fee comes out of the organizer's
  proceeds; the buyer pays the ticket price.

| Method and path | Who | Notes |
| --- | --- | --- |
| `GET /api/cart/tickets` | Signed in | The buyer's ticket lines with event, date and whether each is still valid, and when the hold expires |
| `POST /api/cart/tickets/add` | Signed in | `{ "eventTicketTypeId": 3, "occurrenceId": 12, "quantity": 2 }`. Adding the same ticket again adds to its quantity |
| `PUT /api/cart/tickets/update` | Signed in | Same body; quantity 0 removes it |
| `DELETE /api/cart/tickets/remove` | Signed in | Same body |
| `POST /api/cart/checkout/start` | Signed in | Reserves the tickets for 15 minutes. 409 with a reason if there are not enough |
| `DELETE /api/cart/checkout/hold` | Signed in | Gives the tickets back |
| `GET /api/event/{id}/tickets?occurrenceId=` | Check-in staff and above | The issued tickets (at most 500) and the total |
| `POST /api/event/{id}/tickets/{ticketId}/cancel` | Admin and above | Marks the ticket `Refunded` (paid) or `Cancelled` (free), puts the seat back on sale and records the refunded amount. A paid ticket bought online is **refunded through Stripe first** (`refunded`, `refundedCents`); if Stripe fails the ticket is untouched (502) and the cancel can be retried. Used or already cancelled tickets return 409 |

**Cart and order endpoints now need sign-in.** Every `/api/cart` and `/api/order` endpoint takes the user from the token. A user id sent
in the request is only accepted when it is the signed-in user (otherwise 403). Buyer orders are visible to the buyer and staff; an
artist's orders (and shipping them) to that artist's users and staff. **Merchandise checkout still trusts the client's payment intent and
prices** (only the ticket checkout is verified, below); that is a separate follow-up. A failed merchandise ledger posting is now written to the
log as a critical entry (`scope=ledger`) instead of only the console.

## Secure paid ticket checkout (story #440)

Run `sql_scripts/440_ticket_payments.sql` first (the `TicketPayments` table). Settings (user secrets or environment, **never committed**):
`Stripe:SecretKey` and `Stripe:WebhookSecret`. The API talks to Stripe's REST API directly through `IPaymentGateway`
(`Integrations/Payments`), so there is no new package to audit; tests use a fake gateway.

1. The buyer holds the tickets (`POST /api/cart/checkout/start`; paid tickets are now allowed).
2. `POST /api/cart/tickets/payment` (signed in) prices the cart **from the database**, requires a live hold for it, creates the Stripe
   PaymentIntent (metadata: the buyer) and saves a `TicketPayments` row with that amount. Returns `{ paymentIntentId, clientSecret, amountCents }`.
   Free carts get 400; no Stripe settings gives 503.
3. The browser confirms the card with Stripe, then calls `POST /api/order/place-order` with `paymentIntentId`.
4. The server issues tickets **only if** the payment is known and belongs to the buyer, was not used before, Stripe says it `succeeded`
   with the same amount, currency and buyer, and the cart still costs what was paid. Otherwise: 402 (not paid / no payment), 404
   (unknown or someone else's), 409 (reused, mismatch, cart changed). If the cart changed or the seats are gone after paying, the payment is
   **refunded automatically** (`TicketPayments.Status = Refunded`).
5. Backup: Stripe's `payment_intent.succeeded` webhook to `POST /api/webhooks/stripe/tickets` (signature checked, 5 minute limit) runs the
   same checks and places the order if the browser never came back. Add that URL as a webhook endpoint in Stripe and put its signing
   secret in `Stripe:WebhookSecret`.

**Fees.** Per line: platform fee 6.5% of gross, the processor fee (Stripe's real fee from the charge's balance transaction, split across lines
by gross), and `NetCents = gross - platform fee - processor fee`, so the platform fee comes out of the organizer's proceeds.

**Ledger.** After the order is saved, one Modern Treasury entry is posted per settling owner: the artist (`artist`, the artist id), or for a
venue-hosted event the venue (`vendor`, `venue_<id>`). The result is kept on the payment (`LedgerStatus`: Posted, or Failed with `LedgerError`),
never swallowed. Staff see failures on the staff event report and can retry with `POST /api/staff/event-report/retry-ledger`.

Not done: posting refunds back to the ledger, refunding paid tickets automatically when an organizer cancels a whole event, and verifying
merchandise payments.

## Ticket identifier, signed QR code and My Tickets (story #425)

Every ticket has a printed **identifier**: `{yyyyMMdd}_{HHmm}_{event code}_{token}`, for example
`20260811_1700_studio_s_wednesday_class_3f9a0c1d5e7b42a6b8c0d1e2f3a4b5c6`. The date and time are the date's wall-clock start, the event
code is made from the event's path (letters and digits, at most 40 characters), and the token is the ticket's random 128-bit secret
(unique, never reused). It is stored in `EventTickets.TicketIdentifier` (unique).

The **QR code** holds `TAGT1.{eventId}.{ticketIdentifier}.{keyId}.{signature}`. The signature is an HMAC-SHA256 over everything before it,
so an altered or forged code is refused before any database lookup (`TicketQrSigner.Verify`; the check-in story #426 uses it and then looks the
ticket up by its token). Only **Active** tickets get a code.

**Signing keys are secrets.** Set them outside source control:

| Setting | Meaning |
| --- | --- |
| `TicketQr:ActiveKeyId` (`TicketQr__ActiveKeyId`) | The key used to sign new codes, e.g. `k1` |
| `TicketQr:Keys:<id>` (`TicketQr__Keys__k1`) | Base64 text of at least 32 random bytes. Make one with `[Convert]::ToBase64String((1..32 \| % { [byte](Get-Random -Maximum 256) }))` or `openssl rand -base64 32` |

Locally use `dotnet user-secrets set "TicketQr:ActiveKeyId" "dev1"` and `dotnet user-secrets set "TicketQr:Keys:dev1" "<key>"`; in production use
environment variables. **To rotate:** add a new key id, make it the active one, and keep the old key listed until its tickets are no longer
needed (old codes keep verifying). Removing a key makes its codes invalid. With no usable key the API still issues tickets but returns no QR
payload (`qrAvailable: false`).

| Method and path | Who | Notes |
| --- | --- | --- |
| `GET /api/tickets/mine?orderId=` | Signed in | The caller's tickets (all statuses, newest first, at most 200) with their event and date |
| `GET /api/tickets/mine/{ticketId}` | The ticket's owner | One ticket with `qrPayload` (null unless the ticket is Active and a key is set). Someone else's ticket is 404 |

## Checking tickets in (story #426)

`POST /api/event/{id}/check-ins` checks one ticket in. It is for the **Check-in role and above** on the event (and platform staff): a
ReadOnly host gets 403, a stranger 404, a signed-out caller 401, and 503 if no QR signing key is set. Every other outcome is HTTP 200
with a `result` the scanner can show:

| `result` | Meaning |
| --- | --- |
| `Admitted` | Welcome in. The ticket is now `Used` and a row is written to `CheckIns` (ticket, staff user, device, time) |
| `AlreadyUsed` | Scanned before. Says when (`checkedInAt`) and by whom (`checkedInBy`). The check is also enforced by a unique index, so two scans at the same moment admit only one |
| `Invalid` | Not a Guild code, forged or altered (the signature is checked before any lookup) |
| `WrongEvent` | A genuine code for a different event |
| `NotFound` | A genuine signature but no such ticket (or its identifier doesn't match) |
| `NotActive` | The ticket was refunded or cancelled |
| `EventNotActive` | The event is not published (for example cancelled) or that date was cancelled |
| `WrongDate` | A date was chosen (`occurrenceId`) and the ticket is for another date |
| `TooEarly` | Check-in has not opened. `opensAtUtc` says when |
| `Ended` | The event or date has finished |

**The check-in window** opens `checkInWindowMinutes` before the **doors** open (0 to 360, default 60, set on the event) and closes when the
event or date ends. Times are wall-clock; with the event's `timeZoneId` they are turned into real moments, and **without a time zone
they are taken as UTC**, so set a time zone on any event you will scan. For a recurring event each ticket is checked against **its own
date's** doors and end; sending `occurrenceId` also requires the ticket to be for that date.

Body: `{ "code": "<what the QR says>", "occurrenceId": 12, "deviceInfo": "Mobile Chrome on Android" }` (`occurrenceId` and `deviceInfo` are
optional; the device text is trimmed and kept to 200 characters).

| Method and path | Who | Notes |
| --- | --- | --- |
| `POST /api/event/{id}/check-ins` | Check-in role and above | Scans one code, see above |
| `GET /api/event/{id}/check-ins/summary?occurrenceId=` | Check-in role and above | `total` valid tickets (Active or Used), `checkedIn`, and the 20 latest scans |

## Notifications and reminders (story #427)

People are told about events in the site's notification list (the bell in the header, and `/notifications`). Notifications are stored in
`UserNotifications` and are plain text; links are always paths on this site, plus a Google Maps search link for directions.

| When | Who gets it | Details |
| --- | --- | --- |
| Tickets bought | The buyer | One per event date in the order, with a link to their first ticket |
| Event published | The people who run the event or its venue (owners, hosts, the venue's owners), except who published it | Once per person per event, even if it is unpublished and published again |
| Name, date or time zone of a **published** event changed | Holders of a valid ticket | Edits within 30 minutes are folded into the one unread update instead of piling up |
| Event cancelled / one date cancelled | Holders of a valid ticket (for that date) | Says the ticket no longer gets them in and to ask the organizer about a refund. **Refunds are not automatic** |
| **Reminders** 24 hours, 2 hours and 30 minutes before the start | Holders of a valid ticket | High priority, **pinned until the event ends**, with the date, venue, how many tickets, a link straight to their ticket (`/tickets/{id}`, which shows the QR code) and a directions link |

How the reminder job works: `ReminderService` runs every minute (`Reminders:IntervalSeconds`, 10 to 3600; `Reminders:Enabled=false` turns it
off) and creates every reminder that is due. A reminder is due once its lead time has passed and the event has not started, and it is
skipped if the person only got their ticket after that moment (nobody needs "starts in 24 hours" a minute after buying). If the job was
down, only the one reminder that still makes sense is sent late. Each reminder has a unique key (`reminder:{user}:{event}:{date}:{kind}`),
so it is made once even if several servers run the job. Event times use the event's time zone; **without one they are taken as UTC**, so
set a time zone on events that sell tickets. A notification never makes the purchase, cancel or edit that caused it fail.

The live update: after saving, the API sends a bare `NotificationSummaryUpdated { type: "events" }` to the user's SignalR group so the header
reloads. It carries no content (anyone can join a group today, see the note below); the content is fetched with the user's own sign-in.

| Method and path | Who | Notes |
| --- | --- | --- |
| `GET /api/notifications?unreadOnly=&limit=` | Signed in | The caller's notifications, **pinned first**, then newest (limit 1 to 50, default 20), with `unreadCount` |
| `POST /api/notifications/{id}/read` | The owner | 204; someone else's is 404 |
| `POST /api/notifications/read-all` | Signed in | Marks up to 500 unread notifications read |

Not done here: reminder **emails** (the API has no email sender yet; the confirmation email in #425 is sent by the web app) and device push.

## Staff event report (story #430)

`GET /api/staff/event-report?from&to` (signed in, **staff only**; everyone else gets 403). The range defaults to the last 30 days and can be at
most 366 days. It returns events by status, tickets issued in the range (active, used, refunded, cancelled, free, paid), check-in scans,
revenue (gross, platform fee, processor fee, net to organizers, refunded, from `EventTicketTransactions`), the top 10 events by tickets, and a
**reconciliation**: ticket count and gross from the tickets themselves against the transaction ledger. `balanced` is false when they differ.
Paid tickets post to the ledger as described under #440; the reconciliation compares tickets with the `EventTicketTransactions` rows, and the report also shows how many ticket payments failed to post to the Modern Treasury ledger (with a retry button).

## Attendance and sales analytics (story #429)

`GET /api/event/{eventId}/analytics?occurrenceId=` (signed in; **Admin role and above**: owners, admins and staff). Read-only checks of the
event's own tickets, check-ins and transactions, computed on request. Someone with no access to the event gets 404; a check-in or read-only
role gets 403, because revenue is private. An unknown `occurrenceId` is 404.

| Field | Meaning |
| --- | --- |
| `capacity`, `remaining` | Sum over the (live) dates of the date's capacity override, else the event's `MaxOccupancy`. `null` when any date has no capacity set |
| `sold` | Active + Used tickets (refunded and cancelled are counted separately) |
| `redeemed`, `attendanceRate` | Used tickets, and redeemed / sold |
| `noShows`, `noShowRate` | Active tickets whose date has **ended**, and that over all tickets of ended dates (null until a date has ended) |
| `repeatAttendees` | Buyers of this event who have a used ticket for a different event (a count only, no identities) |
| `revenue` | Gross from ticket prices; platform fee, processor fee, net and refunds from `EventTicketTransactions` |
| `byTier`, `byDate`, `salesOverTime`, `checkInActivity` | Per ticket type, per date, tickets per day, and check-ins per UTC hour |

The portal event page shows this as the "Attendance and sales" panel.

## Finding events (story #428)

Public and unauthenticated. Only **published** events at **public, unblocked** venues are returned; drafts, cancelled events and events of hidden venues never appear.

| Method and path | Notes |
| --- | --- |
| `GET /api/event/discover` | One row per event, at its **next upcoming date** (a recurring event shows its next live occurrence and `dateCount`). Filters: `q` (title or venue name), `categoryId`, `venueId`, `artistId`, `state`, `city`, `free` (true/false), `minPrice`, `maxPrice` (dollars), `from`, `to`. Paging: `page`, `pageSize` (1 to 50, default 12). Returns `{ total, page, pageSize, items }` ordered by next start |
| `GET /api/event/calendar?from&to` | One row per live date in the range (cancelled occurrences are left out). The range must be positive and at most 62 days; at most 500 rows. Same filters except price |
| `GET /api/search/event?q=` | Existing text search; the website now links its results to `/events/<path>` |

The price shown is the lowest **public** ticket type price, or `Events.Cost` when the event has no ticket types. Event times are compared as instants
(the event's time zone is applied). The list loads at most 1000 matching events and pages them in memory, which is fine for the soft launch; move
the paging into SQL if the catalogue grows.

## Database

Run `sql_scripts/332_venue_hosted_events.sql` before deploying the API. It makes `Events.ArtistID` optional and adds an index on
`(VenueID, StartTime)`. It is safe to run again and changes no data.

safe to run again and changes no data.

Run `sql_scripts/421_event_hosts.sql` to create the `EventHosts` table (story #421). Existing events need no rows. Safe to run again.

Run `sql_scripts/422_event_occurrences.sql` for `Events.RecurrenceRule` and the `EventOccurrences` table (story #422). One-time events
need no rows. Safe to run again.

Run `sql_scripts/423_event_ticket_types.sql` to create `EventTicketTypes` (story #423). It does not touch the old `TicketTypes`
table. Safe to run again.

Run `sql_scripts/424_event_tickets.sql` (story #424, after 422 and 423). It makes `cart_items.listing_id` and `order_items.listing_id`
optional, adds the ticket columns to both, and creates `EventTicketInventory`, `EventTicketHolds`, `EventTickets` and
`EventTicketTransactions`. Existing cart and order lines are unchanged. Safe to run again.

**Sample data (optional, for testing):** `sql_scripts/424_sample_events.sql` adds six `sample-event-*` events at the sample venues from
`335_sample_venues.sql` (one-time, weekly recurring, paid tiers, not yet on sale, draft, cancelled). Run it after 420 to 424. Take them
out, with any tickets bought for them, using `424_sample_events_remove.sql`. Both are safe to run again.

**Sample activity (optional, for testing everything after buying):** `sql_scripts/441_sample_event_activity.sql` (after 420 to 427 and 440) adds six
`sample-activity-*` events with sold tickets, check-ins, no-shows, a refunded ticket, paid orders with fees, a failed ledger posting, event roles and
notifications (plus two artist-owned events for Art by Em and Queen City Cirque, shown on their profiles): a past concert and workshop (analytics, repeat attendee), one starting in 25 minutes and one in 23.5 hours (reminders, check-in),
a sold-out show, and a paid upcoming event (Stripe test checkout). Take it out with `441_sample_event_activity_remove.sql`; run remove then add again
to refresh the times. Never run either on production.

Run `sql_scripts/425_ticket_identifier.sql` (story #425, after 424). It adds `EventTickets.TicketIdentifier`, fills it in for tickets issued
before, and makes it unique. Safe to run again.

Run `sql_scripts/426_check_ins.sql` (story #426, after 425) to create `CheckIns`. The unique index on `EventTicketID` is what makes a ticket
admit only once. Safe to run again.

Run `sql_scripts/427_user_notifications.sql` (story #427, after 426) to create `UserNotifications`. Its unique `DedupeKey` is what keeps a
reminder from being made twice. Safe to run again.

**Deploy order.** Run these in order, once, against the right database (`SELECT current_database(), inet_server_addr();` first), then deploy the API:
`332`, `420`, `421`, `422`, `423`, `424`, `425`, `426`, `427`, `440`. All are idempotent. Settings the API needs: `TicketQr:ActiveKeyId` and its
key (`TicketQr:Keys:<id>`), `Stripe:SecretKey`, `Stripe:WebhookSecret`; optional `Reminders:Enabled` and `Reminders:IntervalSeconds`. The website needs
`STRIPE_PUBLIC_KEY` and the Azure email settings (see its `docs/env.md`). Add the Stripe webhook endpoint
`https://<api-host>/api/webhooks/stripe/tickets` (event `payment_intent.succeeded`).

## End-to-end walkthrough

Use two accounts: an organizer (venue owner or staff) and a buyer, plus Stripe test mode. Optional sample data: `424_sample_events.sql`.

1. **Create.** Organizer: portal, venue, new event; fill it in; add a weekly schedule (Schedule panel) and check the dates; add a free and a paid ticket type with a capacity; publish.
2. **Roles.** Add a second user as Check-in in the Hosts panel. They can open the scanner but not edit; a stranger sees nothing.
3. **Discover.** `/events` filters, `/events/calendar`, the artist profile and venue page all list the event; the event page opens at `/events/<path>`.
4. **Free ticket.** Buyer: choose a date and quantity, add to cart, `/checkout/tickets`, get the tickets. Email arrives with QR codes; `/tickets` shows them; a notification appears in the bell.
5. **Paid ticket.** Buyer: add a paid ticket, hold, pay with `4242 4242 4242 4242`. Tickets appear only after payment; `TicketPayments`, the transaction row (6.5% fee, processor fee) and the ledger status are right. A declined card (`4000 0000 0000 0002`) issues nothing.
6. **Overselling.** With one seat left, two buyers race for it; only one succeeds.
7. **Check-in.** Check-in user scans the ticket QR at `/check-in/<eventId>`: admitted once, then "already used"; a scan far before the window is refused; a ticket for another date or event is refused.
8. **Reminders.** With a start time about 30 minutes away the 24 h, 2 h and 30 min reminders appear (pinned) and link to the ticket.
9. **Refund.** Organizer cancels a paid ticket: Stripe shows the refund, the seat is available again.
10. **Reports.** The event page shows the attendance and sales panel; `/portal/staff/events` (staff) shows totals that reconcile, and a normal user gets a 404.

