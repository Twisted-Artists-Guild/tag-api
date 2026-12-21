# Content reports, moderation and private user data API

GitHub feature #248 (stories #504, #505, #507, #508, #509). The website guide, with step by step UI tests, is in the `tag-web` repo:
`docs/moderation.md`. This page is the API reference for what changed. No database script was added.

## 1. Principles

- **Identity comes from the sign-in token only** (`VenueAccess.GetUserId(User)`). Request parameters that named the caller
  (`reporterUserId`, `staffId`, `moderatorUserId`, `viewerUserId`) were removed or are ignored.
- **Moderator** = `Users.Moderator = true` (`VenueAccess.IsStaffAsync`). **Admin** = the `admin` role claim (`roles` claim or `IsInRole`),
  checked by `ModeratorAccess.IsAdmin`. Nothing else, including a `Staffs` row on its own, grants moderation rights.
- Refusals: **401** signed out; **404** on moderation endpoints for non-moderators (hides existence); **403** on user-data endpoints.
- Notifications and audit writes are best effort for notifications and mandatory for role changes.

## 2. Access matrix

| Endpoint group | Signed out | Ordinary user | Active staff, not moderator | Moderator | Admin claim |
|---|---|---|---|---|---|
| `POST ContentReport` | 401 | Yes | Yes | Yes | Yes |
| Other `ContentReport` routes | 401 | 404 | 404 | Yes | Yes |
| `api/moderators` | 401 | 404 | 404 | Yes | Yes |
| `Staff` POST/PUT/DELETE | 401 | 404 | 404 | Yes | Yes |
| `Staff` GET | Public | Public | Public | Public | Public |
| `user-details` private + `userprivacy` (own data) | 401 | Own only | Anyone | Anyone | Anyone |
| `userprivacy` list | 401 | 403 | 403 | Yes | Yes |
| `user-details` PUT | 401 | Own, safe fields | Own, safe fields | Anyone, with privileged fields | Same |
| `admin/unpublished` lists | 401 | 403 | 403 | Yes | Yes |

"Active staff" for private data means an active, non-departed `Staffs` row (`ModeratorAccess.CanAccessUserDataAsync`: self, admin, moderator or active staff).

## 3. Content reports (#504)

Controller `ContentReportController`, class-level `[Authorize]`.

| Endpoint | Before | Now |
|---|---|---|
| `POST api/ContentReport` | Open to anyone; body or query supplied the reporter | Any signed-in user. Reporter = token. Validated (below). Returns 201. Notifies moderators (section 6). |
| `GET api/ContentReport` | Open | Moderators only. Filters `status`, `targetType`, `priority`, `assignedStaffId`, `page`, `pageSize` (clamped 1 to 100). |
| `GET api/ContentReport/{id}` | Open | Moderators only (404 otherwise). |
| `GET api/ContentReport/by-target/{type}/{id}` | Open | Moderators only. |
| `PATCH api/ContentReport/{id}/status` | Open | Moderators only. Status and priority validated. Resolved or Dismissed counts as a hand-over (section 6). |
| `POST api/ContentReport/action` | Open, `staffId` in the body | Moderators only. Attributed to the caller's **active** `Staffs` row; **409** with a message if none. |

**Validation (`ContentReportRules`)**

| Field | Rule |
|---|---|
| `targetType` | One of `Listing, Artist, User, Comment, Message, Blog, Event, FeedPost, Vendor, Venue, Contest` (case-insensitive, stored in canonical case) |
| `targetURL` | Optional. A site path starting with `/` only (not `//`, no scheme or host) |
| `description` | At most 2000 characters (the form allows 500) |
| `labels` | At most 20 |
| `status` | `New`, `UnderReview`, `Resolved`, `Dismissed` |
| `priority` | 0 to 3 (Low, Normal, High, Critical). New reports default to 1 |
| `actionType` | `Block, Suspend, RemoveContent, ChangeTags, Escalate, Dismiss, Note` |
| `note`, `metadata` | Length limited |

**Actions:** Block and RemoveContent hide the item and resolve the report; Suspend suspends the owner and resolves; ChangeTags edits tags and
resolves; Escalate sets priority 3 and UnderReview; Dismiss sets Dismissed; Note records text only. Each writes a `ModerationActions` row.

## 4. Moderators and role elevation (#505)

### `ModeratorsController` (new, `api/moderators`)
Callers must be a moderator or an admin (others get 404, signed out 401).

| Endpoint | Behaviour |
|---|---|
| `GET api/moderators` | Lists users with the flag: id, username, name, email, whether they have an active staff record. |
| `PUT api/moderators/{userId}` | Sets the flag. Makes sure an active `Staffs` row exists (reuses an active one, reactivates a former one, or creates one with the staff role named `Moderator`). Granting twice is harmless and writes no second audit row. 404 for an unknown user. |
| `DELETE api/moderators/{userId}` | Clears the flag. Keeps the staff row. **409** if it would remove the last moderator. |

Every real change writes a critical `Logs` row with tags `scope=audit;entity=user;event=moderator;operation=grant|revoke`, naming the actor and the target.

```sql
SELECT "LogTimestamp","ShortText","LoggedData" FROM "Logs" WHERE "Tags" LIKE '%event=moderator%' ORDER BY "LogTimestamp" DESC;
```

