# RxSuite public API and webhooks

This guide is for a chain's IT team connecting its own systems (ERP, BI, e-commerce) to RxSuite
(BRD 8.16, INT-09). The API is read-only. Events reach you through webhooks.

> The API is part of the **Pro** and **Enterprise** plans. A trial gets the Pro limits.

## 1. Get a client

An owner (permission `integrations.manage`) creates a client in **Integrations → API keys**:

```http
POST /api/integrations/api-clients
Authorization: Bearer <owner token>
Content-Type: application/json

{ "name": "Chain ERP", "scopes": ["items.read", "stock.read", "sales.read"] }
```

The answer shows `clientId` (`rxc_…`) and `clientSecret` (`rxs_…`) **once**. RxSuite keeps only a
SHA-256 hash of the secret, so a lost secret means a new client. Revoking a client
(`POST /api/integrations/api-clients/{id}/revoke`) stops it at once, even for tokens it already has.

| Scope | Gives |
|---|---|
| `items.read` | `GET /api/public/v1/items` |
| `stock.read` | `GET /api/public/v1/stock` |
| `sales.read` | `GET /api/public/v1/sales` |
| `customers.read` | `GET /api/public/v1/customers` |
| `orders.read` | `GET /api/public/v1/orders` |

## 2. Get a token (OAuth2 client credentials)

```http
POST /api/public/oauth/token
Content-Type: application/x-www-form-urlencoded

grant_type=client_credentials&client_id=rxc_…&client_secret=rxs_…&scope=items.read stock.read
```

The id and secret can also go in an `Authorization: Basic` header. `scope` is optional; without it
the token gets every scope of the client.

```json
{ "access_token": "…", "token_type": "Bearer", "expires_in": 3600, "scope": "items.read stock.read" }
```

| Error | Meaning |
|---|---|
| `400 unsupported_grant_type` | Only `client_credentials` is accepted |
| `401 invalid_client` | Unknown, revoked or wrong secret |
| `400 invalid_scope` | A scope the client does not have |
| `400 unauthorized_client` | The pharmacy's plan has no API access |

A token can call only the public API; it can never call the staff endpoints.

## 3. Call the API

```http
GET /api/public/v1/items?page=1&pageSize=200
Authorization: Bearer <access_token>
```

Every list is paged: `page` from 1, `pageSize` up to 500 (default 100).

```json
{ "pageNumber": 1, "pageSize": 200, "hasMore": true, "items": [ … ] }
```

Read pages until `hasMore` is `false`.

| Endpoint | Filters | Fields |
|---|---|---|
| `items` | — | id, code, nameEn, nameAr, barcodes, scientificName, strength, dosageForm, unitsPerBox, sellingPrice, officialPrice, vatRate, isRxOnly, isActive |
| `stock` | `branchId` | branchId, itemId, itemCode, units (sellable, not expired), nearestExpiry |
| `sales` | `from`, `to` (UTC, at most 31 days; default the last day), `branchId` | id, branchId, soldAtUtc, total, vatTotal, customerId, lines, returned |
| `customers` | `createdSince` | id, fullName, mobile, marketingConsent, createdAtUtc |
| `orders` | `from`, `to` (at most 31 days) | id, branchId, channel, status, total, placedAtUtc |

**Rate limit (BR-INT-2):** per pharmacy, shared by all its clients: Pro 120 requests a minute,
Enterprise 600. Past it the answer is `429` with `Retry-After`.

## 4. Webhooks

An owner adds an endpoint in **Integrations → Webhooks** (up to 10):

```http
POST /api/integrations/webhooks
Content-Type: application/json

{ "url": "https://erp.example.com/rxsuite", "events": ["sale.created", "stock.low"] }
```

The answer shows the signing secret (`whsec_…`) once. The URL must be `https://` on a public host
name; RxSuite also refuses to connect to private or local addresses when it sends.

| Event | When | `data` |
|---|---|---|
| `sale.created` | A sale is completed at the counter | `saleId`, `branchId`, `total`, `vatTotal`, `soldAtUtc`, `customerId`, `lines[]` (`itemId`, `itemName`, `quantity`, `unit`, `lineTotal`) |
| `online_order.created` | A patient places an online or WhatsApp order | `orderId`, `branchId`, `channel`, `fulfilment`, `itemsTotal`, `deliveryFee`, `placedAtUtc` |
| `shift.closed` | A cashier closes a shift | `shiftId`, `branchId`, `expectedCash`, `countedCash`, `variance`, `closedAtUtc` |
| `stock.low` | The morning stock check finds items under their reorder level | `branchId`, `lowStockItems`, `date` |

Every request is a `POST` with this body:

```json
{ "event": "sale.created", "tenantId": 12, "occurredAtUtc": "2026-12-04T09:15:02Z", "data": { … } }
```

and these headers:

| Header | Content |
|---|---|
| `X-RxSuite-Event` | The event name |
| `X-RxSuite-Delivery` | The delivery id; the same id on a retry, so you can ignore repeats |
| `X-RxSuite-Signature` | `t=<unix seconds>,v1=<hex HMAC-SHA256>` |

**Checking the signature:** compute HMAC-SHA256 with your `whsec_…` secret over
`"<t>.<raw body>"`, compare it in constant time with `v1`, and refuse a `t` older than 5 minutes.

```csharp
var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}"));
var ok = CryptographicOperations.FixedTimeEquals(Convert.FromHexString(v1), mac);
```

**Retries:** answer any `2xx` within 10 seconds. Otherwise RxSuite tries again after 1, 5, 30, 120,
360 and 720 minutes, then marks the delivery failed (it can be resent from the delivery list).
After 20 failures in a row the endpoint is switched off and the owner is alerted. Redirects are not
followed.

## 5. Import files (INT-10)

Not part of the public API, but the same team usually does it: **Settings → Import** gives an Excel
template per kind (items, opening stock, customers, suppliers, prices). An upload is checked first
(`dryRun=true`); importing loads the valid rows and returns an Excel file listing each rejected row
with its reasons.
