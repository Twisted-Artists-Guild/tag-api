-- Reverses 446_business_payment_info.sql. LOCAL / DEVELOPMENT ONLY: it drops the payment columns and the data in them.
-- Never run against a shared or production database without explicit approval.

BEGIN;

ALTER TABLE public."BusinessEntities" DROP CONSTRAINT IF EXISTS "FK_BusinessEntities_PaymentRecipientPerson";
ALTER TABLE public."BusinessEntities" DROP COLUMN IF EXISTS "PaymentRecipientPersonID";
ALTER TABLE public."BusinessEntities" DROP COLUMN IF EXISTS "SettlementCurrency";
ALTER TABLE public."BusinessEntities" DROP COLUMN IF EXISTS "PreferredPaymentMethod";
ALTER TABLE public."BusinessEntities" DROP COLUMN IF EXISTS "PayeeType";
ALTER TABLE public."BusinessEntities" DROP COLUMN IF EXISTS "PayeeName";

COMMIT;
