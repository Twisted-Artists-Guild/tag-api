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

## Endpoints

`GET /api/Business/profiles` (signed in): every active country with its `structures` (`code`, `label`) and `taxIdTypes`
(`code`, `label`, `example`, `requiresRegion`). The business forms are built from this.

Business endpoints (signed in; the caller always comes from the token):

| Endpoint | Behavior |
|---|---|
| `GET /api/Business` | The businesses the caller created (max 200), tax identifiers masked. |
| `GET /api/Business/{id}` | One business. 404 unless the caller is staff or its creator. |
| `POST /api/Business` | Create. The caller becomes the creator and first manager. 400 with `{ message }` when validation fails. |
| `PUT /api/Business/{id}` | Update. Tax identifiers sent replace the stored list: an entry with no `value` keeps the stored value, an omitted one is removed. |

Tax identifiers are returned as `typeCode`, `region` and `lastFour` only; the full value is never returned. Formation date must be
between 1800 and today.

## Rules for later stories

- `BusinessValidator.Validate` checks country, structure, status, lengths and tax identifiers against the profile tables.
- `BusinessTaxIdProtector` encrypts tax identifiers with ASP.NET Data Protection. Never log a tax identifier or return the decrypted
  value to someone who cannot manage the business.
- `BusinessAccess.CanManageAsync`: staff (`Users.Moderator`), the creator, or a TAG member holding the `ADMINISTRATOR` role on the
  business. Ownership and employment never grant access by themselves.

## People (tag-web#485)

Script `sql_scripts/443_business_people.sql` (idempotent; `443_business_people_remove.sql` is local only) adds:

| Table | Purpose |
|---|---|
| `BusinessPeople` | A person of one business: a TAG member (`UserID`) or an external contact (`DisplayName`, `Email`, `Phone`). A member appears once per business. |
| `BusinessOwnerships` | Role, optional `OwnershipPercent` (0 to 100), `EffectiveDate`, optional `EndDate`. |
| `BusinessEmployments` | `Status` (Active, Inactive, Pending, Former), `JobTitle`, `HireDate`, `EndDate`. |
| `BusinessRoles` | Administrative roles by code, one row per role. |

Ownership, employment and roles are independent rows of the same person, so one person can hold all three. Roles, statuses and job
titles are text, so new values need no schema change. The `ExternalContacts` table of the issue is `BusinessPeople` with no `UserID`.

Endpoints, all under `api/Business/{businessId}/people` and only for people who can manage the business (others get 404; the
caller always comes from the token):

| Endpoint | Behavior |
|---|---|
| `GET` | People with ownerships, employments and roles, plus the allowed ownership roles, employment statuses and role codes. |
| `POST` | Add a member (`{ userId }`) or an external contact (`{ displayName, email, phone }`). A member can be added once. |
| `PUT /{personId}` | Edit an external contact. Members' details come from their account. |
| `DELETE /{personId}` | Remove a person and everything attached to them. |
| `POST /{personId}/ownerships`, `PUT` and `DELETE /{personId}/ownerships/{id}` | Ownership role, optional percent, dates. |
| `POST /{personId}/employments`, `PUT` and `DELETE /{personId}/employments/{id}` | Status, job title, dates. |
| `PUT /{personId}/roles` | Replace the roles with `{ roles: [...] }`. Only members can be `ADMINISTRATOR`. |

Rules: the ownership percentages of **active** ownerships (no end date, or an end date not yet passed) of one business cannot add up
to more than 100; end dates cannot precede start dates; email and phone are format checked. Members are shown by username only, never
by email or phone. `GET /api/Business` also lists businesses the caller administers.

Ownership roles: Business Owner, Partner, Shareholder, Member, Managing Member, Corporate Officer. Role codes: ADMINISTRATOR, MANAGER,
AUTHORIZED_REPRESENTATIVE, OFFICER, DIRECTOR, CONTRACTOR, EMPLOYEE, BOOKING_MANAGER, VENUE_MANAGER, FINANCIAL_MANAGER, OTHER.
