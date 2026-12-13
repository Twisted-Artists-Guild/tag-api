-- Undoes 445_business_backfill_from_artists.sql: deletes the businesses it created, found through links with Source = 'backfill'.
-- Businesses people created themselves are not touched, and a backfilled business that has since been linked to anything else is
-- kept. LOCAL / DEVELOPMENT ONLY unless you have explicitly approved it: it deletes rows.

BEGIN;

DELETE FROM public."BusinessEntities" b
 WHERE EXISTS (SELECT 1 FROM public."BusinessEntityArtists" x WHERE x."BusinessEntityID" = b."BusinessEntityID" AND x."Source" = 'backfill')
   AND NOT EXISTS (SELECT 1 FROM public."BusinessEntityArtists" x WHERE x."BusinessEntityID" = b."BusinessEntityID" AND x."Source" IS DISTINCT FROM 'backfill')
   AND NOT EXISTS (SELECT 1 FROM public."BusinessEntityVenues" v WHERE v."BusinessEntityID" = b."BusinessEntityID")
   AND NOT EXISTS (SELECT 1 FROM public."BusinessPeople" p WHERE p."BusinessEntityID" = b."BusinessEntityID");

COMMIT;
