-- Takes out the sample activity added by 441_sample_event_activity.sql: every event whose path starts with "sample-activity-" together with its
-- ticket tiers, hosts, tickets, check-ins, notifications, orders ("SMP-" numbers), payments, transactions and sold counts.
-- Safe to run again; it does nothing when there is nothing to remove. Does NOT touch the "sample-event-" events from 424_sample_events.sql.
--
-- Run against the right database first and check which server you are on:
--   SELECT current_database(), inet_server_addr();

BEGIN;

CREATE TEMP TABLE _act_events ON COMMIT DROP AS
    SELECT "EventID" FROM public."Events" WHERE "Path" LIKE 'sample-activity-%';

CREATE TEMP TABLE _act_orders ON COMMIT DROP AS
    SELECT id FROM public.orders WHERE order_number LIKE 'SMP-%';

DELETE FROM public."CheckIns" WHERE "EventID" IN (SELECT "EventID" FROM _act_events);
DELETE FROM public."UserNotifications" WHERE "EventID" IN (SELECT "EventID" FROM _act_events) OR "DedupeKey" LIKE 'sample-activity:%';
DELETE FROM public."TicketPayments" WHERE "OrderID" IN (SELECT id FROM _act_orders) OR "PaymentIntentID" LIKE 'pi_sample_%';
DELETE FROM public."EventTicketTransactions" WHERE "EventID" IN (SELECT "EventID" FROM _act_events);
DELETE FROM public."EventTickets" WHERE "EventID" IN (SELECT "EventID" FROM _act_events);
DELETE FROM public.order_items WHERE order_id IN (SELECT id FROM _act_orders);
DELETE FROM public.orders WHERE id IN (SELECT id FROM _act_orders);
DELETE FROM public."EventTicketInventory" WHERE "EventTicketTypeID" IN (SELECT "EventTicketTypeID" FROM public."EventTicketTypes" WHERE "EventID" IN (SELECT "EventID" FROM _act_events));
DELETE FROM public."EventTicketHolds" WHERE "EventTicketTypeID" IN (SELECT "EventTicketTypeID" FROM public."EventTicketTypes" WHERE "EventID" IN (SELECT "EventID" FROM _act_events));
DELETE FROM public."EventTicketTypes" WHERE "EventID" IN (SELECT "EventID" FROM _act_events);
DELETE FROM public."Events" WHERE "EventID" IN (SELECT "EventID" FROM _act_events);

COMMIT;
