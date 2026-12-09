-- Reverses 442_business_entities.sql. LOCAL / DEVELOPMENT ONLY: it drops the business tables and all their data.
-- Never run against a shared or production database without explicit approval.

BEGIN;

DROP TABLE IF EXISTS public."BusinessTaxIds";
DROP TABLE IF EXISTS public."BusinessEntities";
DROP TABLE IF EXISTS public."CountryTaxIdTypes";
DROP TABLE IF EXISTS public."CountryBusinessProfiles";

COMMIT;
