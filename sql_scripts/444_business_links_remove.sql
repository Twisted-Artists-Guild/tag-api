-- Reverses 444_business_links.sql. LOCAL / DEVELOPMENT ONLY: it drops the link tables and all their data.
-- Never run against a shared or production database without explicit approval.

BEGIN;

DROP TABLE IF EXISTS public."BusinessEntityVenues";
DROP TABLE IF EXISTS public."BusinessEntityArtists";

COMMIT;
