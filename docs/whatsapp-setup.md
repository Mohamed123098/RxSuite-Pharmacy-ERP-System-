# Connecting WhatsApp and SMS

RxSuite sends refill reminders, order updates, offers, reports and staff alerts by WhatsApp (Meta's Cloud
API), and falls back to SMS (SMS Misr) when WhatsApp cannot deliver. Customers' WhatsApp messages to a
pharmacy become online orders. Setting it up has three parts: once for RxSuite, once per template, once
per pharmacy.

## 1. Once for RxSuite: the Meta app

1. In [Meta for Developers](https://developers.facebook.com/), create a **Business** app with the
   **WhatsApp** product, owned by RxSuite's business portfolio.
2. Under **WhatsApp → Configuration → Webhook**:
   - Callback URL: `https://<your API host>/api/webhooks/meta/whatsapp`
   - Verify token: any long random string. Put the same string in `Messaging:WhatsApp:VerifyToken`.
   - Subscribe to the **messages** field (it carries both customers' messages and status reports).
3. Put the **app secret** (App settings → Basic) in `Messaging:WhatsApp:AppSecret`. Meta signs every
   webhook with it, and RxSuite refuses anything not signed with it.

Keep both values out of source control: user secrets in development, environment variables or a key vault
in production (`Messaging__WhatsApp__AppSecret`, `Messaging__WhatsApp__VerifyToken`).

Optional: a **shared number** that sends for pharmacies that have not connected their own
(`Messaging:WhatsApp:SharedPhoneNumberId` and `SharedAccessToken`), and a shared SMS Misr account
(`Messaging:Sms:Shared*`). Leave them empty and such pharmacies send nothing until they connect.

## 2. Once per template: register them with Meta

Templates belong to the WhatsApp Business Account. Register each one in **WhatsApp Manager → Message
templates**, in **Arabic (ar)** and **English (en)**, under exactly these names. The wording is in
`src/RxSuite.Domain/Integrations/Integrations.cs` (`WhatsAppTemplates.All`):

| Name | Category | Variables, in order |
|---|---|---|
| `rx_refill_reminder` | Utility | customer name, medicine, runs out on, reorder link |
| `rx_order_update` | Utility | order number, what happened, link |
| `rx_campaign` | Marketing | customer name, offer text |
| `rx_report_summary` | Utility | report name, summary |
| `rx_staff_alert` | Utility | title, details |
| `rx_otp` | Authentication | code (Meta's own wording) |

Only **approved** templates can be sent. Until one is approved, its messages fail on WhatsApp and go by SMS.

## 3. Once per pharmacy: connect its number

The pharmacy's number is added to the WhatsApp Business Account (Meta's embedded sign-up, or by hand in
WhatsApp Manager). Then the owner opens **Integrations → WhatsApp** in RxSuite, or calls:

```http
PUT /api/integrations/WhatsApp
{ "provider": "Meta Cloud API",
  "credentials": { "phoneNumberId": "<from WhatsApp Manager>", "accessToken": "<system user token>", "language": "ar" } }
```

- `phoneNumberId` routes customers' messages to this pharmacy; one number belongs to one pharmacy.
- `accessToken`: a **system user** token with `whatsapp_business_messaging` permission (it does not
  expire like a user token). Stored encrypted, never shown again.
- `language`: the templates' language, `ar` (default) or `en`.

SMS, the same way:

```http
PUT /api/integrations/Sms
{ "provider": "SMS Misr", "credentials": { "username": "...", "password": "...", "sender": "<sender token>", "environment": "1" } }
```

`environment` is `2` for SMS Misr's test environment and `1` once the account is approved.

## Checking it works

- **Integrations → Health** shows each provider's state; three failures in a row mark it down and alert
  the owners.
- **Notifications → Log** shows every alert per channel with the message's own status: queued, sent,
  delivered, read or failed, and why it went by SMS.
- Send a WhatsApp message to the pharmacy's number: it appears in the online orders inbox.
