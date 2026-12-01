-- Story #425 (tag-web): ticket identifier for signed QR codes
-- "EventTickets" gain "TicketIdentifier": the printed identifier (event date, time, readable event code and the ticket's
-- random token, e.g. 20260811_1700_my_class_<token>). Tickets issued before this script get theirs filled in here.
-- Idempotent: safe to re-run. Only tickets without an identifier are changed.
--
-- Run against the right database first and check which server you are on:
--   SELECT current_database(), inet_server_addr();

BEGIN;

ALTER TABLE public."EventTickets" ADD COLUMN IF NOT EXISTS "TicketIdentifier" character varying(120) NULL;

UPDATE public."EventTickets" t
SET "TicketIdentifier" =
        to_char((COALESCE((SELECT o."StartTime" FROM public."EventOccurrences" o WHERE o."EventOccurrenceID" = t."OccurrenceID"), e."StartTime") AT TIME ZONE 'UTC'), 'YYYYMMDD_HH24MI') || '_' ||
        COALESCE(NULLIF(left(trim(both '_' from regexp_replace(lower(e."Path"), '[^a-z0-9]+', '_', 'g')), 40), ''), 'event') ||
        '_' || t."TicketCode"
FROM public."Events" e
WHERE e."EventID" = t."EventID" AND t."TicketIdentifier" IS NULL;

CREATE UNIQUE INDEX IF NOT EXISTS "IX_EventTickets_TicketIdentifier"
    ON public."EventTickets" ("TicketIdentifier");

COMMIT;
