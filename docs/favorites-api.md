# Favorites API

GitHub feature #142 (story #521). Members save artists, listings, venues and events as favorites. The website guide, with UI test steps,
is in the `tag-web` repo (`docs/favorites.md`, added by story #525).

## Principles

- The member always comes from the sign-in token (`VenueAccess.GetUserId(User)`). Nobody can read or change another member's favorites.
- Only **public** items can be favorited: artists, listings and venues that are published and not moderation-blocked (a listing also needs a
  public artist), and events with status Published.
- The navbar list leaves out items that stopped being public and **events that have ended** (`EndTime` in the past). The favorite itself is kept.
- Signed out: **401** on every endpoint.

## Database

Script `sql_scripts/447_user_favorites.sql` (idempotent) creates `"UserFavorites"` (`UserFavoriteID`, `UserID`, `TargetType`, `TargetID`,
`FavoriteDate`) with a unique index on user + type + target and a check on the four types. `447_user_favorites_remove.sql` drops it (local only).
The older `"Linker_UserFavorites"` table (artist plus listing only) and its unsecured controller `api/Linker_UserFavorite` were never used. They were removed in story #527:
the controller, model, configuration and `DbSet` are deleted, and `sql_scripts/448_drop_unused_linker_user_favorites.sql` drops the table **only if it is empty** (if it holds rows it is
kept and a notice is printed). The script is idempotent and has no `_remove` pair, because it only deletes an empty, unused table.

Run the script before deploying the API:

```sql
SELECT current_database(), inet_server_addr();
```

## Endpoints (`api/favorites`)

| Endpoint | Behaviour |
|---|---|
| `POST api/favorites` body `{ "targetType": "Artist", "targetId": 1 }` | Adds a favorite. Type is Artist, Listing, Venue or Event (any case). **201** with the favorite; **200** if already saved; **400** bad type or id; **404** item missing or not public; **409** at 500 favorites. |
| `DELETE api/favorites/{targetType}/{targetId}` | Removes it. **204** even if it was not saved. **400** for an unknown type. |
| `GET api/favorites?type=` | My favorites as `{ favoriteId, targetType, targetId, favoriteDate }`, newest first. Optional type filter (400 if unknown). |
| `GET api/favorites/seed-navbar` | My favorites resolved for display, grouped `{ artists, listings, venues, events }`, each item `{ favoriteId, targetType, targetId, favoriteDate, label, href, imageUrl }`, newest first, at most 20 per group. |

Links: artist `/artists/{path}`, listing `/artists/{artistPath}/listings/{path}`, venue `/venue/{slug of name}`, event `/events/{path}`.

## Tests

`cd tag-web-api\tag-web-api\tests; dotnet test -c Release --filter "FullyQualifiedName~FavoritesTests"` runs `41_FavoritesTests.cs`: signed out is
refused, add (normalized, repeatable), invalid input, only public items, members cannot see or remove each other's favorites, type filter, navbar
resolution with ended and draft events left out, items that stop being public disappear, and the 500 cap.

## Manual check (API only)

With a signed-in browser session, in the developer console on a site page:

1. `fetch('/api/favorites',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({targetType:'Artist',targetId:<id>})}).then(r=>r.status)` returns **201**; again returns **200**.
2. `fetch('/api/favorites/seed-navbar').then(r=>r.json())` shows the artist under `artists` with its label and link.
3. `fetch('/api/favorites/Artist/<id>',{method:'DELETE'}).then(r=>r.status)` returns **204** and the artist is gone from the list.
4. A type of `Planet`, or an id that does not exist, returns **400** or **404**. Signed out, everything returns **401**.
5. Database: `SELECT * FROM "UserFavorites" ORDER BY 1 DESC LIMIT 5;`
