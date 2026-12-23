-- Reverses 447_user_favorites.sql. LOCAL / DEVELOPMENT ONLY: it drops the favorites table and all its data.
-- Never run against a shared or production database without explicit approval.

BEGIN;

DROP TABLE IF EXISTS public."UserFavorites";

COMMIT;
