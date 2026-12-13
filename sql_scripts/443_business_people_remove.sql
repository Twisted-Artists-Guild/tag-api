-- Reverses 443_business_people.sql. LOCAL / DEVELOPMENT ONLY: it drops the business people tables and all their data.
-- Never run against a shared or production database without explicit approval.

BEGIN;

DROP TABLE IF EXISTS public."BusinessRoles";
DROP TABLE IF EXISTS public."BusinessEmployments";
DROP TABLE IF EXISTS public."BusinessOwnerships";
DROP TABLE IF EXISTS public."BusinessPeople";

COMMIT;
