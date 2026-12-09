-- Takes out the sample events added by 424_sample_events.sql (every event whose path starts with "sample-event-"), together with
-- anything made for them: ticket tiers, dates, hosts, holds, carts lines, sold tickets, ticket transactions, and the ticket
-- orders of people who tried them. Orders that also contain other things are kept (only their ticket lines go).
-- Safe to run again; it does nothing when there are no sample events.
--
-- Run against the right database first and check which server you are on:
--   SELECT current_database(), inet_server_addr();

BEGIN;

CREATE TEMP TABLE _sample_events ON COMMIT DROP AS
    SELECT "EventID" FROM public."Events" WHERE "Path" LIKE 'sample-event-%';

CREATE TEMP TABLE _sample_types ON COMMIT DROP AS
    SELECT "EventTicketTypeID" FROM public."EventTicketTypes" WHERE "EventID" IN (SELECT "EventID" FROM _sample_events);

CREATE TEMP TABLE _sample_orders ON COMMIT DROP AS
    SELECT DISTINCT order_id FROM public.order_items WHERE event_ticket_type_id IN (SELECT "EventTicketTypeID" FROM _sample_types);

DELETE FROM public."EventTicketTransactions" WHERE "EventID" IN (SELECT "EventID" FROM _sample_events);

-- Added with stories #426, #427 and #440; skipped when those tables don't exist yet.
DO $$
BEGIN
    IF to_regclass('public."CheckIns"') IS NOT NULL THEN
        DELETE FROM public."CheckIns" WHERE "EventID" IN (SELECT "EventID" FROM _sample_events);
    END IF;
    IF to_regclass('public."TicketPayments"') IS NOT NULL THEN
        DELETE FROM public."TicketPayments" WHERE "OrderID" IN (SELECT order_id FROM _sample_orders);
    END IF;
END $$;
DELETE FROM public."EventTickets" WHERE "EventID" IN (SELECT "EventID" FROM _sample_events);
DELETE FROM public.order_items WHERE event_ticket_type_id IN (SELECT "EventTicketTypeID" FROM _sample_types);
DELETE FROM public.orders o WHERE o.id IN (SELECT order_id FROM _sample_orders)
    AND NOT EXISTS (SELECT 1 FROM public.order_items i WHERE i.order_id = o.id);

-- Holds, inventory and cart lines go with their ticket types, dates and hosts go with the event.
DELETE FROM public."EventTicketTypes" WHERE "EventTicketTypeID" IN (SELECT "EventTicketTypeID" FROM _sample_types);
DELETE FROM public."Events" WHERE "EventID" IN (SELECT "EventID" FROM _sample_events);

COMMIT;
