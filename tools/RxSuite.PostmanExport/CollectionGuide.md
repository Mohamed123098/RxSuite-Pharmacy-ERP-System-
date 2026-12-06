# RxSuite API — front-end guide

Every endpoint of the RxSuite back end, generated from the code. Each request shows its body, its query
parameters (unticked ones are optional), the permission it needs, what it answers, and an example answer.

## Start in three steps

1. Import this collection and the **RxSuite · Local** environment, and select the environment.
2. Set `host` (default `https://localhost:7080`, the API's development address).
3. Run **01 · Platform → Sign up** once, then **Log in**. The login saves the token in `token`, and every
   other request uses it automatically.

## Authentication

- `POST /api/auth/login` with `{ "login": "<mobile or e-mail>", "password": "..." }` answers
  `{ tokenType, accessToken, expiresIn, refreshToken }`.
- Send `Authorization: Bearer <accessToken>` on every call. The token lasts **8 hours** (`expiresIn`
  in seconds); there is no refresh endpoint yet, so on a `401` send the user back to the login page.
- Requests marked **Auth: none** are public: plans, sign-up, the online shop and order tracking, the
  OAuth2 token and the webhooks.
- The **public API** (`/api/public/v1/...`) is for other systems, not for the web app: it takes a
  client-credentials token in `apiToken`: run *Create API client* (it saves `clientId` and
  `clientSecret`), then *OAuth2: get a token* (it saves `apiToken`).

## Permissions and branches

- Each request's description names its **permission** (for example `pos.sell`). The user's role
  decides which they have; a missing one answers `403` with `title: "Auth.Forbidden"`. Hide or disable
  what the logged-in user cannot do.
- Most screens work **per branch**: pass `branchId`. A user sees only their branches (owners and
  "all branches" roles see every one); another branch answers `403`.

## Answers and errors

| Status | When |
|---|---|
| `200` | The value (an object, a list or a page) |
| `201` | Created: the new Id, or the created record (a sale's receipt, for example) |
| `204` | Done, nothing to return |
| `400` | Validation, or a broken business rule: show `detail` to the user |
| `401` | Not logged in, or the token expired |
| `403` | No permission, or not the user's branch |
| `404` | Not found |
| `409` | Conflict: the state does not allow it (already approved, out of stock, plan limit...) |
| `429` | Too many requests (public pages and the public API); wait for `Retry-After` seconds |

Errors use the RFC 7807 *problem details* format. `title` is a stable code the front end can switch
on; `detail` is a sentence for the user:

```json
{ "type": "https://tools.ietf.org/html/rfc9110#section-15.5.10", "title": "Stock.Insufficient",
  "status": 409, "detail": "The batch does not hold that much stock." }
```

A broken business rule answers `400` with `title: "Domain.RuleViolation"` and the rule in `detail`.
A body the API cannot read (wrong field types, missing required fields) answers `400` with an
`errors` object listing each field.

## Formats

- **JSON** with camelCase names. **Enums are strings** (`"Box"`, `"Cash"`); each field's allowed
  values are listed in the request description. Flags enums are comma-separated (`"InApp, WhatsApp"`).
- **Dates** `yyyy-MM-dd`; **date-times** are UTC in ISO 8601 (`2026-12-07T09:30:00Z`). Show them in
  Cairo time. Report periods are whole Cairo days.
- **Money** is a number in EGP with two decimals; selling prices include VAT.
- **Quantities** are sold by `unit`: `Box`, `Strip` or `Unit`; stock is counted in the smallest unit.
- **Arabic**: names have `nameAr` and `nameEn`; reports and suggestions take `lang=ar|en`.
- **Files**: exports answer a file (Excel or CSV) with its name in `Content-Disposition`; uploads are
  `multipart/form-data` with a `file` field (images up to 5 MB).

## Lists and paging

- Short lists come whole (an array).
- Long ones come as a page, `{ items, totalCount, pageNumber, pageSize }`, with `pageNumber` and
  `pageSize` in the query.
- The public API uses `{ pageNumber, pageSize, hasMore, items }`: read on until `hasMore` is false.

## Keep it current

The collection is generated: after the API changes, run `dotnet run --project tools/RxSuite.PostmanExport`
and re-import `docs/postman/RxSuite.postman_collection.json`.
