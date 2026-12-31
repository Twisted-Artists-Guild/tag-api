-- Reverses 450_user_last_seen.sql. LOCAL / DEVELOPMENT ONLY: it drops the column and every member's last seen time.
-- Never run against a shared or production database without explicit approval.

BEGIN;

ALTER TABLE public."Users" DROP COLUMN IF EXISTS "LastSeenAt";

COMMIT;
