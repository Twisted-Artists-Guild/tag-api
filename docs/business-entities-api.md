# Business entities API

A business entity is the real-world business that operates artists and venues (feature tag-web#250). This page covers the foundation
(tag-web#483); owners, employees, roles and artist/venue links follow in later stories.

## Database

Script `sql_scripts/442_business_entities.sql` (idempotent, run before deploying the API). `442_business_entities_remove.sql` drops the
tables and is for local development only.

| Table | Purpose |
|---|---|
| `CountryBusinessProfiles` | Business structures each country allows (`Country`, `StructureCode`, `Label`). |
| `CountryTaxIdTypes` | Tax identifier types per country, with a `ValidationRegex` and whether a province/state is needed. |
| `BusinessEntities` | Legal/public/DBA names, country, state, structure, tax classification, registration number, formation date, status, creator. |
| `BusinessTaxIds` | One identifier per business, type and region. The value is **encrypted**; `LastFour` is kept for masked display. |

The script seeds the United States (Sole Proprietorship, Partnership, LLC, C-Corporation, S-Corporation, Cooperative, Nonprofit
Corporation, Other; EIN, TIN) and Canada (Sole Proprietorship, Partnership, Corporation (Federal), Corporation (Provincial),
Cooperative, Nonprofit Corporation, Other; BN, GST/HST, provincial registrations).

### Adding a country

Insert rows into `CountryBusinessProfiles` and `CountryTaxIdTypes`. No code or schema change is needed. Regex patterns are evaluated
with a 100 ms timeout and an invalid pattern fails validation instead of throwing.

## Endpoint

`GET /api/Business/profiles` (signed in): every active country with its `structures` (`code`, `label`) and `taxIdTypes`
(`code`, `label`, `example`, `requiresRegion`). The business forms are built from this.

## Rules for later stories

- `BusinessValidator.Validate` checks country, structure, status, lengths and tax identifiers against the profile tables.
- `BusinessTaxIdProtector` encrypts tax identifiers with ASP.NET Data Protection. Never log a tax identifier or return the decrypted
  value to someone who cannot manage the business.
- `BusinessAccess.CanManageAsync`: staff (`Users.Moderator`) or the creator. Ownership and employment never grant access by
  themselves; administrator roles are added with the people story.
