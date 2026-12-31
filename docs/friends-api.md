# Friends API

GitHub feature #265 (story #531). Members send, accept, reject, cancel and remove friend requests. The website guide, with UI test steps,
is added by story #537 (`tag-web` repo, `docs/friends.md`).

## Principles

- The member always comes from the sign-in token (`VenueAccess.GetUserId(User)`). The `userId` in a request only says **who the action is about**.
- Signed out: **401** on every endpoint.
- Banned (`MembershipBanned`), moderation-blocked and hidden (`HideFromPublic`) members cannot be asked for friendship and never appear in lists. For the same reason they cannot **send** requests either (**403** "Your profile must be visible to send friend requests."): their request would never show in the other member's list.
- Rejecting or cancelling a request, and removing a friend, **delete** the row, so a request can be sent again later (no cool-down).

## Database

Script `sql_scripts/449_friendships.sql` (idempotent) creates `"Friendships"`: `FriendshipID`, `RequesterUserID`, `AddresseeUserID` (both cascade
on user delete), `Status` (`Pending` or `Accepted`), `CreatedAt`, `RespondedAt`. Constraints: a member cannot friend themselves, and a pair is
unique **in either direction** (an expression index on the lowest and highest user id). Two indexes serve the per-member lists.
`449_friendships_remove.sql` drops the table (local only).

Run the script before deploying the API:

```sql
SELECT current_database(), inet_server_addr();
```

## Endpoints (`api/friends`)

| Endpoint | Behaviour |
|---|---|
| `POST request` body `{ "userId": 2 }` | Sends a request. **201** `{ userId, status: "RequestSent" }`. **400** no member, or yourself. **403** your own profile is hidden, banned or blocked. **404** member missing, banned, blocked or hidden. **409** already friends, you already asked, they already asked you (accept instead), or you have 100 requests waiting. |
| `POST accept` body `{ "userId": 2 }` | Accepts the request member 2 sent **to you**. **200** `{ status: "Friends" }`. **404** if there is no such request (including when you are the requester). |
| `POST reject` body `{ "userId": 2 }` | Rejects the request member 2 sent to you. **204**; **404** if none. The row is deleted. |
| `POST cancel` body `{ "userId": 2 }` | Cancels the request **you** sent to member 2. **204**; **404** if none. The row is deleted. |
| `DELETE {userId}` | Removes a friend (either side may). **204**, also when they were not a friend. A pending request is not touched. |
| `GET status/{userId}` | `{ userId, status }` where status is `Self`, `None`, `Friends`, `RequestSent` or `RequestReceived`. |
| `GET api/friends` | My accepted friends, newest first. |
| `GET requests/incoming` | Requests sent to me, newest first. |
| `GET requests/outgoing` | Requests I sent, newest first. |
| `GET presence?limit=50` | My accepted friends with `{ userId, username, displayName, online, lastSeenAt }`, most recently seen first (so online friends come first), at most `limit` (default 50, up to 100). Only accepted friends are ever included; banned, blocked and hidden members are left out. |

The three lists take `page` (default 1) and `pageSize` (default 25, at most 100) and return `{ items, total, page, pageSize }`. Each item is
`{ userId, username, displayName, since, online, lastSeenAt }` where `displayName` is the preferred name, else first name, else username, and `since` is when the
friendship was accepted (or the request was made). `online` and `lastSeenAt` are filled in **only for the friends list**; they are `null` in the request lists.

## Presence (story #535)

`sql_scripts/450_user_last_seen.sql` (idempotent, with a `_remove` script) adds `"Users"."LastSeenAt"` (NULL until the first heartbeat). The property is marked
`[JsonIgnore]`, so it is never serialized with a user; it is only exposed through `api/friends`.

| Endpoint | Behaviour |
|---|---|
| `POST api/presence/heartbeat` | The signed-in member says they are active. Needs sign-in (**401**); the member always comes from the token. **200** `{ recorded: true }` when the time was written, `{ recorded: false }` when the previous heartbeat was less than **1 minute** ago (nothing is written). **404** for a banned or unknown member. |