### `UserDetailsController`
| Endpoint | Before | Now |
|---|---|---|
| `PUT user-details/{id}` | Any signed-in user could change any user, including `Moderator` | Self or moderator. Ban fields, `BoardValidated`, `ArtistInGoodStanding`, `IsModerationBlocked` and `Joined` change only for a moderator. **`Moderator` is never changed here.** Others are ignored, not errors. |
| `DELETE user-details/{id}` | Any signed-in user | Self or moderator (else 403). |
| `POST user-details` | Open | Moderators only (401 signed out, 403 others). `Moderator` is forced to false. |
| `GET user-details/admin/unpublished` | Took a moderator id in the query | Uses the token; moderator or admin only. |

### `StaffController`
POST, PUT and DELETE need a moderator or admin (404 otherwise). GET stays public.

## 5. Private user data and usernames (#509)

| Endpoint | Before | Now |
|---|---|---|
| `GET user-details/{id}/private` | `viewerUserId` in the query | Token. Self, moderator, admin or active staff (else 403). |
| `GET user-details/by-username/{u}/private` | same | same |
| `UserPrivacyController` (whole class) | Used `moderatorUserId` and `viewerUserId` from the request | Class `[Authorize]`; checks use the token. The full list is moderator or admin only; per-user reads and writes are self or moderator or admin. |
| `GET Artist/admin/unpublished`, `GET Listing/admin/unpublished`, `GET Vendor/admin/unpublished` | `moderatorUserId` in the query | Token; moderator or admin only (403 otherwise). |
| `POST user-details/reserve-username` | Anyone could reserve a name for any email | The email's NextAuth id must equal the caller (403 otherwise). |
| `PATCH user-details/{id}/update-username` | Any signed-in user | Self, moderator or admin. |

**Web side:** server pages `join`, `join/user`, `portal/user` and `portal/user/profile` now call these with the session token
(`fetchJsonWithSession`). Deploy the website with the API.

## 6. Notifications (#507, #508)

Class `ModerationNotifier` (best effort: failures are logged and never block the report or action; methods are virtual so tests can inject failures).
Rows go to `UserNotifications` (script 427) and a ping is sent over the realtime hub so the bell refreshes.

| Kind | When | Recipients | Title / Body | Url | `DedupeKey` |
|---|---|---|---|---|---|
| `ContentReportNew` | Report created | Every moderator, excluding the reporter and banned (`MembershipBanned`) | "New content report to review" / "New {Type} report. Open the moderation portal to review it." | `/portal/staff/moderation` | `content-report-new:{reportId}:{userId}` |
| `ContentReportReviewed` | Open to Resolved or Dismissed (via action or status PATCH) | The reporter (not if they are the actor) | "Your report was reviewed" / generic thanks text. No outcome, note or moderator name | `/portal/user` | includes `report.UpdatedAt.Ticks` |
| `ContentReportHandled` | Same hand-over | Other moderators, excluding the actor, the reporter and banned | "Content report handled" / "A {Type} report was resolved or dismissed. See the moderation portal for details." | `/portal/staff/moderation` | includes `report.UpdatedAt.Ticks` |

A hand-over is only the open to final transition (`ContentReportRules.IsFinal`). Notes, escalation, assigning, priority changes and repeating a final status send nothing. A reopened report that is handled again notifies again (the key changes). `NotificationKinds` in `Models/Event/UserNotification.cs`.

## 7. Before deploying

Run both on the target database and act on the results:

```sql
-- Staff who are not flagged moderators: they lose access to moderation
SELECT u."UserID", u."Username" FROM "Staffs" s JOIN "Users" u ON u."UserID" = s."UserID"
 WHERE s."Active" AND NOT u."Moderator";

-- Moderators with no active staff record: they can read but not act
SELECT u."UserID", u."Username" FROM "Users" u
 WHERE u."Moderator" AND NOT EXISTS (SELECT 1 FROM "Staffs" s WHERE s."UserID" = u."UserID" AND s."Active");
```

- Make sure at least one user is a moderator or holds the admin role, because the flag can no longer be set from a profile.
- The staff role named `Moderator` must exist in `StaffRoles` for grants to create staff records.
- Deploy the API and the website together.

## 8. Still not fixed (tracked in #516 and #517)

These endpoints still trust a user id from the request: `GET api/conversations?userId=`, `unread-total` and `DELETE` for conversations, message delete, feed delete, `suggest-hello-world` and the feed list filter, comments and impressions. The cart and order endpoints are already safe because they compare the request id with the token.

## 9. Tests

`cd tag-web-api\tag-web-api\tests; dotnet test -c Release` (full suite: 1060 passing when this was written). Feature files:

| File | Covers |
|---|---|
| `36_ContentReportSecurityTests.cs` | Auth, validation, token identity, moderator-only routes, action attribution, 409 without a staff record |
| `37_ModeratorElevationTests.cs` | Grant, revoke, last moderator, audit rows, profile PUT, DELETE, POST, staff controller |
| `38_ContentReportNotificationTests.cs` | New report recipients, exclusions, dedupe, failure isolation |
| `39_ContentReportResolutionNotificationTests.cs` | Hand-over only, reporter and moderator recipients, reopen, no leakage |
| `40_PrivateUserDataSecurityTests.cs` | Private data and privacy access, usernames, unpublished lists, spoof attempts |

Filter: `--filter "FullyQualifiedName~ContentReport|FullyQualifiedName~ModeratorElevation|FullyQualifiedName~PrivateUserData"`.
