-- Sample ACTIVITY for the events feature (stories #424 to #440): events with sold tickets, check-ins, no-shows, a refund, paid orders with
-- fees, ledger results, event roles and notifications, so analytics, check-in, reminders, My Tickets and the staff report have something to show.
-- Every event path starts with "sample-activity-" and every description says it is not a real event. Times are relative to when you run this:
--   * Past Concert        published, ended 14 days ago, PAID (General $20, VIP $50). 8 tickets: 5 used (checked in), 2 no-shows, 1 refunded.
--                         One of its payments has a FAILED ledger posting (shows the staff "Try again" warning). User 3 also attended
--                         the past workshop, so counts as a repeat attendee.
--   * Past Workshop       published, ended 30 days ago, free. 4 tickets: 2 used, 2 no-shows.
--   * Starting Soon       published, starts in 25 minutes (UTC), free. Tickets for users 2 and 1. User 3 is Check-in staff, user 1 Read-only,
--                         user 4 Admin. The reminder service makes the 30-minute reminder within a minute; check-in is open.
--   * Tomorrow Show       published, starts in 23.5 hours, free. Tickets for users 2 and 5 (the 24 hour reminder is due).
--   * Sold Out Show       published, capacity 3, all 3 tickets sold (users 1, 3, 4).
--   * Paid Upcoming       published, in 20 days, PAID (General $15, VIP $40), no tickets sold: use it to try the Stripe test checkout.
--   * Artist Show / Cirque Night   artist-owned (artists "Art by Em" and "Queen City Cirque", at sample venues), in 12 and 16 days: they show on
--                         the artist profiles. Skipped when those artists don't exist.
-- Buyers are existing users 1 to 6 (user 2 is you/staff, users 1 and 3 can sign in locally). The sold tickets are real: they have signed QR codes
-- (when the API has its signing key). Paid sample orders use made-up payment ids ("pi_sample_..."), so they can't be refunded through Stripe.
--
-- Idempotent: events by path, orders by "SMP-" number, tickets by code, tiers by name are skipped when they exist. To refresh the "now" based
-- times, run 441_sample_event_activity_remove.sql and then this script again.
--
-- Run against the right database first and check which server you are on:
--   SELECT current_database(), inet_server_addr();
-- Needs 335_sample_venues.sql and the event scripts 420 to 427 and 440. NEVER run on production.

BEGIN;

DO $$
BEGIN
    IF to_regclass('public."CheckIns"') IS NULL OR to_regclass('public."UserNotifications"') IS NULL
       OR to_regclass('public."TicketPayments"') IS NULL OR to_regclass('public."EventHosts"') IS NULL THEN
        RAISE EXCEPTION 'Run the event scripts 420 to 427 and 440 first.';
    END IF;
END $$;

-- 1. Events (published, venue hosted)
INSERT INTO public."Events"
    ("Title", "Title_Plaintext", "Description", "Description_Plaintext", "PointOfContact", "Path", "VenueID", "ArtistID",
     "StartTime", "EndTime", "Doors", "MaxOccupancy", "MinimumAge", "Cost", "StatusID", "TimeZoneId", "CheckInWindowMinutes")
SELECT s.title, s.title, '<p>' || s.descr || '</p>', s.descr, 'sample-events@example.invalid', s.path, v."VenueID", NULL,
       s.start_at, s.start_at + s.hours * interval '1 hour', s.start_at - interval '30 minutes',
       s.capacity, 0, 0, 2, s.zone, 60
FROM (VALUES
    ('sample-activity-past-concert', 'Sample Midtown Music Club', 'Sample Past Concert', 'A sample concert that already happened. Not a real event.',
        ((CURRENT_DATE - 14 + time '20:00')::timestamp AT TIME ZONE 'UTC'), 3::numeric, 100, 'America/New_York'),
    ('sample-activity-past-workshop', 'Sample Peachtree Gallery', 'Sample Past Workshop', 'A sample workshop that already happened. Not a real event.',
        ((CURRENT_DATE - 30 + time '18:00')::timestamp AT TIME ZONE 'UTC'), 2::numeric, 20, 'America/New_York'),
    ('sample-activity-starting-soon', 'Sample Queen City Studio', 'Sample Starting Soon', 'A sample event that starts in 25 minutes. Not a real event.',
        date_trunc('minute', now() + interval '25 minutes'), 2::numeric, 30, NULL::text),
    ('sample-activity-tomorrow-show', 'Sample Harbor Lights Theater', 'Sample Tomorrow Show', 'A sample event that starts in about a day. Not a real event.',
        date_trunc('minute', now() + interval '23 hours 30 minutes'), 2::numeric, 60, NULL),
    ('sample-activity-sold-out-show', 'Sample Riverfront Art Space', 'Sample Sold Out Show', 'A sample event with no tickets left. Not a real event.',
        ((CURRENT_DATE + 9 + time '19:00')::timestamp AT TIME ZONE 'UTC'), 2::numeric, 3, 'America/New_York'),
    ('sample-activity-paid-upcoming', 'Sample Lakefront Pavilion', 'Sample Paid Upcoming', 'A sample paid event for trying the Stripe test checkout. Not a real event.',
        ((CURRENT_DATE + 20 + time '18:30')::timestamp AT TIME ZONE 'UTC'), 3::numeric, 80, 'America/New_York')
) AS s(path, venue, title, descr, start_at, hours, capacity, zone)
JOIN public."Venues" v ON lower(v."Name") = lower(s.venue)
WHERE NOT EXISTS (SELECT 1 FROM public."Events" e WHERE e."Path" = s.path);

-- 1b. Artist-owned events (shown on the artist's profile): "Art by Em" (user 2 manages it) and "Queen City Cirque" (users 3, 5 and 6)
INSERT INTO public."Events"
    ("Title", "Title_Plaintext", "Description", "Description_Plaintext", "PointOfContact", "Path", "VenueID", "ArtistID",
     "StartTime", "EndTime", "Doors", "MaxOccupancy", "MinimumAge", "Cost", "StatusID", "TimeZoneId", "CheckInWindowMinutes")
SELECT s.title, s.title, '<p>' || s.descr || '</p>', s.descr, 'sample-events@example.invalid', s.path, v."VenueID", a."ArtistID",
       s.start_at, s.start_at + s.hours * interval '1 hour', s.start_at - interval '30 minutes', s.capacity, 0, 0, 2, 'America/New_York', 60
FROM (VALUES
    ('sample-activity-artist-show', 'Sample Congress Avenue Gallery', 'Art by Em', 'Sample Art by Em Studio Show',
        'A sample show hosted by an artist, at a venue. Not a real event.',
        ((CURRENT_DATE + 12 + time '18:00')::timestamp AT TIME ZONE 'UTC'), 2::numeric, 40),
    ('sample-activity-cirque-night', 'Sample Orange Grove Theater', 'Queen City Cirque', 'Sample Queen City Cirque Night',
        'A sample circus night hosted by an artist, at a venue. Not a real event.',
        ((CURRENT_DATE + 16 + time '19:30')::timestamp AT TIME ZONE 'UTC'), 3::numeric, 120)
) AS s(path, venue, artist, title, descr, start_at, hours, capacity)
JOIN public."Venues" v ON lower(v."Name") = lower(s.venue)
JOIN public."Artists" a ON lower(a."Title") = lower(s.artist)
WHERE NOT EXISTS (SELECT 1 FROM public."Events" e WHERE e."Path" = s.path);

-- 2. Ticket tiers (prices in cents)
INSERT INTO public."EventTicketTypes" ("EventID", "Name", "Description", "PriceCents", "Quantity", "MaxPerOrder", "Visibility", "SortOrder")
SELECT e."EventID", t.name, t.descr, t.price, t.quantity, t.max_per_order, 0, t.sort_order
FROM (VALUES
    ('sample-activity-past-concert', 'General Admission', 'Standard entry.', 2000, 80, 4, 0),
    ('sample-activity-past-concert', 'VIP', 'Front row.', 5000, 20, 2, 1),
    ('sample-activity-past-workshop', 'General Admission', 'Standard entry.', 0, 20, 4, 0),
    ('sample-activity-starting-soon', 'General Admission', 'Standard entry.', 0, 30, 4, 0),
    ('sample-activity-tomorrow-show', 'General Admission', 'Standard entry.', 0, 40, 4, 0),
    ('sample-activity-sold-out-show', 'General Admission', 'The last of it.', 0, 3, 4, 0),
    ('sample-activity-paid-upcoming', 'General Admission', 'Paid: use Stripe test cards.', 1500, 60, 4, 0),
    ('sample-activity-paid-upcoming', 'VIP', 'Paid: use Stripe test cards.', 4000, 20, 2, 1),
    ('sample-activity-artist-show', 'General Admission', 'Free entry.', 0, 30, 4, 0),
    ('sample-activity-artist-show', 'Supporter', 'Paid: use Stripe test cards.', 1000, 10, 2, 1),
    ('sample-activity-cirque-night', 'General Admission', 'Standard entry.', 0, 100, 4, 0)
) AS t(path, name, descr, price, quantity, max_per_order, sort_order)
JOIN public."Events" e ON e."Path" = t.path
WHERE NOT EXISTS (SELECT 1 FROM public."EventTicketTypes" x WHERE x."EventID" = e."EventID" AND lower(x."Name") = lower(t.name));

-- 3. Roles on the "starting soon" event: user 3 Check-in (2), user 1 Read-only (1), user 4 Admin (4)
INSERT INTO public."EventHosts" ("EventID", "HostType", "HostID", "Role", "CreatedByUserID")
SELECT e."EventID", 'User', h.user_id, h.role, 2
FROM (VALUES (3, 2), (1, 1), (4, 4)) AS h(user_id, role)
JOIN public."Events" e ON e."Path" = 'sample-activity-starting-soon'
WHERE NOT EXISTS (SELECT 1 FROM public."EventHosts" x WHERE x."EventID" = e."EventID" AND x."HostType" = 'User' AND x."HostID" = h.user_id);

-- 4. Purchases. "statuses" has one entry per ticket: 0 active, 1 used (checked in), 2 refunded. "age" is days since the purchase.
CREATE TEMP TABLE _p (key text, path text, tier text, buyer int, statuses int[], age numeric, fail_ledger boolean) ON COMMIT DROP;
INSERT INTO _p VALUES
    ('C1', 'sample-activity-past-concert', 'General Admission', 3, ARRAY[1,1], 20, false),
    ('C2', 'sample-activity-past-concert', 'General Admission', 4, ARRAY[1],   19, false),
    ('C3', 'sample-activity-past-concert', 'VIP',               5, ARRAY[1],   18, false),
    ('C4', 'sample-activity-past-concert', 'General Admission', 1, ARRAY[0,0], 17, true),
    ('C5', 'sample-activity-past-concert', 'VIP',               6, ARRAY[2],   16, false),
    ('C6', 'sample-activity-past-concert', 'General Admission', 2, ARRAY[1],   15, false),
    ('W1', 'sample-activity-past-workshop', 'General Admission', 3, ARRAY[1],  35, false),
    ('W2', 'sample-activity-past-workshop', 'General Admission', 4, ARRAY[1,0], 34, false),
    ('W3', 'sample-activity-past-workshop', 'General Admission', 5, ARRAY[0],  33, false),
    ('S1', 'sample-activity-starting-soon', 'General Admission', 2, ARRAY[0,0], 2, false),
    ('S2', 'sample-activity-starting-soon', 'General Admission', 1, ARRAY[0],   1, false),
    ('T1', 'sample-activity-tomorrow-show', 'General Admission', 2, ARRAY[0],   1, false),
    ('T2', 'sample-activity-tomorrow-show', 'General Admission', 5, ARRAY[0,0], 1, false),
    ('O1', 'sample-activity-sold-out-show', 'General Admission', 1, ARRAY[0],   3, false),
    ('O2', 'sample-activity-sold-out-show', 'General Admission', 3, ARRAY[0],   3, false),
    ('O3', 'sample-activity-sold-out-show', 'General Admission', 4, ARRAY[0],   3, false);

CREATE TEMP TABLE _pj ON COMMIT DROP AS
SELECT p.*, e."EventID", e."VenueID", e."StartTime", e."Title_Plaintext" AS title, t."EventTicketTypeID" AS type_id, t."PriceCents" AS price,
       cardinality(p.statuses) AS qty, 'SMP-' || p.key AS order_number
FROM _p p
JOIN public."Events" e ON e."Path" = p.path
JOIN public."EventTicketTypes" t ON t."EventID" = e."EventID" AND lower(t."Name") = lower(p.tier);

INSERT INTO public.orders (user_id, order_number, stripe_payment_intent_id, total_cents, status, created_at)
SELECT j.buyer, j.order_number, CASE WHEN j.price > 0 THEN 'pi_sample_' || lower(j.key) END, j.price * j.qty, 'Completed', now() - j.age * interval '1 day'
FROM _pj j WHERE NOT EXISTS (SELECT 1 FROM public.orders o WHERE o.order_number = j.order_number);

INSERT INTO public.order_items (order_id, quantity, unit_price_cents, event_ticket_type_id)
SELECT o.id, j.qty, j.price, j.type_id
FROM _pj j JOIN public.orders o ON o.order_number = j.order_number
WHERE NOT EXISTS (SELECT 1 FROM public.order_items i WHERE i.order_id = o.id);

-- Tickets. The identifier follows the real format: date_time_eventcode_token (the token is the ticket code).
INSERT INTO public."EventTickets"
    ("EventID", "EventTicketTypeID", "OwnerUserID", "AttendeeName", "TicketCode", "Status", "UnitPriceCents", "OrderItemID", "CreatedAt", "TicketIdentifier")
SELECT j."EventID", j.type_id, j.buyer, COALESCE((SELECT u.name FROM public.users u WHERE u.id = j.buyer), 'Sample attendee ' || j.buyer),
       c.code, j.statuses[c.n], j.price, i.id, o.created_at,
       to_char(j."StartTime" AT TIME ZONE 'UTC', 'YYYYMMDD') || '_' || to_char(j."StartTime" AT TIME ZONE 'UTC', 'HH24MI') || '_'
         || left(trim(both '_' from regexp_replace(lower(j.path), '[^a-z0-9]+', '_', 'g')), 40) || '_' || c.code
FROM _pj j
JOIN public.orders o ON o.order_number = j.order_number
JOIN public.order_items i ON i.order_id = o.id
CROSS JOIN LATERAL (SELECT n, md5('sample-activity-' || j.key || '-' || n) AS code FROM generate_series(1, j.qty) AS n) c
WHERE NOT EXISTS (SELECT 1 FROM public."EventTickets" x WHERE x."TicketCode" = c.code);

-- Check-ins for the used tickets, spread over the hour before and after the start
INSERT INTO public."CheckIns" ("EventTicketID", "EventID", "StaffUserID", "DeviceInfo", "ScannedAt")
SELECT t."EventTicketID", t."EventID", 2, 'Sample scanner',
       e."StartTime" - interval '60 minutes' + (t."EventTicketID" % 5) * interval '25 minutes'
FROM public."EventTickets" t
JOIN public."Events" e ON e."EventID" = t."EventID"
WHERE t."Status" = 1 AND e."Path" LIKE 'sample-activity-%'
  AND NOT EXISTS (SELECT 1 FROM public."CheckIns" c WHERE c."EventTicketID" = t."EventTicketID");

-- Transactions: 6.5% platform fee, a processor fee of 2.9% + 30 cents on paid orders, and what was refunded
INSERT INTO public."EventTicketTransactions"
    ("OrderID", "OrderItemID", "EventID", "EventTicketTypeID", "Quantity", "GrossCents", "PlatformFeeCents", "ProcessorFeeCents", "NetCents",
     "OwnerType", "OwnerID", "RefundedQuantity", "RefundedCents", "CreatedAt")
SELECT o.id, i.id, j."EventID", j.type_id, j.qty, j.price * j.qty,
       round(j.price * j.qty * 0.065)::int,
       CASE WHEN j.price > 0 THEN round(j.price * j.qty * 0.029)::int + 30 ELSE 0 END,
       j.price * j.qty - round(j.price * j.qty * 0.065)::int - CASE WHEN j.price > 0 THEN round(j.price * j.qty * 0.029)::int + 30 ELSE 0 END,
       'Venue', j."VenueID",
       (SELECT count(*) FROM unnest(j.statuses) s WHERE s = 2)::int,
       (SELECT count(*) FROM unnest(j.statuses) s WHERE s = 2)::int * j.price,
       o.created_at
FROM _pj j
JOIN public.orders o ON o.order_number = j.order_number
JOIN public.order_items i ON i.order_id = o.id
WHERE NOT EXISTS (SELECT 1 FROM public."EventTicketTransactions" x WHERE x."OrderItemID" = i.id);

-- Payments for the paid orders. C4's ledger posting is marked failed so the staff report shows its warning.
INSERT INTO public."TicketPayments"
    ("UserID", "PaymentIntentID", "AmountCents", "Currency", "Status", "OrderID", "CreatedAt", "FulfilledAt", "LedgerStatus", "LedgerError", "LedgerAttempts")
SELECT j.buyer, 'pi_sample_' || lower(j.key), j.price * j.qty, 'usd', 1, o.id, o.created_at, o.created_at,
       CASE WHEN j.fail_ledger THEN 3 ELSE 2 END,
       CASE WHEN j.fail_ledger THEN 'Sample: the ledger was unavailable.' END,
       CASE WHEN j.fail_ledger THEN 1 ELSE 1 END
FROM _pj j JOIN public.orders o ON o.order_number = j.order_number
WHERE j.price > 0
  AND NOT EXISTS (SELECT 1 FROM public."TicketPayments" x WHERE x."PaymentIntentID" = 'pi_sample_' || lower(j.key));

-- Sold counts: tickets that are active or used
INSERT INTO public."EventTicketInventory" ("EventTicketTypeID", "OccurrenceID", "Sold", "Held")
SELECT t."EventTicketTypeID", NULL, count(*) FILTER (WHERE x."Status" IN (0, 1)), 0
FROM public."EventTicketTypes" t
JOIN public."Events" e ON e."EventID" = t."EventID" AND e."Path" LIKE 'sample-activity-%'
LEFT JOIN public."EventTickets" x ON x."EventTicketTypeID" = t."EventTicketTypeID"
GROUP BY t."EventTicketTypeID"
ON CONFLICT ("EventTicketTypeID", (COALESCE("OccurrenceID", 0))) DO UPDATE SET "Sold" = EXCLUDED."Sold";

UPDATE public."EventTicketTypes" t
SET "Sold" = (SELECT count(*) FROM public."EventTickets" x WHERE x."EventTicketTypeID" = t."EventTicketTypeID" AND x."Status" IN (0, 1))
WHERE t."EventID" IN (SELECT "EventID" FROM public."Events" WHERE "Path" LIKE 'sample-activity-%');

-- Purchase notifications for the upcoming events (the reminders are made by the API's reminder service)
INSERT INTO public."UserNotifications" ("UserID", "Kind", "EventID", "Title", "Body", "Url", "Priority", "DedupeKey", "CreatedAt")
SELECT j.buyer, 'TicketPurchased', j."EventID", 'Your tickets for ' || j.title,
       'You have ' || j.qty || ' ticket' || CASE WHEN j.qty = 1 THEN '' ELSE 's' END || ' for ' || j.title || '. Sample data.',
       '/tickets', 0, 'sample-activity:purchase:' || j.key, now() - j.age * interval '1 day'
FROM _pj j
WHERE j.path NOT LIKE 'sample-activity-past-%'
  AND NOT EXISTS (SELECT 1 FROM public."UserNotifications" n WHERE n."DedupeKey" = 'sample-activity:purchase:' || j.key);

COMMIT;
