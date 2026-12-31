# Friends API

GitHub feature #265 (story #531). Members send, accept, reject, cancel and remove friend requests. The website guide, with UI test steps,
is added by story #537 (`tag-web` repo, `docs/friends.md`).

## Principles

- The member always comes from the sign-in token (`VenueAccess.GetUserId(User)`). The `userId` in a request only says **who the action is about**.
- Signed out: **401** on every endpoint.
- Banned (`MembershipBanned`), moderation-blocked and hidden (`HideFromPublic`) members cannot be asked for friendship and never appear in lists.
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
| `POST request` body `{ "userId": 2 }` | Sends a request. **201** `{ userId, status: "RequestSent" }`. **400** no member, or yourself. **404** member missing, banned, blocked or hidden. **409** already friends, you already asked, they already asked you (accept instead), or you have 100 requests waiting. |
| `POST accept` body `{ "userId": 2 }` | Accepts the request member 2 sent **to you**. **200** `{ status: "Friends" }`. **404** if there is no such request (including when you are the requester). |
| `POST reject` body `{ "userId": 2 }` | Rejects the request member 2 sent to you. **204**; **404** if none. The row is deleted. |
| `POST cancel` body `{ "userId": 2 }` | Cancels the request **you** sent to member 2. **204**; **404** if none. The row is deleted. |
| `DELETE {userId}` | Removes a friend (either side may). **204**, also when they were not a friend. A pending request is not touched. |
| `GET status/{userId}` | `{ userId, status }` where status is `Self`, `None`, `Friends`, `RequestSent` or `RequestReceived`. |
| `GET api/friends` | My accepted friends, newest first. |
| `GET requests/incoming` | Requests sent to me, newest first. |
| `GET requests/outgoing` | Requests I sent, newest first. |

The three lists take `page` (default 1) and `pageSize` (default 25, at most 100) and return `{ items, total, page, pageSize }`. Each item is
`{ userId, username, displayName, since }` where `displayName` is the preferred name, else first name, else username, and `since` is when the
friendship was accepted (or the request was made).

## Tests

`cd tag-web-api\tag-web-api\tests; dotnet test -c Release --filter "FullyQualifiedName~FriendshipTests"` runs `42_FriendshipTests.cs`: signed out is
refused everywhere, a request is stored from the caller, invalid targets, duplicates and cross requests, only the addressee accepts or rejects,
reject allows a new request, only the requester cancels, either side removes, lists show only my own connections with names, banned members and
paging, and the 100-request cap. The unique pair and self checks are database constraints; they were also checked on the local database.

## Manual check (API only)

With two signed-in browsers (A and B), in the developer console on a site page (replace ids):

1. A: `fetch('/api/friends/request',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({userId:<B>})}).then(r=>r.status)` returns **201**; again returns **409**.
2. B: `fetch('/api/friends/requests/incoming').then(r=>r.json())` shows A. A trying to accept their own request (`/api/friends/accept` with `userId:<B>`) returns **404**.
3. B accepts with `userId:<A>`: **200**. Both `GET /api/friends` lists show the other. `GET /api/friends/status/<other>` returns `Friends`.
4. Either one `DELETE /api/friends/<other>`: **204** and both lists are empty again. Database: `SELECT * FROM "Friendships";`
5. Yourself: request with your own id returns **400**; a missing id returns **404**. Signed out, everything returns **401**.
