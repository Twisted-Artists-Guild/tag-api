# Venue events API

Story #332. A venue can host events, and the people who run a venue manage them from the venue portal. This page covers who can
do what, the event lifecycle, and the endpoints.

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

## Database

Run `sql_scripts/332_venue_hosted_events.sql` before deploying the API. It makes `Events.ArtistID` optional and adds an index on
`(VenueID, StartTime)`. It is safe to run again and changes no data.

safe to run again and changes no data.

Run `sql_scripts/421_event_hosts.sql` to create the `EventHosts` table (story #421). Existing events need no rows. Safe to run again.

Run `sql_scripts/422_event_occurrences.sql` for `Events.RecurrenceRule` and the `EventOccurrences` table (story #422). One-time events
need no rows. Safe to run again.

Run `sql_scripts/423_event_ticket_types.sql` to create `EventTicketTypes` (story #423). It does not touch the old `TicketTypes`
table. Safe to run again.