A member counts as **online** when `LastSeenAt` is within the last **5 minutes** (`PresenceRules.OnlineWindow`). The website sends a heartbeat every minute while a member is
signed in and the tab is visible. Only accepted friends can read presence (through `api/friends`); strangers, people with a pending request and members who are not friends get nothing.

## Notifications (story #534)

`FriendNotifier` writes to `UserNotifications` (the header bell) through the shared `NotificationSaver` (dedupe by key, tolerates a duplicate made at the
same moment, pings the recipient so the bell updates). `ModerationNotifier` now uses the same saver. Notifications are **best effort**: the controller catches
any failure, so a request or acceptance is never lost because a notice failed.

| Kind | When | To | Title / Body | Url | `DedupeKey` |
|---|---|---|---|---|---|
| `FriendRequestReceived` | A request is sent | The member who was asked | "New friend request" / "{name} sent you a friend request." | `/portal/user/friends` | `friend-request:{friendshipId}` |
| `FriendRequestAccepted` | A request is accepted | The member who asked | "Friend request accepted" / "{name} accepted your friend request." | `/portal/user/friends` | `friend-accepted:{friendshipId}` |

Rejecting, cancelling and removing notify nobody. A request sent again after a cancel is a new friendship row, so it notifies again; the same row never
notifies twice. Banned recipients are skipped. `{name}` is the member's preferred name, else first name, else username ("A member" if none), with angle
brackets removed, on one line and at most 80 characters; the bell shows it as plain text.

## Tests

`cd tag-web-api\tag-web-api\tests; dotnet test -c Release --filter "FullyQualifiedName~FriendshipTests|FullyQualifiedName~FriendNotificationTests|FullyQualifiedName~PresenceTests"` runs
`42_FriendshipTests.cs`, `43_FriendNotificationTests.cs` and `44_PresenceTests.cs`. The presence tests cover: signed out refused, one write per minute, only the caller's own time,
banned members refused, friends listed online first and strangers never listed, the limit, presence only on the friends list (not the request lists), the 5-minute rule and that `LastSeenAt` is never serialized
with a user. The notification tests cover: the asked member (and only they) is notified, acceptance notifies the
requester, reject/cancel/remove notify nobody, a re-sent request notifies again but the same one only once, banned recipients, failures never fail the action,
names are short and plain, and hidden, banned or blocked members cannot send requests. The friendship tests cover: signed out is refused everywhere,
a request is stored from the caller, invalid targets, duplicates and cross requests, only the addressee accepts or rejects, reject allows a new request,
only the requester cancels, either side removes, lists show only my own connections with names, banned members and paging, and the 100-request cap. The
unique pair and self checks are database constraints; they were also checked on the local database.

## Manual check (API only)

With two signed-in browsers (A and B), in the developer console on a site page (replace ids):

1. A: `fetch('/api/friends/request',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({userId:<B>})}).then(r=>r.status)` returns **201**; again returns **409**. B's bell now has "New friend request".
2. B: `fetch('/api/friends/requests/incoming').then(r=>r.json())` shows A. A trying to accept their own request (`/api/friends/accept` with `userId:<B>`) returns **404**.
3. B accepts with `userId:<A>`: **200**. Both `GET /api/friends` lists show the other. `GET /api/friends/status/<other>` returns `Friends`. A's bell now has "Friend request accepted".
4. Either one `DELETE /api/friends/<other>`: **204** and both lists are empty again. Database: `SELECT * FROM "Friendships";` and `SELECT "UserID","Kind","Title","Body" FROM "UserNotifications" WHERE "Kind" LIKE 'Friend%' ORDER BY 1 DESC;`
5. Yourself: request with your own id returns **400**; a missing id returns **404**. Signed out, everything returns **401**.
