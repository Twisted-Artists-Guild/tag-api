-- Story tag-web#527 (feature #142): remove the old, unused favorites table.
-- "Linker_UserFavorites" (artist plus listing only) was never used and is replaced by "UserFavorites" (script 447).
-- It is dropped ONLY when it is empty. If it holds rows it is kept and a notice is printed, so no data is ever lost.
-- Idempotent: safe to re-run (nothing happens once the table is gone).
--
-- Run against the right database first and check which server you are on:
--   SELECT current_database(), inet_server_addr();

BEGIN;

DO $$
DECLARE
    row_count bigint;
BEGIN
    IF to_regclass('public."Linker_UserFavorites"') IS NULL THEN
        RAISE NOTICE 'Linker_UserFavorites does not exist; nothing to do.';
        RETURN;
    END IF;

    EXECUTE 'SELECT count(*) FROM public."Linker_UserFavorites"' INTO row_count;
    IF row_count = 0 THEN
        DROP TABLE public."Linker_UserFavorites";
        RAISE NOTICE 'Dropped the empty table Linker_UserFavorites.';
    ELSE
        RAISE NOTICE 'Linker_UserFavorites holds % rows; it was kept. Review them before dropping it by hand.', row_count;
    END IF;
END $$;

COMMIT;
