-- Reverses 449_friendships.sql. LOCAL / DEVELOPMENT ONLY: it drops the friendships table and all its data.
-- Never run against a shared or production database without explicit approval.

BEGIN;

DROP TABLE IF EXISTS public."Friendships";

COMMIT;
