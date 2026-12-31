-- Story tag-web#535 (feature #265): presence (last seen) of members.
-- "LastSeenAt" is when the member's browser last sent a heartbeat. A member counts as online when it is within the last 5 minutes. It is
-- written at most once a minute per member, and only accepted friends can read it (through api/friends).
-- Idempotent: safe to re-run. No existing data is changed (the column is NULL until the first heartbeat).
--
-- Run against the right database first and check which server you are on:
--   SELECT current_database(), inet_server_addr();

BEGIN;

ALTER TABLE public."Users" ADD COLUMN IF NOT EXISTS "LastSeenAt" timestamp with time zone NULL;

COMMIT;
