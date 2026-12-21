# Content reports API

Users report content (listings, artists, comments, events and so on) and moderators review the reports and take action.
This page covers the API (feature tag-web#248). The website side and the manual test guide are in `docs/moderation.md` in the
**tag-web** repo.

## Who can do what

| Endpoint | Who |
|---|---|
| `POST /api/ContentReport` | Any signed-in user. |
| `GET /api/ContentReport`, `GET /api/ContentReport/{id}`, `GET /api/ContentReport/by-target/{type}/{id}` | Moderators only. |
| `PATCH /api/ContentReport/{id}/status`, `POST /api/ContentReport/action` | Moderators only. |

- A **moderator** is a user with `Users.Moderator` set, the same rule the rest of the API uses for staff.
- The controller requires sign-in. Anonymous callers get 401. Signed-in users who are not moderators get **404**, so the reports are not
  revealed.
- The reporter and the acting staff member come from the **token**. The old `reporterUserId` and `staffId` query parameters no longer
  exist and are ignored if sent.

## Rules

**Reporting** (`POST`)
- `targetType` must be one of Listing, Artist, User, Comment, Message, Blog, Event, FeedPost, Vendor, Venue, Contest (any letter case; it is saved in the canonical case).
- `targetID` must be greater than 0. Description is trimmed, up to 2000 characters, and may be empty if labels are chosen. At most 20 labels; unknown or repeated labels are ignored.
- `targetURL` is optional and must be a **path on this site** (starts with one `/`, no `//`, no backslash, no control characters, up to 500 characters).
- Errors return 400 with `{ message }`.

**Listing** (`GET /api/ContentReport`): `pageSize` is limited to 1 to 100 and `page` to 1 or more.

**Status update** (`PATCH`): status must be New, UnderReview, Resolved or Dismissed; priority 0 to 3; resolution note up to 1000 characters; an assigned staff member must exist and be active.

**Actions** (`POST /action`): action type must be Block, Suspend, RemoveContent, ChangeTags, Escalate, Dismiss or Note; note up to 1000 and metadata up to 2000 characters.
The action is attributed to the caller's own **active `Staffs` record** (found from the token). A moderator with no active staff record gets
**409** with a message and nothing is saved, because every moderation action must name a staff member.

## Before deploying

Moderation used to be open to everyone, so access is now limited to users flagged as moderators. Check who this affects:

```sql
-- People with a staff record who are NOT moderators: they lose access to the moderation page.
SELECT s."StaffID", s."UserID", u."Username" FROM "Staffs" s JOIN "Users" u ON u."UserID" = s."UserID" WHERE s."Active" AND NOT u."Moderator";

-- Moderators with no active staff record: they can read reports but get 409 when taking actions.
SELECT u."UserID", u."Username" FROM "Users" u WHERE u."Moderator" AND NOT EXISTS (SELECT 1 FROM "Staffs" s WHERE s."UserID" = u."UserID" AND s."Active");
```

No schema change and no script.

## Tests

`tests/36_ContentReportSecurityTests.cs`: reporter comes from the token, input validation, 401 for anonymous callers and 404 for
non-moderators on every moderator endpoint, paging limits, actions attributed to the caller's staff record (409 without one), status
validation, and a check that the controller requires sign-in and no action opts out.
Run: `cd tag-web-api\tag-web-api\tests; dotnet test -c Release --filter "FullyQualifiedName~ContentReport"`.

## Moderator elevation (tag-web#505)

The moderator role (`Users.Moderator`) can now only be granted or removed through `api/moderators`. Callers must be a moderator or hold the
`admin` role in their token; everyone else gets 404 (anonymous callers 401).

| Endpoint | Behavior |
|---|---|
| `GET /api/moderators` | The current moderators (`userId`, `username`, `preferredName`, `hasActiveStaffRecord`). No emails. |
| `PUT /api/moderators/{userId}` | Grant. Sets the flag and makes sure the person has an **active staff record**: it reuses one, reactivates an inactive one, or creates one with the staff role named "Moderator" (if that role is missing, no record is created and `hasActiveStaffRecord` is false). Safe to repeat; a repeat with nothing to change writes no audit row. 404 for an unknown user. |
| `DELETE /api/moderators/{userId}` | Revoke. Removing someone who is not a moderator is a no-op (204). **The last moderator cannot be removed** (409). The staff record is left as it is. |

Every grant and revoke writes a critical audit row to `Logs` in the same save as the change:
`Tags = scope=audit;entity=user;event=moderator;operation=grant|revoke`, `UserID` = the affected user,
`LoggedData = actingUserId=..;targetUserId=..` (grant adds `staffRecord=created|existing|reactivated|none`). To list them:
`SELECT "LogTimestamp","ShortText","LoggedData" FROM "Logs" WHERE "Tags" LIKE '%event=moderator%' ORDER BY "LogTimestamp" DESC;`

The first moderator of a new database is still set directly in SQL (`UPDATE "Users" SET "Moderator" = true WHERE "UserID" = ...`) or by
someone holding the admin role.

### Other endpoints that could set the role or act as a moderator

| Endpoint | Now |
|---|---|
| `PUT /api/user-details/{id}` | Sign-in required. You may edit **your own** profile; moderators and admins may edit others. Only moderators and admins can change the membership fields (ban fields, `BoardValidated`, `ArtistInGoodStanding`, `IsModerationBlocked`, `Joined`); for everyone else they are ignored. **Nobody changes `Moderator` here**, the field in the request is ignored. Other people's profiles: 403. |
| `DELETE /api/user-details/{id}` | You may delete yourself; moderators and admins may delete others. Others get 403. |
| `POST /api/user-details` | Moderators and admins only, and `Moderator` is always saved as false. Anonymous callers get 401. |
| `GET /api/user-details/admin/unpublished` | Moderators and admins only. The `moderatorUserId` query parameter is gone: the caller comes from the token. |
| `POST`, `PUT`, `DELETE /api/Staff` | Moderators and admins only (others 404). Reading the staff list stays public as before. |

### Not changed here, still open

These were found while working on this story and need their own story:
- `GET /api/user-details/{id}/private` and `/by-username/{name}/private` take `viewerUserId` from the query string, so anyone can read a user's
  private details by naming a moderator or the user. Four server-side pages call them without a token, so they must be changed together.
- `POST /api/user-details/reserve-username` and `PATCH /api/user-details/{id}/update-username` have no authorization.

### Tests

`tests/37_ModeratorElevationTests.cs` covers the profile fields, 401 and 403 cases, create, delete and the unpublished list, the staff writes,
and grant and revoke (audit rows, staff record handling, admin claim, last moderator).
Run: `cd tag-web-api\tag-web-api\tests; dotnet test -c Release --filter "FullyQualifiedName~ModeratorElevation"`.

## Notifications to moderators (tag-web#507)

When someone files a report, every moderator except the reporter gets a notification that there is new activity in the moderation portal.
There is **no on-shift flag**: all moderators are told. It uses the same `UserNotifications` table, list endpoint (`GET /api/notifications`) and
header bell as event notifications, so there is no schema change and no script.

| Field | Value |
|---|---|
| `Kind` | `ContentReportNew` |
| `Title`, `Body` | "New content report to review", "New {Listing, Artist, ...} report. Open the moderation portal to review it." Only the known target type is put in the text, never anything the reporter typed. |
| `Url` | `/portal/staff/moderation` |
| `DedupeKey` | `content-report-new:{reportId}:{moderatorUserId}`, so the same report never notifies a moderator twice |

- Who: users with `Moderator` set, not banned (`MembershipBanned`), and not the reporter.
- It is **best effort**: `ModerationNotifier` swallows its own errors and the controller guards the call, so a notification problem never stops a report from being saved.
- Moderators who are online are pinged over the existing notification channel so the bell refreshes.
- One notification is made per report. If many reports arrive, moderators get one each.

Tests: `tests/38_ContentReportNotificationTests.cs`.

## Notifications when a report is handled (tag-web#508)

When a report moves from open (New or UnderReview) to **Resolved** or **Dismissed**, by a moderation action (Block, RemoveContent, Suspend,
ChangeTags, Dismiss) or by `PATCH /api/ContentReport/{id}/status`:

| Who | Notification |
|---|---|
| The person who reported it | `Kind = ContentReportReviewed`, "Your report was reviewed", "Thank you for helping keep TAG safe. A moderator has reviewed your report.", `Url = /portal/user`. Same text for every outcome; no moderator name, notes or decision. Skipped if the reporter is the moderator who did it, or no longer exists. |
| Every other moderator | `Kind = ContentReportHandled`, "Content report handled", "A {type} report was resolved|dismissed. See the moderation portal for details.", `Url = /portal/staff/moderation`. Not sent to the moderator who did it, the reporter, or banned moderators. |

- **Only the hand-over counts.** Notes, Escalate, assigning, priority changes, or repeating a final status send nothing.
- `DedupeKey` is `content-report-reviewed:{reportId}:{stamp}` and `content-report-handled:{reportId}:{stamp}:{moderatorUserId}`, where `stamp` is the
  report's `UpdatedAt` ticks. The same hand-over never notifies twice, but a report that is reopened and handled again does.
- Best effort, like story #507: failures are swallowed and the moderation change stands.
- No schema change and no script.

Tests: `tests/39_ContentReportResolutionNotificationTests.cs`.

## Related

Stories #504, #505, #507 and #508 make up feature #248. The on/off-shift toggle (#506) is deferred, and #509 covers the remaining private-details gaps.
