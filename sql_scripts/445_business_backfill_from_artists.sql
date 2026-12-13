-- DATA SCRIPT, NOT A SCHEMA CHANGE. Story tag-web#486 (feature #250): create one business per artist that already has the old
-- free-text "BusinessEntityType", and link it to that artist. Needs 442 and 444 applied first.
-- Run it only when you mean to, and check which server you are on first:
--   SELECT current_database(), inet_server_addr();
--
-- Rules:
--  * Only artists with a non-empty BusinessEntityType, with no business link yet, and with a user linked in "Linker_UserToArtist".
--    The business is created by that user (an Owner if there is one, otherwise the first linked user).
--  * Country comes from "Artists"."Country": empty, US or United States gives US; Canada gives CA; anything else is skipped.
--  * Structure: sole-proprietorship, partnership, nonprofit map directly. llc maps to LLC for US. Everything else, including the
--    ambiguous "corporation" and LLC in Canada, maps to OTHER so nobody is given a tax classification they did not choose.
--  * Legal and public name are the artist title. Nothing is written to the old columns, which stay as they are.
-- Idempotent: an artist that already has a business link is skipped. Links made here have Source = 'backfill', which is what
-- 445_business_backfill_from_artists_remove.sql uses to undo them.

BEGIN;

DO $$
DECLARE
    rec record;
    businessId integer;
    countryCode character varying(2);
    structure character varying(40);
BEGIN
    FOR rec IN
        SELECT a."ArtistID", a."Title", a."BusinessEntityType", a."Country", a."StateOrProvince",
               (SELECT l."UserID" FROM public."Linker_UserToArtist" l
                 WHERE l."ArtistID" = a."ArtistID"
                 ORDER BY (l."Role" = 'Owner') DESC, l."Linker_UserToArtistID" LIMIT 1) AS "OwnerUserID"
          FROM public."Artists" a
         WHERE btrim(coalesce(a."BusinessEntityType", '')) <> ''
           AND NOT EXISTS (SELECT 1 FROM public."BusinessEntityArtists" x WHERE x."ArtistID" = a."ArtistID")
    LOOP
        CONTINUE WHEN rec."OwnerUserID" IS NULL;

        countryCode := CASE
            WHEN upper(btrim(coalesce(rec."Country", ''))) IN ('', 'US', 'USA', 'UNITED STATES', 'UNITED STATES OF AMERICA') THEN 'US'
            WHEN upper(btrim(rec."Country")) IN ('CA', 'CAN', 'CANADA') THEN 'CA'
            ELSE NULL
        END;
        CONTINUE WHEN countryCode IS NULL;

        structure := CASE lower(btrim(rec."BusinessEntityType"))
            WHEN 'sole-proprietorship' THEN 'SOLE_PROPRIETORSHIP'
            WHEN 'partnership' THEN 'PARTNERSHIP'
            WHEN 'nonprofit' THEN 'NONPROFIT_CORPORATION'
            WHEN 'llc' THEN CASE WHEN countryCode = 'US' THEN 'LLC' ELSE 'OTHER' END
            ELSE 'OTHER'
        END;

        INSERT INTO public."BusinessEntities"
            ("LegalName", "PublicName", "Country", "StateOrProvince", "StructureCode", "Status", "CreatedByUserID")
        VALUES
            (left(rec."Title", 200), left(rec."Title", 200), countryCode, left(nullif(btrim(coalesce(rec."StateOrProvince", '')), ''), 100),
             structure, 'Active', rec."OwnerUserID")
        RETURNING "BusinessEntityID" INTO businessId;

        INSERT INTO public."BusinessEntityArtists" ("BusinessEntityID", "ArtistID", "LinkedByUserID", "Source")
        VALUES (businessId, rec."ArtistID", rec."OwnerUserID", 'backfill');
    END LOOP;
END $$;

COMMIT;
