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

## Related

Stories #505 (secure moderator elevation), #507 and #508 (notifications) follow this one.
