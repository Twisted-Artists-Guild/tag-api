-- Sample events for trying out events, ticket types, recurring dates and free ticket checkout (stories #420 to #424).
-- Adds 6 sample events at the sample venues from 335_sample_venues.sql, hosted by the venue (no artist). Every path starts with
-- "sample-event-" and every description says it is not a real event. Dates are relative to the day you run this, so the
-- events are always upcoming:
--   * Open Mic Night           published, one-time, three free tiers (one hidden to the public)
--   * Weekly Pottery Class     published, every Wednesday for 4 dates (2nd cancelled, 3rd capped at 5 seats)
--   * Spring Gala Night        published, two PAID tiers (shown as "coming soon") and one free tier
--   * Early Access Show        published, but ticket sales open in 3 days (not on sale yet)
--   * Draft Workshop           a draft: must NOT show publicly
--   * Cancelled Meetup         cancelled
-- Idempotent: an event whose path exists, a tier whose name exists on the event, and a date that exists are skipped.
-- A sample venue that is missing (or not found by name) just means its event is skipped.
--
-- Run against the right database first and check which server you are on:
--   SELECT current_database(), inet_server_addr();
--
-- Needs 335_sample_venues.sql and the event scripts 420 to 424 to have been run first.
-- To take these events out again (including any tickets bought for them), run 424_sample_events_remove.sql.

BEGIN;

DO $$
BEGIN
    IF to_regclass('public."EventTicketTypes"') IS NULL OR to_regclass('public."EventOccurrences"') IS NULL
       OR to_regclass('public."EventTicketInventory"') IS NULL THEN
        RAISE EXCEPTION 'Run the event scripts 420 to 424 first.';
    END IF;
END $$;

-- 1. The events. Times are wall-clock labelled UTC, like every event time on the site.
INSERT INTO public."Events"
    ("Title", "Title_Plaintext", "Description", "Description_Plaintext", "PointOfContact", "Path", "VenueID", "ArtistID",
     "StartTime", "EndTime", "Doors", "MaxOccupancy", "MinimumAge", "Cost", "StatusID", "TimeZoneId", "SalesStart",
     "CheckInWindowMinutes", "RecurrenceRule")
SELECT s.title, s.title, '<p>' || s.descr || '</p>', s.descr, 'sample-events@example.invalid', s.path, v."VenueID", NULL,
       (s.start_local AT TIME ZONE 'UTC'),
       ((s.start_local + s.hours * interval '1 hour') AT TIME ZONE 'UTC'),
       ((s.start_local - interval '30 minutes') AT TIME ZONE 'UTC'),
       s.capacity, s.min_age, 0, s.status, 'America/New_York', s.sales_start, 60, s.rule
FROM (VALUES
    ('sample-event-open-mic-night', 'Sample Midtown Music Club', 'Sample Open Mic Night',
        'A sample open mic night for trying out tickets. Not a real event.',
        (CURRENT_DATE + 10 + time '19:00')::timestamp, 3::numeric, 50, 0, 2, NULL::timestamptz, NULL::text),
    ('sample-event-weekly-pottery-class', 'Sample Peachtree Gallery', 'Sample Weekly Pottery Class',
        'A sample class that repeats every Wednesday. Not a real event.',
        (CURRENT_DATE + 7 + ((3 - EXTRACT(DOW FROM CURRENT_DATE)::int + 7) % 7) + time '18:00')::timestamp, 2::numeric, 12, 0, 2, NULL::timestamptz,
        '{"Frequency":"Weekly","Interval":1,"DaysOfWeek":["Wednesday"],"NthWeekday":null,"Until":null,"Count":4}'),
    ('sample-event-spring-gala-night', 'Sample Harbor Lights Theater', 'Sample Spring Gala Night',
        'A sample gala with paid and free tickets. Not a real event.',
        (CURRENT_DATE + 30 + time '20:00')::timestamp, 4::numeric, 100, 21, 2, NULL::timestamptz, NULL::text),
    ('sample-event-early-access-show', 'Sample Riverfront Art Space', 'Sample Early Access Show',
        'A sample show whose ticket sales open in three days. Not a real event.',
        (CURRENT_DATE + 21 + time '19:30')::timestamp, 2::numeric, 40, 0, 2, now() + interval '3 days', NULL::text),
    ('sample-event-draft-workshop', 'Sample Lakefront Pavilion', 'Sample Draft Workshop',
        'A sample draft that must not show publicly. Not a real event.',
        (CURRENT_DATE + 14 + time '10:00')::timestamp, 3::numeric, 20, 0, 0, NULL::timestamptz, NULL::text),
    ('sample-event-cancelled-meetup', 'Sample Queen City Studio', 'Sample Cancelled Meetup',
        'A sample cancelled event. Not a real event.',
        (CURRENT_DATE + 12 + time '17:00')::timestamp, 2::numeric, 25, 0, 4, NULL::timestamptz, NULL::text)
) AS s(path, venue, title, descr, start_local, hours, capacity, min_age, status, sales_start, rule)
JOIN public."Venues" v ON lower(v."Name") = lower(s.venue)
WHERE NOT EXISTS (SELECT 1 FROM public."Events" e WHERE e."Path" = s.path);

-- 2. Ticket tiers. Prices are in cents; give a quantity or a percent of the capacity, never both. Visibility 0 Public, 1 Hidden.
INSERT INTO public."EventTicketTypes"
    ("EventID", "Name", "Description", "PriceCents", "Quantity", "Percent", "MaxPerOrder", "Visibility", "SortOrder")
SELECT e."EventID", t.name, t.descr, t.price_cents, t.quantity, t.percent, t.max_per_order, t.visibility, t.sort_order
FROM (VALUES
    ('sample-event-open-mic-night', 'General Admission', 'Standard entry.', 0, 30, NULL::integer, 4, 0, 0),
    ('sample-event-open-mic-night', 'VIP', 'Front row seats.', 0, 10, NULL, 2, 0, 1),
    ('sample-event-open-mic-night', 'Member Exclusive', 'Hidden from the public page.', 0, 5, NULL, 2, 1, 2),
    ('sample-event-weekly-pottery-class', 'Student', 'Half the seats, for students.', 0, NULL, 50, 2, 0, 0),
    ('sample-event-weekly-pottery-class', 'General Admission', 'Standard entry.', 0, 6, NULL, 2, 0, 1),
    ('sample-event-spring-gala-night', 'General Admission', 'Paid: shown as coming soon.', 2500, 60, NULL, 4, 0, 0),
    ('sample-event-spring-gala-night', 'VIP', 'Paid: shown as coming soon.', 7500, 20, NULL, 2, 0, 1),
    ('sample-event-spring-gala-night', 'Friends of the Gala', 'Free tickets for friends.', 0, 10, NULL, 2, 0, 2),
    ('sample-event-early-access-show', 'General Admission', 'Not on sale until sales open.', 0, 30, NULL, 4, 0, 0),
    ('sample-event-draft-workshop', 'General Admission', 'Draft event.', 0, 10, NULL, 2, 0, 0),
    ('sample-event-cancelled-meetup', 'General Admission', 'Cancelled event.', 0, 10, NULL, 2, 0, 0)
) AS t(path, name, descr, price_cents, quantity, percent, max_per_order, visibility, sort_order)
JOIN public."Events" e ON e."Path" = t.path
WHERE NOT EXISTS (
    SELECT 1 FROM public."EventTicketTypes" x
    WHERE x."EventID" = e."EventID" AND lower(x."Name") = lower(t.name));

-- 3. The four Wednesdays of the pottery class. The 2nd date is cancelled and the 3rd has only 5 seats.
INSERT INTO public."EventOccurrences"
    ("EventID", "OriginalStart", "StartTime", "EndTime", "Doors", "StartUtc", "Status", "IsModified", "CapacityOverride")
SELECT e."EventID",
       (((e."StartTime" AT TIME ZONE 'UTC') + n * interval '7 days') AT TIME ZONE 'UTC'),
       (((e."StartTime" AT TIME ZONE 'UTC') + n * interval '7 days') AT TIME ZONE 'UTC'),
       (((e."EndTime" AT TIME ZONE 'UTC') + n * interval '7 days') AT TIME ZONE 'UTC'),
       (((e."Doors" AT TIME ZONE 'UTC') + n * interval '7 days') AT TIME ZONE 'UTC'),
       (((e."StartTime" AT TIME ZONE 'UTC') + n * interval '7 days') AT TIME ZONE 'America/New_York'),
       CASE WHEN n = 1 THEN 1 ELSE 0 END,
       n IN (1, 2),
       CASE WHEN n = 2 THEN 5 ELSE NULL END
FROM public."Events" e
CROSS JOIN generate_series(0, 3) AS n
WHERE e."Path" = 'sample-event-weekly-pottery-class'
  AND NOT EXISTS (
      SELECT 1 FROM public."EventOccurrences" o
      WHERE o."EventID" = e."EventID"
        AND o."OriginalStart" = (((e."StartTime" AT TIME ZONE 'UTC') + n * interval '7 days') AT TIME ZONE 'UTC'));

COMMIT;
