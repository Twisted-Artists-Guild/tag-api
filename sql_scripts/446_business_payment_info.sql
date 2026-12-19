-- Story tag-web#493 (feature #250): payment information of a business.
-- Who gets paid and how: payee name, payee type (Individual or Business), preferred payment method, preferred settlement currency,
-- and the owner designated to receive payments ("PaymentRecipientPersonID", a person of the same business; the API checks that
-- the person is an owner). Bank account details are NOT stored here; they belong to the existing financial subsystem.
-- Idempotent: safe to re-run. No existing data is changed (new columns are NULL).
--
-- Run against the right database first and check which server you are on:
--   SELECT current_database(), inet_server_addr();

BEGIN;

ALTER TABLE public."BusinessEntities" ADD COLUMN IF NOT EXISTS "PayeeName" character varying(200) NULL;
ALTER TABLE public."BusinessEntities" ADD COLUMN IF NOT EXISTS "PayeeType" character varying(20) NULL;
ALTER TABLE public."BusinessEntities" ADD COLUMN IF NOT EXISTS "PreferredPaymentMethod" character varying(30) NULL;
ALTER TABLE public."BusinessEntities" ADD COLUMN IF NOT EXISTS "SettlementCurrency" character varying(3) NULL;
ALTER TABLE public."BusinessEntities" ADD COLUMN IF NOT EXISTS "PaymentRecipientPersonID" integer NULL;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'FK_BusinessEntities_PaymentRecipientPerson') THEN
        ALTER TABLE public."BusinessEntities"
            ADD CONSTRAINT "FK_BusinessEntities_PaymentRecipientPerson"
            FOREIGN KEY ("PaymentRecipientPersonID") REFERENCES public."BusinessPeople" ("BusinessPersonID") ON DELETE SET NULL;
    END IF;
END $$;

COMMIT;
