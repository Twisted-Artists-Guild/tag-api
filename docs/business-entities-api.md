# Business entities API

A business entity is the real-world business that operates artists and venues (feature tag-web#250). This page documents the whole
feature on the API side: the foundation (tag-web#483) and business endpoints (#484), people (#485), artist and venue links (#486),
payment information (#493) and hardening (#494).

For what the website does and a step-by-step manual test guide for every function, see `docs/businesses.md` in the **tag-web** repo.

## Scripts at a glance

Run these on the database before deploying the API. All are idempotent except where noted.

| Script | Purpose |
|---|---|
| `442_business_entities.sql` | Country profiles, tax ID types, businesses, tax IDs. Seeds US and Canada. |
| `443_business_people.sql` | People, ownerships, employments, roles. |
| `444_business_links.sql` | Business to artist and business to venue links. |
| `445_business_backfill_from_artists.sql` | **Data script**, optional: creates a business per artist with the old `BusinessEntityType`. |
| `446_business_payment_info.sql` | Payment columns on businesses. |

Each has a matching `_remove.sql` for local development only. Never run those, or 445, against a shared database without approval.

## Testing the API

- Unit tests (EF InMemory): `cd tag-web-api\tag-web-api\tests; dotnet test -c Release --filter "FullyQualifiedName~Business"`. Files:
  `32_BusinessEntityTests.cs` (validation, create and update, tax IDs, payment), `33_BusinessPeopleTests.cs` (people, ownership cap,
  roles, access), `34_BusinessLinksTests.cs` (links), `35_BusinessAccessTests.cs` (tax ID reveal and audit, staff list, 401 and 404 on every endpoint).
- Manual checks against the database after using the website: see the SQL checks in each test of the web guide (tax IDs stored encrypted,
  audit rows in `Logs`, link rows with `Source = 'backfill'`).
- Endpoints can be tried in a signed-in browser: GET addresses such as `/api/Business/profiles` work from the address bar; for POST, PUT and
  DELETE use the website or the browser developer tools.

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

## Links to artists and venues (tag-web#486)

Script `sql_scripts/444_business_links.sql` (idempotent; `444_business_links_remove.sql` is local only) adds `BusinessEntityArtists` and
`BusinessEntityVenues`: many to many, unique per pair, cascade-deleted with the business, artist or venue. `Source` is NULL for links
people make and `'backfill'` for links made by script 445.

| Endpoint | Behavior |
|---|---|
| `GET /api/Business/{businessId}/links` | Artists (`artistId`, `title`, `path`) and venues (`venueId`, `name`) linked to the business. Business managers only. |
| `GET /api/Business/for-artist/{artistId}` and `for-venue/{venueId}` | Businesses linked to the artist or venue (`businessEntityId`, `name`, `status`, `canManage`). Only the name is shown; details stay with the business's managers. Artist or venue managers only. |
| `POST /api/Business/{businessId}/artists/{artistId}` and `.../venues/{venueId}` | Link. The caller must manage **both** the business and the artist or venue, so nobody can attach to someone else's. Linking twice returns 204. |
| `DELETE` on the same URLs | Unlink. Allowed for managers of **either** side, so an artist or venue can leave a business it does not control. |

Everyone else gets 404. Managing an artist means staff or a row in `Linker_UserToArtist`, the rule the other artist endpoints use.
Managing a venue is `VenueAccess.CanManageAsync`.

### Backfilling the old artist fields

`Artists.BusinessEntityType`, `IsFormallyIncorporated` and `IncorporatedYear` stay in the database and are now **legacy**: the artist
form no longer requires them and labels them as legacy. `sql_scripts/445_business_backfill_from_artists.sql` is a **data script**, run
it only when you intend to, after 442 and 444. It creates one business per artist that has a `BusinessEntityType`, no business link
yet and a linked user, created by that user (an Owner if there is one), and links it with `Source = 'backfill'`.

| Old value | New structure |
|---|---|
| `sole-proprietorship`, `partnership` | Sole Proprietorship, Partnership |
| `nonprofit` | Nonprofit Corporation |
| `llc` | LLC (US); Other (Canada) |
| `corporation`, `other`, anything else | Other, because "corporation" does not say which kind, and no one should get a tax classification they did not pick |

Country comes from `Artists.Country`: empty, US or United States gives US; Canada gives CA; **any other country is skipped**. Business
names are the artist title, and nothing is written to the old columns. Safe to re-run (artists that already have a link are skipped).
`445_business_backfill_from_artists_remove.sql` deletes the businesses it created, but keeps one that has since gained other links or people.

## Payment information (tag-web#493)

Script `sql_scripts/446_business_payment_info.sql` (idempotent; `446_business_payment_info_remove.sql` is local only) adds nullable
columns to `BusinessEntities`: `PayeeName`, `PayeeType`, `PreferredPaymentMethod`, `SettlementCurrency` and
`PaymentRecipientPersonID` (a `BusinessPeople` row, `ON DELETE SET NULL`). Existing rows are unchanged. **Bank account details are not
stored here**; they belong to the existing financial subsystem.

| Field | Values |
|---|---|
| Payee type | `Individual`, `Business` |
| Payment method | `BANK_TRANSFER`, `CHECK`, `WIRE`, `PAYPAL`, `OTHER` |
| Settlement currency | `USD`, `CAD` |
| Recipient | an **owner** of the same business (a person with at least one ownership) |

All are optional; empty means "not set". The lists live in `BusinessValidator` (`PayeeTypes`, `PaymentMethods`, `Currencies`), so adding a
currency or method is a one-line change with no schema change. `GET /api/Business/payment-options` returns them for the forms.
`POST` and `PUT /api/Business` accept `payeeName`, `payeeType`, `preferredPaymentMethod`, `settlementCurrency` and
`paymentRecipientPersonId`, and the business responses return them. A recipient who is not an owner of that business is refused, and
a new business cannot name one because it has no people yet. Removing the recipient, or their last ownership, clears the designation.

### How later features build on this

The business is the single record a money feature needs. Payroll can read `BusinessEmployments` (status, title, dates) for the people
to pay and `BusinessPeople` for contact details. Revenue sharing and payouts can split by active `BusinessOwnerships.OwnershipPercent`
(capped at 100) and pay `PayeeName` by `PreferredPaymentMethod` in `SettlementCurrency`, to the designated owner. Tax reporting can use
the country, structure, `TaxClassification` and the encrypted `BusinessTaxIds` (decrypt only inside the reporting job, never log).
Artists and venues reach their business through the link tables. A new country, structure, tax identifier type, method or currency is
added as data or a list entry, without redesigning these tables.

## Hardening (tag-web#494)

No schema change and no new script.

| Endpoint | Behavior |
|---|---|
| `GET /api/Business/{id}/tax-ids/{typeCode}?region=` | Returns one full tax identifier (`typeCode`, `region`, `value`). Only for people who can manage the business; others get 404, as does an unknown identifier. Sent with `Cache-Control: no-store`. Returns 500 `{ message }` if the stored value cannot be decrypted (for example after a Data Protection key change). |
| `GET /api/Business/all?search=&after=&pageSize=` | **Staff only** (others get 404): every business, ordered by id, cursor paged (`pageSize` 1 to 100, default 25; pass `nextCursor` as `after`). `search` matches legal, public or trade name. Rows hold name, country, structure, status, creator and artist and venue counts. Tax identifiers are never included. |

**Audit trail:** every successful reveal writes a row to `Logs` with `Tags = scope=audit;entity=business;event=taxid;operation=reveal;result=success;channel=db`,
`UserID` set to the caller and `LoggedData = actingUserId=..;businessId=..;type=..`. The value is never written to the log. To list
reveals: `SELECT "LogTimestamp", "LoggedData" FROM "Logs" WHERE "Tags" LIKE '%entity=business;event=taxid%' ORDER BY "LogTimestamp" DESC`.

**Member lookup:** the People section uses the existing `GET /api/search/user`, which only returns public members to normal users and
never their email.

**Access tests:** `tests/35_BusinessAccessTests.cs` calls every action of the business, people and links controllers as an anonymous
caller (401) and as a stranger (404, nothing changed), and checks by reflection that all three controllers require sign-in and no action
opts out.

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
