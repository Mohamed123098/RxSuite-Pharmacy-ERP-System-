<p align="center">
  <img src="docs/assets/banner.svg" alt="RxSuite - Cloud pharmacy management" width="100%">
</p>

<p align="center">
  <img alt=".NET 11" src="https://img.shields.io/badge/.NET-11-512BD4?style=for-the-badge&logo=dotnet&logoColor=white">
  <img alt="C#" src="https://img.shields.io/badge/C%23-ASP.NET%20Core-239120?style=for-the-badge&logo=csharp&logoColor=white">
  <img alt="Dapper" src="https://img.shields.io/badge/Dapper-stored%20procedures%20only-0E7C73?style=for-the-badge">
  <img alt="SQL Server" src="https://img.shields.io/badge/SQL%20Server-97%20tables%20%C2%B7%20268%20procs-CC2927?style=for-the-badge">
  <img alt="React" src="https://img.shields.io/badge/React-TypeScript%20%2B%20Vite-61DAFB?style=for-the-badge&logo=react&logoColor=black">
</p>

<p align="center">
  <img alt="Architecture" src="https://img.shields.io/badge/architecture-Clean-0B4A46?style=flat-square">
  <img alt="Principles" src="https://img.shields.io/badge/principles-SOLID-0B4A46?style=flat-square">
  <img alt="Tenancy" src="https://img.shields.io/badge/tenancy-multi--tenant-F2A33A?style=flat-square">
  <img alt="Spec" src="https://img.shields.io/badge/spec-BRD%20v1.1-45605E?style=flat-square">
  <a href="https://github.com/Mohamed123098/RxSuite-Pharmacy-ERP-System-/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/Mohamed123098/RxSuite-Pharmacy-ERP-System-/actions/workflows/ci.yml/badge.svg"></a>
  <img alt="Stage" src="https://img.shields.io/badge/stage-core%20slice-F2A33A?style=flat-square">
  <img alt="Behaviour checks" src="https://img.shields.io/badge/behaviour%20checks-185%20passing-2E7D32?style=flat-square">
</p>

<p align="center">
  <a href="#-what-is-rxsuite">About</a> ·
  <a href="#-architecture">Architecture</a> ·
  <a href="#-how-a-request-travels">Request flow</a> ·
  <a href="#-design-patterns">Patterns</a> ·
  <a href="#-run-it">Run it</a> ·
  <a href="#-api">API</a> ·
  <a href="#-brd-coverage">BRD coverage</a> ·
  <a href="#-verification-status">Status</a>
</p>

---

## 💊 What is RxSuite

RxSuite is a cloud, multi-tenant pharmacy management platform for Egyptian pharmacies. This
repository holds its **back end**, built from **RxSuite BRD v1.1**, plus an empty React project for
the front end.

This build is the **core slice** the BRD's delivery plan puts first (months 1-6), plus
**prescriptions with clinical checks (8.6)**, the **digital controlled-drugs register (8.7)** and
**multi-branch transfers with HQ views (8.8)**, **insurance with monthly claims (8.10)**, **customers, loyalty
and credit accounts (8.11)**, **online orders with delivery (8.12)**, the **hospital inpatient pharmacy
(8.13)**, **reports with the owner's dashboard (8.14)**, **AI demand forecasting with reorder suggestions
(8.15)** and **notifications, a public API, webhooks and Excel imports (8.16)**, with working adapters for
**WhatsApp (Meta Cloud API)** and **SMS (SMS Misr)**. The section
[BRD coverage](#-brd-coverage) lists exactly what is built, what is partial and what is not started.

<table>
  <tr>
    <td align="center" width="16%">🏢<br><b>Platform</b><br><sub>Plans, sign-up, subscriptions, branches</sub></td>
    <td align="center" width="16%">🔐<br><b>Identity</b><br><sub>Roles, permissions, manager PIN, audit log</sub></td>
    <td align="center" width="16%">📦<br><b>Inventory</b><br><sub>Batches, FEFO, expiry, recalls</sub></td>
    <td align="center" width="16%">🚚<br><b>Purchasing</b><br><sub>Suppliers, orders, goods receipts</sub></td>
    <td align="center" width="16%">🧾<br><b>POS</b><br><sub>Shifts, sales, split payment, returns</sub></td>
    <td align="center" width="16%">🏛️<br><b>ETA</b><br><sub>Tax document queue and tracking</sub></td>
  </tr>
  <tr>
    <td align="center" colspan="2">🩺<br><b>Prescriptions</b><br><sub>Drug database, allergy and interaction alerts, partial dispensing and refills, encrypted images, labels</sub></td>
    <td align="center" colspan="2">🔐<br><b>Controlled drugs</b><br><sub>Append-only register with running balance, signed counts, mismatch alerts, inspector export</sub></td>
    <td align="center" colspan="2">🏬<br><b>Multi-branch</b><br><sub>Transfers with shortages, branch prices, stock matrix, rebalancing, branch comparison</sub></td>
  </tr>
  <tr>
    <td align="center" colspan="2">🔔<br><b>Notifications</b><br><sub>Alert centre, per-user channels, WhatsApp with SMS fallback, delivery log</sub></td>
    <td align="center" colspan="2">🔌<br><b>API and webhooks</b><br><sub>OAuth2 clients, scoped read API, signed webhooks with retries, health monitor</sub></td>
    <td align="center" colspan="2">📥<br><b>Import wizard</b><br><sub>Excel templates, check first, error file with the reason for every rejected row</sub></td>
  </tr>
</table>

| | |
|---|---|
| 🧱 **Stack** | .NET 11, ASP.NET Core Web API, SQL Server |
| 🗄️ **Data access** | Dapper with **stored procedures only**: 268 procedures, no SQL text in C# |
| 🏗️ **Design** | Clean Architecture, SOLID, twelve named design patterns |
| 🏬 **Tenancy** | Every table carries `TenantId`; the repositories add it to every call |
| 📝 **Code style** | Named `#region` blocks, XML summaries, comments that cite the BRD rule |

---

## 🏗️ Architecture

```mermaid
flowchart LR
    WEB["🖥️ RxSuite.Web<br/>React + TypeScript (empty)"]:::web
    API["🌐 RxSuite.Api<br/>controllers · bearer auth · background jobs"]:::api
    INF["🔌 RxSuite.Infrastructure<br/>Dapper repositories · unit of work"]:::infra
    APP["⚙️ RxSuite.Application<br/>use cases · pipeline · interfaces"]:::app
    DOM["💎 RxSuite.Domain<br/>entities · rules · FEFO · ETA states"]:::domain
    DB[("🗄️ SQL Server<br/>97 tables · 268 procedures")]:::db

    WEB -. "/api" .-> API
    API --> INF
    API --> APP
    INF --> APP
    APP --> DOM
    INF ==> DB

    classDef web fill:#61DAFB,stroke:#0B2F2E,color:#0B2F2E
    classDef api fill:#512BD4,stroke:#2E1A7A,color:#FFFFFF
    classDef infra fill:#F2A33A,stroke:#8A5A12,color:#0B2F2E
    classDef app fill:#0E7C73,stroke:#062B2A,color:#FFFFFF
    classDef domain fill:#062B2A,stroke:#7FE0D4,color:#FFFFFF
    classDef db fill:#CC2927,stroke:#7A1716,color:#FFFFFF
```

Dependencies point inward only. Domain references nothing. Application declares the interfaces it
needs (`IItemRepository`, `IUnitOfWork`, `ICurrentUser`, `IEtaGateway`); Infrastructure and Api
implement them. Api is the only place that knows every layer, and only to wire them together.

### Solution structure

```
RxSuite.sln
├─ Directory.Build.props        target framework, nullable, warnings as errors (all projects)
├─ Directory.Packages.props     all NuGet versions in one place
├─ database/
│  ├─ 001_Schema.sql            97 tables, keys, constraints, immutable audit and register triggers
│  ├─ 002_Seed.sql              plans, roles, permission matrix (BRD section 9), SAMPLE drug database
│  └─ StoredProcedures/         one file per module (01-16), one region per procedure
├─ .github/workflows/ci.yml     build, checks, SQL Server, smoke test, React build
├─ tools/
│  └─ RxSuite.PostmanExport     writes the Postman collection from the controllers and XML comments
├─ scripts/
│  ├─ db/deploy.sh              creates the database from the scripts
│  └─ ci/smoke.sh               end-to-end run against a live API
├─ tests/
│  └─ RxSuite.BehaviourChecks   532 checks of the use cases against in-memory repositories
├─ docs/
│  ├─ public-api.md             developer guide: OAuth2, the read API, webhooks and signatures
│  ├─ whatsapp-setup.md         connecting Meta's WhatsApp Cloud API and SMS Misr
│  ├─ postman/                  the Postman collection and environment for the front end
│  └─ assets/                   logo and banner
└─ src/
   ├─ RxSuite.Domain            entities, value rules, FEFO allocator, ETA status flow, BusinessRules
   ├─ RxSuite.Application       use cases (commands/queries), pipeline, repository interfaces
   ├─ RxSuite.Infrastructure    Dapper repositories, unit of work, hashing, clock
   ├─ RxSuite.Api               controllers, bearer-token auth, background jobs, composition root
   └─ RxSuite.Web               React + TypeScript (Vite) template, empty
```

---

## 🔁 How a request travels

```mermaid
flowchart LR
    C["Controller"]:::api --> D["IDispatcher"]:::app
    D --> G1["PermissionGuard"]:::guard
    G1 --> G2["ActiveUserGuard"]:::guard
    G2 --> G3["TenantWriteGuard"]:::guard
    G3 --> V["Validators"]:::app
    V --> T["Transaction"]:::infra
    T --> H["Handler"]:::app
    H --> R["Repositories"]:::infra
    R --> SP[("Stored procedures")]:::db

    classDef api fill:#512BD4,stroke:#2E1A7A,color:#FFFFFF
    classDef app fill:#0E7C73,stroke:#062B2A,color:#FFFFFF
    classDef guard fill:#062B2A,stroke:#7FE0D4,color:#FFFFFF
    classDef infra fill:#F2A33A,stroke:#8A5A12,color:#0B2F2E
    classDef db fill:#CC2927,stroke:#7A1716,color:#FFFFFF
```

| Guard | What it stops |
|---|---|
| 🛡️ `PermissionGuard` | A caller who is not logged in or lacks the permission the request asks for |
| 🚫 `ActiveUserGuard` | A disabled user, on the very next request (AC-USR-2) |
| 🔒 `TenantWriteGuard` | Any change by a read-only tenant; reads still work (BR-SUB-4) |

Every command runs in one database transaction: it commits on success and rolls back on a failure
result or an exception.

### A sale, step by step

```mermaid
sequenceDiagram
    autonumber
    actor Cashier
    participant API as Api
    participant H as CreateSale handler
    participant DOM as Domain
    participant DB as SQL Server

    Cashier->>API: POST /api/sales
    API->>H: dispatch (guards, validation, transaction)
    H->>DB: offline ID already saved? open shift?
    H->>DB: load items and batches
    H->>DOM: FEFO allocation (earliest expiry first)
    H->>DOM: discount limit, pharmacist rule
    Note over H,DOM: A manager or pharmacist PIN can approve an override
    H->>DOM: build receipt (totals, VAT, payments, change)
    H->>DB: save receipt, move stock, queue tax document, audit
    DB-->>H: committed
    H-->>Cashier: receipt
```

### ETA document states

Only these arrows are allowed (`Domain/Tax/EtaDocument.cs`).

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Draft
    Draft --> Queued
    Queued --> Submitted
    Queued --> Valid
    Queued --> Invalid
    Submitted --> Valid
    Submitted --> Invalid
    Invalid --> Queued: resubmit
    Valid --> Cancelled
    Cancelled --> [*]
```

### Dispensing a prescription (BRD 8.6, 8.7)

Everything below is decided before anything is saved, and saved in the sale's one transaction.

```mermaid
flowchart TD
    S([Sale with Rx-only or controlled items]):::start --> P{Prescription<br/>linked?}:::dec
    P -- no --> L{Record later allowed<br/>and seller is a pharmacist?}:::dec
    L -- no --> X1[Refused: Rx.PrescriptionRequired]:::stop
    L -- yes, not controlled --> D
    P -- yes --> C{Controlled item?}:::dec
    C -- yes --> CP{Seller is a licensed<br/>pharmacist? CTL-02}:::dec
    CP -- no --> X2[Refused: PharmacistOnly]:::stop
    CP -- yes --> CD{Patient ID, licence,<br/>Rx number, image? CTL-03}:::dec
    CD -- missing --> X3[Refused: DetailsMissing]:::stop
    CD -- complete --> A
    C -- no --> A[Clinical checks RX-02<br/>+ CTL-08 limits]:::step
    A --> O{Major or contraindicated<br/>alerts answered? BR-RX-2}:::dec
    O -- no --> X4[Refused: OverrideRequired]:::stop
    O -- yes --> D[Take quantities off the prescription RX-06]:::step
    D --> W[(Sale + dispense record<br/>+ register entries)]:::save

    classDef start fill:#512BD4,stroke:#2E1A7A,color:#FFFFFF
    classDef dec fill:#F2A33A,stroke:#8A5A12,color:#0B2F2E
    classDef step fill:#0E7C73,stroke:#062B2A,color:#FFFFFF
    classDef stop fill:#CC2927,stroke:#7A1716,color:#FFFFFF
    classDef save fill:#062B2A,stroke:#7FE0D4,color:#FFFFFF
```

| Check (RX-02) | Severity | Example |
|---|---|---|
| Allergy to the ingredient or its class | Contraindicated | Penicillin allergy + amoxicillin (AC-RX-1) |
| Drug–drug interaction, new items or current medicines | From the database | Warfarin the patient already takes + aspirin |
| Duplicate therapy | Major (same ingredient), moderate (same class) | Two brands of amoxicillin |
| Age | Major | Aspirin under 16 |
| Maximum daily dose | Major | 2 × 400 mg ibuprofen 4 times a day |
| Controlled limits (CTL-08) | Major | Over 20 units per prescription or 30 per patient per month |

Major and contraindicated alerts need an override with a reason; the alerts shown and the reasons
are stored with the dispense and in the audit trail.

### The controlled register

| Movement | Entry | Written by |
|---|---|---|
| Goods received | Purchase, in | `ReceiveGoods`, pharmacist only |
| Sold on a prescription | Dispense, out, with patient ID, prescriber licence, Rx number, date and image | `CreateSale`, pharmacist at the till |
| Expired or damaged | Destruction, out | `AdjustStock`, pharmacist only |
| Count correction | Adjustment, in or out | `AdjustStock`, pharmacist only |
| Wrong details | Correction pointing to the original entry | `CorrectRegisterEntry` |

The running balance is worked out by the stored procedure under a lock, so two tills never start
from the same balance, and a database trigger refuses any update or delete, Owner included
(BR-CTL-2). Signed balance checks are immutable too.

### Transfers between branches and the warehouse (BRD 8.8)

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Requested: branch asks (US-MBR-2)
    [*] --> Approved: direct transfer by HQ (MBR-04)
    Requested --> Approved: HQ approves
    Requested --> Rejected
    Requested --> Cancelled
    Approved --> Cancelled
    Approved --> InTransit: ship, FEFO batches
    InTransit --> Received: all arrived
    InTransit --> ReceivedWithShortage: less arrived (AC-MBR-1)
    Received --> [*]
    ReceivedWithShortage --> [*]
```

- **In transit** stock has left the source and is not yet sellable at the destination, but it still
  counts in the tenant total on the stock matrix (BR-MBR-1).
- The destination receives **the same batch number, expiry and cost** (BR-MBR-2).
- A shortage needs a note; the source branch and HQ see it in the audit trail and in the transfers
  list filtered on `ReceivedWithShortage`.
- Controlled items are shipped and received by a **pharmacist at each end**, with a register entry at
  both branches (BR-MBR-3).

### Insurance at the till and the monthly claim (BRD 8.10)

```mermaid
flowchart LR
    A[Card + plan valid today?] -->|no| X1[Refused]
    A -->|yes| B{Insurer API?}
    B -->|yes| C[API answer]
    B -->|no| D[Phone call:<br/>reference number]
    C --> E[Contract prices<br/>BR-INS-2]
    D --> E
    E --> F[Split per line:<br/>coverage, formulary,<br/>pre-approval, limits]
    F --> G[Insurer share on credit<br/>Patient pays the rest]
    G --> H[(Insurance sale<br/>Unclaimed)]
    H --> I[Monthly batch per insurer<br/>no Rx image = excluded]
    I --> J[Submit + CSV file]
    J --> K[Insurer payment:<br/>paid / rejected per sale]
    K -->|rejected| L[Resubmit<br/>next batch]
```

- **AC-INS-1:** a 200 EGP item on an 80% plan puts 160 EGP on the insurer's credit, and the cashier
  collects 40 EGP. The cashier never types the insurance amount; the system adds it.
- Coverage per line follows the item: **prescription, over the counter or controlled**. An item
  **excluded** from the plan, or missing from a **closed** formulary, is paid in full by the patient
  (BR-INS-1). An item that **requires approval** is covered only up to the approved quantity.
- After the coverage come the **per-visit limit**, what is left of the **annual limit** (Cairo calendar
  year) and the **fixed co-pay**.
- A pre-approval belongs to one card and is **used once**; the sale that used it is stored on it.
- A claim batch takes the insurer's unclaimed sales up to the end of the month. Sales without a
  prescription image are listed as excluded (BR-INS-3). A rejected amount is resubmitted into the next
  batch, and what was already paid is kept.

### Customers, points and the account (BRD 8.11)

```mermaid
flowchart LR
    A[Cashier types the mobile<br/>US-CRM-1] --> B[Customer on the receipt<br/>or from Rx / insurance card]
    B --> C{Pays with}
    C -->|points| D[Oldest points first<br/>value = points x point value]
    C -->|account| E[Within the credit limit]
    C -->|cash, card...| F[Receipt saved]
    D --> F
    E --> F
    F --> G[Points earned on what<br/>the customer paid]
    F --> H[Refill reminder:<br/>runs out - 5 days]
    H --> I{Reminder consent?}
    I -->|yes| J[(WhatsApp / SMS queue<br/>9:00 - 21:00 Cairo)]
    I -->|no| K[Skipped, reason kept]
```

- **One person, one record.** The customer is the same patient record that prescriptions, insurance
  cards and the controlled register use, so the history is complete in every branch (CRM-03).
  Mobiles are stored as 11 digits (`+20 100…` and `0100-…` are the same customer) and are unique.
- **Health data** (allergies, conditions, refill reminders) is shown and changed only by pharmacists
  and the owner (BR-CRM-2). A cashier sees the profile, points and account without it.
- **Points** are earned on what the customer actually paid: the insurer's share and points spent do
  not earn points. Each category has a multiplier (controlled medicines earn 0 by default), some items
  can be excluded, and a tier (Silver, Gold…) multiplies the rate from its yearly threshold. Every
  earning is a lot with its own expiry; spending uses the oldest points first; a nightly job writes off
  what expired. A return takes back the points the returned part earned.
- **Credit account:** a limit per customer; a sale can go on the account up to the limit; payments in
  cash go into the cashier's shift as a pay-in, so the drawer still balances; the statement shows the
  running balance. What points or the account paid is refunded to the account, never as cash.
- **AC-CRM-1:** 30 days' supply on 1 March gives a reminder on 26 March (5 days' notice), only with the
  customer's reminder consent. Days of supply come from the prescription's dose; a pharmacist can add
  one by hand for other medicines. A refill replaces the waiting reminder.
- **Campaigns** go to a segment (a condition such as diabetes, inactive N days, a branch, a tier) and
  only to customers with marketing consent (BR-CRM-1).
- **Privacy requests:** a JSON export of everything held; anonymisation removes personal and health
  data, forfeits points, stops messages and deletes card images, while receipts, prescriptions and
  the controlled register keep their own records (BR-CRM-3).

### Online orders and delivery (BRD 8.12)

```mermaid
stateDiagram-v2
    direction LR
    [*] --> New: app / web / WhatsApp / phone
    New --> Quoted: pharmacy prices it<br/>(Rx items: pharmacist, BR-ONL-1)
    New --> Confirmed: catalogue order,<br/>no Rx items
    Quoted --> Confirmed: customer accepts
    Quoted --> Preparing: paid by link (AC-ONL-1)
    Confirmed --> Preparing
    Preparing --> Ready
    Ready --> OutForDelivery: driver on a run
    Ready --> Delivered: picked up at the counter
    OutForDelivery --> Delivered: receipt on the driver's run
    OutForDelivery --> Ready: nobody at the door
    New --> Cancelled
    Quoted --> Cancelled
    Confirmed --> Cancelled: stock released,<br/>online payment refunded
    Preparing --> Cancelled
    Ready --> Cancelled
```

- **One inbox for every channel** (US-ONL-3). A web or app order is routed to the branch that covers the
  area and has the items, then the quickest zone (ONL-05). A WhatsApp message waits unassigned until
  someone reads the prescription photo and routes it. Late orders come first: the SLA timer runs from
  the last status change (15 min to price, 10 to start, 30 to prepare, 15 to send out, then the zone's ETA).
- **The public catalogue lists over-the-counter items only** (ONL-11). Prescription medicines are ordered
  by sending the prescription; the pharmacist reads it, prices it and reviews it (BR-ONL-1). Controlled
  medicines are never sold online.
- **Stock leaves the shelf at confirmation** (BR-ONL-3) and comes back if the order is cancelled. The
  receipt is made on delivery from the reserved batches, so nothing is deducted twice and a cancelled
  order never had a tax receipt to undo.
- **A driver's run is a shift** (ONL-08): cash on delivery is the run's cash, the delivery fee goes in as
  a pay-in, and ending the run is counting the cash like closing a till (a variance above the tolerance
  needs a manager's PIN).
- **The patient's side has no login**: the shop is identified by the pharmacy in the URL, an order by a
  128-bit tracking token, and the public routes are limited to 60 requests a minute per caller. The
  customer gets a WhatsApp message at every step (ONL-09), with the payment link when paying online.

### Hospital inpatient pharmacy (BRD 8.13)

```mermaid
flowchart LR
    HIS["🏥 HIS<br/>(HL7 A01/A02/A03)"] -->|admit · transfer · discharge| ADM["🛏️ Admission<br/>ward · bed · MRN · payer"]
    DOC["👨‍⚕️ Doctor / nurse"] -->|drug · dose · route · every N h<br/>STAT / PRN / discharge| ORD["📝 Medication order"]
    ADM --> ORD
    ORD --> Q{"🔎 Pharmacist verifies<br/>clinical checks + duplicate order"}
    Q -->|reject| X["❌ Rejected"]
    Q -->|verify, overrides with reasons| CART["🧺 24-hour cart<br/>labels per patient (AC-HSP-1)"]
    ORD -.->|STAT: issue now,<br/>verify within 60 min| DOSE
    CART -->|send| DOSE["💊 Unit doses<br/>FEFO, ward issue"]
    DOSE --> MAR["📋 MAR<br/>given · held · refused"]
    DOSE -->|unused| RET["↩️ Return to stock"]
    DOSE --> BILL["💰 Bill = issued − returned<br/>(BR-HSP-2) → CSV for the HIS"]
    RET --> BILL
```

- **A hospital is a branch of type Hospital** with wards and beds. The ward/bed board shows who is in
  each bed and how many orders wait for the pharmacist. An admission holds the MRN, the bed, the payer
  (self-pay, insurance card, or the HIS account) and the HIS visit number, so the HIS's integration
  engine can send HL7 ADT messages as calls with a service account. One patient per bed and one stay per
  patient at a time are enforced in the database as well.
- **Orders** have drug, dose, route, frequency, start and stop, prescriber and the STAT / PRN / discharge
  flags (HSP-02). The pharmacist's queue runs **the counter's checks** (allergies, interactions,
  duplicate therapy, age, daily dose) with the patient's other active orders as current medicines, plus
  a **duplicate-order check** (HSP-03). Major alerts need a reason, kept on the order.
- **Nothing reaches the ward unverified, except a STAT dose** (BR-HSP-1): it leaves once, at once, and
  waits in the queue, flagged overdue after 60 minutes and shown first.
- **The 24-hour cart** lists every scheduled dose time not issued yet, per patient, with the label text
  and a pick list (AC-HSP-1: every 8 hours → 3 doses). Sending it takes each dose from stock First-Expiry-
  First-Out and records the batch, so a dose time is never issued twice.
- **The nurse's MAR** records each dose as given, held or refused, with the time and the reason (HSP-06).
  Unused doses come back to stock and off the bill (HSP-07); **the bill is doses issued minus doses
  returned** (BR-HSP-2), exported as a CSV for the HIS billing interface (HSP-08).
- **Discharge** stops the ward orders and keeps the discharge medicines for the print in English and
  Arabic with the allergies (HSP-09).

### Reports and the owner's dashboard (BRD 8.14)

```mermaid
flowchart LR
    U["👤 User"] -->|branches they may see<br/>BR-REP-1| SCOPE{"🔒 Branch scope"}
    SCOPE --> DASH["📱 Dashboard<br/>today · month · by hour<br/>top 10 · branches · alerts"]
    SCOPE --> LIB["📚 Report library<br/>13 reports + linked ones"]
    LIB --> VIEW["👀 Viewer (JSON)"]
    LIB --> XLS["📗 Excel (RTL, Arabic)<br/>📄 CSV"]
    SALE["🧾 Sale"] -->|batch cost kept<br/>BR-REP-2| FACTS[("Sales facts<br/>net − cost = profit")]
    FACTS --> DASH
    FACTS --> LIB
    JOB["⏰ Every minute"] -->|due schedules| SUM["📊 Summary of yesterday<br/>+ alerts"]
    SUM -->|WhatsApp / SMS, any hour| OWNER["📲 Owner 08:00<br/>(AC-REP-1)"]
```

- **The dashboard** (REP-01, REP-02) comes in one call for a phone: today and the month so far (sales,
  returns, net sales without VAT, gross profit and margin, receipts, average basket), sales by Cairo hour,
  the top 10 items, the branches side by side, and the alerts — stock value, near-expiry value, items at
  their reorder level, e-receipts the ETA has not accepted, insurance not yet paid. One branch, or every
  branch the user may see.
- **Profit uses the cost at the time of sale** (BR-REP-2): each receipt line now keeps the cost of the
  batches it took, so a later price change does not rewrite last month's profit. A return gives back its
  share of that cost.
- **The library** (REP-03 to REP-05) is one catalogue: sales by item, category, cashier, branch, hour, day
  or customer (net of returns, with discounts and margin); takings by payment method; returns; discounts;
  stock on hand at cost and at shelf price; expiry by period; dead stock; slow movers with days of cover;
  stock adjustments; purchases by supplier, item or branch; purchase price changes; bonus received; and
  supplier ageing. Each report has its own permission, filters (period, branch, item, supplier, cashier,
  look-back days) and Arabic and English column titles. Reports owned by other modules (insurance claims
  and ageing, the controlled register, customer credit, branch comparison, e-receipts) are listed with
  their address (REP-06).
- **Every report exports** (REP-07) to an Excel workbook (right-to-left with Arabic headings, real
  numbers and dates, a totals row, the header frozen) or a CSV that opens in Excel with Arabic intact.
  Exports are logged.
- **Branch scope** (BR-REP-1): the application works out the branches a user may see and every query is
  filtered by them before anything is added up. Supplier ageing covers the whole chain, so only users who
  see every branch get it.
- **Scheduled reports** (REP-08, AC-REP-1): a daily, weekly or monthly summary at a Cairo time, by
  WhatsApp or SMS, to up to 10 mobiles. The message job queues it on time and sends it at once; customer
  messages still wait for the allowed hours. A run that was missed (server down) runs once, then the
  schedule moves to its next time.

### AI demand forecasting and reorder suggestions (BRD 8.15)

```mermaid
flowchart LR
    H[("📈 Weekly sales per item<br/>2 years · net of returns<br/>+ ward issues")] --> CAT["🗂️ Category seasons<br/>month · Ramadan · Eids · holidays"]
    H --> M{"Weeks of history?"}
    CAT --> M
    M -->|"≥ 8 weeks (BR-AI-1)"| F["🔮 Forecast 4–12 weeks<br/>damped trend or Croston<br/>range · MAPE · WAPE"]
    M -->|"< 8 weeks"| MM["📏 Min / max levels"]
    F --> P["🧮 Order = demand for lead time + review<br/>+ safety stock − on hand − on order<br/>→ boxes, supplier minimum"]
    MM --> P
    FB["👍 Past decisions (AI-06)"] --> P
    P --> S["💡 Suggestion + reason (AR/EN)"]
    S -->|accept · edit · reject| U["👤 Clerk"]
    U -->|"order accepted (BR-AI-2)"| PO["🧾 Purchase orders<br/>one per supplier → approval"]
    F --> C["🅰️ ABC / XYZ · dead · slow"]
```

- **Every night each dispensing branch is forecast** (or on demand): its weekly sales of the last two
  years, Saturday to Friday, net of returns; a hospital pharmacy's ward issues count as demand too.
- **Seasons are learned per category** (ATC therapeutic group, else OTC/Rx) from all its items together
  (AI-02): each month against the year around it, and Ramadan, Eid al-Fitr, Eid al-Adha and public
  holidays (Coptic Christmas, Sham el-Nessim and the fixed ones) against the weeks around them. The
  Hijri dates come from the Umm al-Qura calendar, so Ramadan moves eleven days a year by itself.
  While there is little data, each effect is pulled toward "no effect".
- **Each item is forecast** for 4 to 12 weeks (AI-01): damped-trend exponential smoothing on its
  de-seasonalised history; Croston's method when it sells in few weeks; and its own average with the
  category's season when it is new (under 8 weeks). Every week has an 80% range, and the item shows the
  MAPE and WAPE of the last 12 weeks' one-week-ahead forecasts (AI-05).
- **Suggestions** (AI-03, AC-AI-1): demand for the supplier's lead time plus the review period, plus
  safety stock (95% service), minus on hand and on order, in whole boxes and at least the supplier's
  minimum. Each says why, in Arabic and English. A branch with under 8 weeks of history uses its
  min/max levels instead (BR-AI-1).
- **Users decide** (AI-06): accept, edit or reject; the median of an item's last decisions scales its
  next suggestion (between ×0.5 and ×1.5), and the reason says so. Accepted suggestions become purchase
  orders, one per supplier, which then need the usual approval; **a run never orders** (BR-AI-2).
- **ABC/XYZ** (AI-04): A/B/C by the year's sales value (80/15/5%), X/Y/Z by how much weekly demand varies;
  dead stock (no sale in 90 days) and slow stock (over 180 days of cover), as a matrix and a list.

### Notifications, API, webhooks and imports (BRD 8.16)

```mermaid
flowchart LR
    subgraph Events
      E1["📉 Low stock · near expiry"]
      E2["💵 Shift variance"]
      E3["🛒 Online order"]
      E4["🏛️ ETA rejected"]
      E5["🔌 Integration down"]
    end
    Events --> N["🔔 Notifier<br/>who has the permission<br/>and sees the branch"]
    N --> P{"Each user's channels<br/>(US-INT-1)"}
    P -->|in app| BELL["🔔 Bell"]
    P -->|WhatsApp · SMS| Q[("📨 Message queue")]
    Q -->|"template + values (INT-02)"| META["💬 Meta Cloud API"]
    Q -->|plain text| SMS["📱 SMS Misr (INT-03)"]
    META -.->|refused or undeliverable| SMS
    META -->|"signed webhook:<br/>delivered · read · failed"| LOG["🧾 Delivery log (BR-INT-1)"]
    META -->|customer's message or photo| ORD["🛒 Online order (ONL-03)"]
    Events --> W["🪝 Webhooks<br/>HMAC-signed · retried"]
    W --> HM["🩺 Health monitor (INT-11)"]
    Q --> HM
    HM -->|3 failures| E5
    ERP["🏢 Chain ERP"] -->|OAuth2 client credentials| API["🔌 Public API<br/>scopes · per-tenant rate (BR-INT-2)"]
    XL["📥 Excel / CSV"] --> CHK["✅ Check every row"] -->|valid rows| DB[("💾")]
    CHK -->|rejected rows + reasons| ERR["📄 Error file (AC-INT-1)"]
```

- **Notification centre** (INT-01): low stock and near expiry (every morning, per branch), a shift closed
  over the variance tolerance, a new online order, an ETA rejection, an integration going down and an
  import finishing. Each goes to the users who hold the matching permission and can see the branch.
  Each user picks the channels per alert (in app, WhatsApp, SMS, e-mail, push) or switches it off;
  the same alert is never raised twice for the same day and branch.
- **WhatsApp and SMS** (INT-02, INT-03): the adapters for **Meta's WhatsApp Cloud API** and **SMS Misr**
  are written. Each pharmacy connects its own number and SMS account on the Integrations screen; RxSuite's
  own shared accounts can stand in for a pharmacy without one. On WhatsApp every message goes as its approved
  template with its values (refill reminder, order update, offer, report, alert); by SMS as plain text.
  When WhatsApp refuses a message, or reports later that it could not deliver it, the same message goes
  again by SMS, and the log says why. A pharmacy with no provider at all does not hold up the queue: its
  messages wait 30 minutes and try again. See the [WhatsApp setup guide](docs/whatsapp-setup.md).
- **Meta's webhook** (BR-INT-1, ONL-03): one signed address for every pharmacy's number. Delivered and read
  reports update each message; a customer's message (text, or a prescription photo fetched from Meta)
  becomes an online order in the pharmacy whose number it was sent to.
- **Delivery log** (BR-INT-1): every alert, per user and channel, with the message queue's own status
  (queued, sent, delivered, failed), or "no provider" for a channel nothing is connected to.
- **Integration settings and health** (INT-11): credentials are stored encrypted (ASP.NET Data
  Protection) and the screen only shows which fields are filled. Each integration records its last
  success and error; three failures in a row mark it down and alert the owners. The screen also
  shows how many messages and webhooks are waiting or failed.
- **Public API** (INT-09, BR-INT-2): the owner creates clients with scopes; a client swaps its id and
  secret for a one-hour token (OAuth2 client credentials) and reads items, stock, sales, customers and
  online orders, 500 rows a page at most. Only Pro and Enterprise plans have the API; the rate limit is
  per pharmacy (120 or 600 a minute). The token cannot reach staff endpoints, and revoking a client
  stops it at once. The [developer guide](docs/public-api.md) describes it all.
- **Webhooks** (INT-09): `sale.created`, `online_order.created`, `shift.closed` and `stock.low`, each
  signed with HMAC-SHA256 and retried after 1, 5, 30, 120, 360 and 720 minutes. Only `https` to a
  public host; the sender refuses private addresses and redirects. After 20 failures the endpoint is
  switched off and the owner told.
- **Import wizard** (INT-10, AC-INT-1): an Excel template per kind (items, opening stock with batches,
  customers, suppliers, prices). The upload is checked first: barcodes by their GTIN check digit, codes
  and barcodes against the catalogue and the rest of the file, dates, numbers (Arabic digits too),
  expiry in the future. Importing then loads the valid rows and gives an Excel file listing every
  rejected row with its row number and reasons.

---

## 🧩 Design patterns

| Pattern | Where | Why |
|---|---|---|
| 📮 Mediator | `Application/Pipeline/Pipeline.cs` (`Dispatcher`) | Controllers and jobs never reference a handler |
| ⛓️ Chain of Responsibility | `IRequestGuard` and its three guards | A new cross-cutting rule is a new class |
| 🎁 Decorator | `RequestPipeline<,>` | Guards, validation and the transaction wrap every handler |
| ↔️ CQRS (light) | `ICommand<T>` / `IQuery<T>`, `Application/Features` | One small handler per use case; queries return DTOs |
| 🗃️ Repository | `Application/Abstractions/Persistence.cs`, `Infrastructure/Persistence/Repositories` | Use cases never see SQL |
| 🧾 Unit of Work | `Infrastructure/Persistence/Connection/DbSession.cs` | All procedures of a command share one transaction |
| 📐 Template | `StoredProcedureRepository`, `PeriodicJob` | One way to call a procedure; one loop for background jobs |
| 🏭 Factory | `SqlConnectionFactory` | One class knows the database vendor |
| 🔌 Adapter | `CurrentUser`, `SecretHasher`, `WhatsAppCloudClient`, `SmsMisrClient`, `UnconfiguredEtaGateway` | HTTP, hashing, WhatsApp, SMS and ETA sit behind Application interfaces |
| 🚦 State | `Domain/Tax/EtaDocument.cs` | Only the status arrows of BRD Figure 15 are allowed |
| ✅ Result | `Domain/Common/Result.cs` | Expected failures without exceptions |
| ⚙️ Options | `Domain/Rules/BusinessRules.cs`, `appsettings.json` | The BRD's numbers are configuration |

### SOLID

| | Principle | In this code |
|---|---|---|
| **S** | Single responsibility | One handler per use case; controllers only translate HTTP; entities own their rules |
| **O** | Open/closed | A new use case is a new file in `Features` (found by scanning); a new guard is a new class |
| **L** | Liskov substitution | Every repository, guard and gateway can replace its interface without the caller noticing |
| **I** | Interface segregation | Small interfaces per aggregate (`IShiftRepository`, `ISaleRepository`...), `ICurrentUser`, `IClock` |
| **D** | Dependency inversion | Application and Domain depend on abstractions; Infrastructure and Api depend on them |

### Code conventions

Every class is split into named `#region` blocks, every type has an XML summary saying what it is and
why, and comments cite the BRD requirement they implement (`POS-04`, `BR-INV-3`, `AC-PUR-2`...).
A use case lives in one file with the regions `Command`/`Query`, `Validator`, `Handler`.

---

## 🚀 Run it

**You need:** .NET 11 SDK, SQL Server, Node.js (for the front end only).

1. **Database.** One script creates the `RxSuite` database and runs the schema, the seed and every
   procedure file in order, then checks that no procedure names a missing object:

   ```bash
   SQLCMD="sqlcmd -S localhost -U sa -P <password> -C" scripts/db/deploy.sh
   ```

   (On Windows with SQL Server Management Studio: run `001_Schema.sql`, `002_Seed.sql`, then each file
   in `database/StoredProcedures` from 01 to 16.)
2. **Prices.** Set plan prices in `dbo.Plans` (the BRD leaves them "TBC"; they are seeded as 0).
3. **Settings.** Set `ConnectionStrings:Default` (and `Webhooks:PaymentSecret`) in
   `src/RxSuite.Api/appsettings.json`, and the image key outside source control:

   ```bash
   dotnet user-secrets --project src/RxSuite.Api init
   dotnet user-secrets --project src/RxSuite.Api set "PrescriptionImages:Key" "$(openssl rand -base64 32)"
   ```
4. **API.**

   ```bash
   dotnet run --project src/RxSuite.Api
   ```

   It listens on https://localhost:7080. Walk through `src/RxSuite.Api/RxSuite.Api.http`: sign up,
   log in, create an item, receive goods, open a shift, sell, return; then steps 14-27 for a
   prescription with an allergy alert, and the controlled register; steps 28-33 for a transfer with a
   shortage, branch prices and the HQ views. OpenAPI: `/openapi/v1.json`.
5. **Front end.**

   ```bash
   cd src/RxSuite.Web
   npm install
   npm run dev
   ```

   It runs on http://localhost:5173 and proxies `/api` to the API.
6. **Checks.**

   ```bash
   dotnet run --project tests/RxSuite.BehaviourChecks      # 532 checks, no database needed
   HOST=https://localhost:7080 scripts/ci/smoke.sh          # end to end on a running API and database
   ```

---

## 🌐 API

> [!TIP]
> **Front end:** import [`docs/postman/RxSuite.postman_collection.json`](docs/postman/RxSuite.postman_collection.json)
> and [`RxSuite.postman_environment.json`](docs/postman/RxSuite.postman_environment.json) into Postman. All 204
> requests have an example body and answer, their permission, and their fields explained. *Log in* saves the token
> for every other request. The collection is generated from the code (`tools/RxSuite.PostmanExport`), and CI
> fails if it is out of date. CI also runs every request against SQL Server and allows no server error.

| Area | Endpoints |
|---|---|
| 🌍 Public | `GET /api/public/plans`, `POST /api/public/sign-up`, `POST /api/auth/login` |
| 🏢 Platform | `GET /api/subscription`, `GET/POST /api/branches`, `POST /api/webhooks/subscription-payment` |
| 👥 Users | `GET/POST /api/users`, `POST /api/users/{id}/disable`, `GET /api/audit-log` |
| 💊 Items | `POST /api/items`, `PUT /api/items/{id}/price`, `GET /api/items/search` |
| 📦 Stock | `GET /api/stock/card`, `GET /api/stock/alerts`, `POST /api/stock/batches/{id}/adjust`, `POST /api/stock/recalls` |
| 🚚 Purchasing | `GET/POST /api/suppliers`, `GET/POST /api/purchase-orders`, `POST /api/purchase-orders/{id}/approve`, `POST /api/goods-receipts` |
| 🧾 POS | `POST /api/shifts`, `GET /api/shifts/{id}`, `POST /api/shifts/{id}/cash-movements`, `POST /api/shifts/{id}/close`, `POST /api/sales`, `GET /api/sales/{id}`, `POST /api/sales/{id}/returns` |
| 🏛️ ETA | `GET /api/eta-documents`, `POST /api/eta-documents/{id}/resubmit` |
| 🩺 Drugs and checks | `GET /api/drugs`, `POST /api/clinical-checks` |
| 🧑‍⚕️ Patients | `GET/POST /api/patients`, `GET /api/patients/{id}`, `POST /api/patients/{id}/allergies`, `GET/POST /api/prescribers` |
| 📄 Prescriptions | `POST /api/prescriptions`, `GET /api/prescriptions/{id}`, `GET /api/prescriptions/open`, `POST /api/prescriptions/{id}/cancel`, `POST /api/prescriptions/{id}/images`, `GET /api/prescriptions/{id}/images/{imageId}`, `GET /api/sales/{id}/labels` |
| 🚚 Transfers | `POST /api/transfers/requests`, `POST /api/transfers/direct`, `GET /api/transfers`, `GET /api/transfers/{id}`, `POST /api/transfers/{id}/approve`, `.../reject`, `.../cancel`, `.../ship`, `.../receive` |
| 🏬 Branches and HQ | `PUT /api/branches/{branchId}/items/{itemId}/settings`, `GET /api/hq/stock-matrix`, `GET /api/hq/rebalancing`, `GET /api/hq/branch-performance` |
| 🛡️ Insurance | `GET/POST /api/insurance/insurers`, `POST /api/insurance/plans`, `POST /api/insurance/cards`, `GET /api/insurance/patients/{id}/cards`, `POST /api/insurance/cards/{id}/image`, `GET /api/insurance/cards/{id}/eligibility` |
| ✅ Pre-approvals | `GET/POST /api/insurance/pre-approvals`, `POST /api/insurance/pre-approvals/{id}/decision`, `POST /api/insurance/pre-approvals/{id}/document` |
| 💰 Claims | `POST /api/insurance/claims/batches`, `GET /api/insurance/claims/batches/{id}`, `.../submit`, `.../export`, `.../payments`, `POST /api/insurance/claims/resubmit`, `GET /api/insurance/claims/report`, `GET /api/insurance/claims/ageing` |
| 👤 Customers | `GET/POST /api/customers`, `GET/PUT /api/customers/{id}`, `GET/POST /api/customers/{id}/consents`, `POST /api/customers/{id}/conditions`, `DELETE /api/customers/{id}/conditions/{code}`, `GET /api/customers/{id}/purchases` |
| ⭐ Points | `GET/PUT /api/loyalty/program`, `GET /api/customers/{id}/points`, `POST /api/customers/{id}/points/adjustments` |
| 💳 Accounts | `PUT /api/customers/{id}/credit-limit`, `POST /api/customers/{id}/credit/payments`, `.../credit/adjustments`, `GET /api/customers/{id}/credit/statement`, `GET /api/customers/credit-balances` |
| 📣 Messages | `GET/POST /api/refill-reminders`, `POST /api/campaigns/preview`, `GET/POST /api/campaigns`, `POST /api/campaigns/{id}/send` |
| 🛒 Shop (no login) | `GET /api/public/shops/{tenantId}/catalogue`, `GET .../delivery-options`, `POST /api/public/shops/{tenantId}/orders`, `GET /api/public/orders/{token}`, `POST /api/public/orders/{token}/rating` |
| 📥 Online orders | `GET /api/online-orders`, `GET /api/online-orders/{id}`, `GET .../images/{n}`, `POST .../assign`, `.../quote`, `.../confirm`, `.../advance`, `.../dispatch`, `.../pickup`, `.../cancel`, `.../refund`; `GET/POST /api/delivery-zones`, `PUT /api/delivery-zones/{id}` |
| 🛵 Driver | `POST /api/driver/runs`, `GET /api/driver/deliveries`, `POST /api/driver/deliveries/{id}/delivered`, `.../return`, `GET /api/driver/runs/{id}`, `POST /api/driver/runs/{id}/end` |
| 🏥 Wards and admissions | `GET/POST /api/hospital/wards`, `POST /api/hospital/wards/{id}/beds`, `GET /api/hospital/wards/{id}/board`, `POST /api/hospital/admissions`, `GET /api/hospital/admissions/{id}`, `GET /api/hospital/admissions/by-visit`, `POST .../transfer`, `.../discharge` |
| 📝 Ward orders | `POST /api/hospital/orders`, `GET /api/hospital/orders/verification-queue`, `POST /api/hospital/orders/{id}/verify`, `.../reject`, `.../stop`, `.../doses?kind=Stat\|Prn` |
| 🧺 Carts and MAR | `GET/POST /api/hospital/wards/{id}/cart`, `GET /api/hospital/wards/{id}/mar`, `POST /api/hospital/doses/{id}/administration`, `POST /api/hospital/doses/returns` |
| 💰 Patient charges | `GET /api/hospital/admissions/{id}/bill`, `GET .../bill/export`, `GET .../discharge-summary` |
| 📊 Reports | `GET /api/reports/dashboard?branchId=`, `GET /api/reports` (library), `GET /api/reports/{code}?from=&to=&groupBy=&branchId=&itemId=&supplierId=&cashierId=&days=`, `GET /api/reports/{code}/export?format=Xlsx\|Csv&lang=ar\|en` |
| 🔮 Forecasts | `POST /api/branches/{id}/forecast/run?horizonWeeks=`, `GET .../forecast/items/{itemId}`, `GET .../forecast/analysis?abc=&xyz=&deadOnly=&slowOnly=` |
| 💡 Reorder suggestions | `GET /api/branches/{id}/reorder-suggestions?lang=`, `POST .../reorder-suggestions/decisions`, `POST .../reorder-suggestions/order`, `PUT /api/suppliers/{id}/items/{itemId}/terms` |
| ⏰ Report schedules | `GET/POST /api/reports/schedules`, `POST /api/reports/schedules/{id}/send-now`, `.../disable` |
| 🔗 Webhooks | `GET/POST /api/webhooks/meta/whatsapp` (Meta's verification and signed callbacks), `POST /api/webhooks/whatsapp/{tenantId}` (another provider, shared-secret header), `POST /api/webhooks/online-payment` |
| 🛡️ Privacy | `GET /api/customers/{id}/data-export`, `POST /api/customers/{id}/anonymise` |
| 🔔 Notifications | `GET /api/notifications?unreadOnly=`, `POST /api/notifications/read`, `GET/PUT /api/notifications/preferences`, `GET /api/notifications/log?from=&to=&type=` |
| 🔌 Integrations | `GET /api/integrations/health`, `PUT /api/integrations/{type}`, `GET/POST /api/integrations/api-clients`, `POST .../api-clients/{id}/revoke`, `GET/POST /api/integrations/webhooks`, `POST .../webhooks/{id}/deactivate`, `GET .../webhooks/deliveries`, `POST .../webhooks/deliveries/{id}/retry` |
| 📥 Imports | `GET /api/imports/templates/{kind}`, `POST /api/imports/{kind}?dryRun=&branchId=` (multipart file), `GET /api/imports`, `GET /api/imports/{jobId}/errors` |
| 🧩 Public API (OAuth2) | `POST /api/public/oauth/token`, `GET /api/public/v1/items`, `.../stock`, `.../sales`, `.../customers`, `.../orders` ([guide](docs/public-api.md)) |
| 🔐 Controlled register | `GET /api/controlled-register`, `GET /api/controlled-register/export`, `GET /api/controlled-register/monthly-summary`, `GET /api/controlled-register/status`, `POST /api/controlled-register/balance-checks`, `POST /api/controlled-register/{entryId}/corrections` |

⏱️ **Background jobs** (`Api/BackgroundJobs`): nightly subscription status refresh, quarantine of
expired batches and expiry of points; ETA queue submission every 30 seconds; refill reminders and the
WhatsApp/SMS queue every minute, followed by due webhooks; the nightly run ends with the low-stock and
near-expiry alerts.

---

## 🔌 Outside services

Every outside service sits behind an interface in the Application layer, so connecting one replaces a
placeholder adapter and touches nothing else.

| Service | BRD | Adapter | State |
|---|---|---|---|
| 💬 WhatsApp (Meta Cloud API) | INT-02, ONL-03 | `WhatsAppCloudClient`, `MetaWebhook` | 🟢 Written and checked; templates to register with Meta ([guide](docs/whatsapp-setup.md)) |
| 📱 SMS (SMS Misr) | INT-03 | `SmsMisrClient` | 🟢 Written and checked; language codes to confirm with SMS Misr |
| 🏛️ ETA e-invoices and e-receipts | 8.9 | `UnconfiguredEtaGateway` | ⚪ Placeholder: documents wait in the queue |
| 💳 Paymob / Fawry | INT-04, BR-ONL-2 | `UnconfiguredOnlinePaymentGateway` | ⚪ Placeholder: no payment links, refunds by hand |
| 🛡️ Insurers / TPAs | INS-03, INT-07 | `UnconfiguredInsuranceEligibilityGateway` | ⚪ Placeholder: eligibility entered by phone |
| 🏥 HIS (HL7 / FHIR) | HSP-01, INT-08 | none | ⚪ Orders arrive through the API |
| 🔔 Push and e-mail | INT-01 | none | ⚪ Users can choose them; the log shows "no provider" |

"Written and checked" means the adapter is built to the provider's documented format and tested against a
fake of it, in CI too; it has not yet sent a real message.

---

## 📋 BRD coverage

| | Module | Status |
|---|---|---|
| 8.1 | Subscription | 🟡 Core built |
| 8.2 | Users & audit | 🟡 Core built |
| 8.3 | POS | 🟡 Core built |
| 8.4 | Inventory | 🟡 Core built |
| 8.5 | Purchasing | 🟡 Core built |
| 8.9 | ETA e-invoicing | 🟡 Queue and tracking built, real adapter missing |
| 8.6 | Prescriptions | 🟡 Core built |
| 8.7 | Controlled drugs | 🟡 Core built |
| 8.8 | Multi-branch and warehouse | 🟡 Core built |
| 8.10 | Insurance | 🟡 Core built |
| 8.11 | Customers & loyalty | 🟡 Core built |
| 8.12 | Online orders | 🟡 Core built |
| 8.13 | Hospital | 🟡 Core built |
| 8.14 | Reports | 🟡 Core built |
| 8.15 | AI | 🟢 Built |
| 8.16 | Integrations | 🟡 Core built |

<details open>
<summary><b>✅ Built</b> (rules enforced and checked)</summary>

<br>

| Module | Requirements |
|---|---|
| 8.1 Subscription | SUB-03, SUB-04, SUB-12; BR-SUB-1..4; AC-SUB-2 |
| 8.2 Users & audit | USR-01, USR-03, USR-04, USR-12; BR-USR-2, 3, 4; AC-USR-1, 2, 3 |
| 8.3 POS | POS-02, 03, 04, 05, 07, 09, 16; BR-POS-1..6; AC-POS-2, 3, 4 |
| 8.4 Inventory | INV-08, INV-09, INV-12; BR-INV-1..3; AC-INV-1 |
| 8.5 Purchasing | PUR-03, PUR-06, PUR-07; BR-PUR-1..4; AC-PUR-1, 2, 3 |
| 8.9 ETA | ACC-04, ACC-06; BR-ACC-2, 3; AC-ACC-2 |
| 8.6 Prescriptions | RX-02, RX-03, RX-04, RX-05, RX-06, RX-07, RX-08, RX-10; BR-RX-1, 2, 3; AC-RX-1, 2 |
| 8.7 Controlled drugs | CTL-01, CTL-02, CTL-03, CTL-04, CTL-05, CTL-08; BR-CTL-2; AC-CTL-1 |
| 8.8 Multi-branch | MBR-02, MBR-03, MBR-04, MBR-05; BR-MBR-1, 2, 3; AC-MBR-1 |
| 8.10 Insurance | INS-01, INS-02, INS-03, INS-04, INS-05, INS-08, INS-09; BR-INS-1, 2, 3; AC-INS-1 |
| 8.11 Customers & loyalty | CRM-01, CRM-02, CRM-03, CRM-04, CRM-06, CRM-07, CRM-08; BR-CRM-1, 2, 3; AC-CRM-1 |
| 8.12 Online orders | ONL-04, ONL-05, ONL-06, ONL-08, ONL-10, ONL-11; BR-ONL-1, 3; AC-ONL-1 |
| 8.13 Hospital | HSP-02, HSP-03, HSP-04, HSP-06, HSP-07, HSP-09; BR-HSP-1, 2; AC-HSP-1; US-HSP-2 |
| 8.14 Reports | REP-01, REP-02, REP-05; BR-REP-1, 2; AC-REP-1; US-REP-2, US-REP-3 |
| 8.15 AI | AI-01 to AI-06; BR-AI-1, 2; AC-AI-1; US-AI-1, US-AI-2 |
| 8.16 Integrations | INT-01, INT-02, INT-03, INT-09, INT-10, INT-11; BR-INT-1, 2; AC-INT-1; US-INT-1, 2, 3 |

</details>

<details>
<summary><b>🟡 Partial</b></summary>

<br>

- SUB-01 sign-up without mobile OTP; SUB-06 payment is recorded from a webhook, no Paymob/Fawry
  integration; SUB-11 billing data without invoice history.
- USR-02 roles and permissions are tables, no custom-role editor; a user has one role; USR-07 manager
  PIN covers discount, shift variance and stock adjustment; USR-10 licence stored and enforced, no
  30-day warning; USR-11 covers logins, price changes, discount overrides, returns, adjustments,
  recalls, user changes.
- POS-01 search without typo tolerance; POS-10 cash, card, wallet, Fawry, InstaPay, split, the
  insurer's share (8.10), points and the customer's account (8.11); store credit is the customer's
  account, there are no gift vouchers; POS-13 the tax document is created and queued;
  POS-14 returns need the original receipt, non-resaleable items are refunded but not moved to a
  quarantine stock record; POS-15 server side only (idempotent offline ID).
- INV-01/02 local items with barcodes and box/strip/unit; INV-04 no storage location; INV-05 cost is
  kept per batch (weighted average when a batch is topped up); INV-06 reorder level per item, not per
  branch; INV-07 one near-expiry threshold.
- PUR-01 basic supplier record; PUR-04 one approval level; PUR-10 running balance only.
- ACC-03/05/07 queue, retry, error list and resubmit work, but **the real ETA adapter (signing and
  the ETA API) is not written**: `UnconfiguredEtaGateway` leaves every document queued.
- RX-01 the central drug database tables and procedures exist, but **only a small SAMPLE is seeded**;
  the real data must come from a licensed source. RX-11 the central monthly update job and the
  tenants' local notes are not built.
- RX-05 images come from an upload (scanner, webcam, phone); the WhatsApp order source comes with 8.12.
- RX-09 directory search sorted by how often each doctor prescribes; the most-prescribed-items report is not built.
- CTL-06 the signed count is built; the locked-cabinet storage location is not (INV-04).
- CTL-07 the register exports as CSV with Arabic and English headers; **the official inspector layout
  must be confirmed** and then matched (or printed as PDF).
- MBR-01 branches have name, type and address; licence, tax branch code, ETA branch ID, opening hours
  and manager are not stored yet.
- MBR-06 rebalancing suggestions are a stored procedure (near expiry or above the branch maximum,
  next to the branch that sold the item fastest); acting on one is a direct transfer.
- MBR-08 branch comparison reports sales, returns, margin, stock days and expiry losses; cost is taken
  at each batch's current unit cost.
- MBR-07 central purchasing with a distribution plan, and MBR-09 internal transfer markup, are not
  built: transfers move stock at cost.
- AC-MBR-1 "notified" means the audit trail and the shortages list; there are no push or e-mail
  notifications yet.
- INS-03 the eligibility port is there, but no insurer's API adapter is written:
  `UnconfiguredInsuranceEligibilityGateway` answers "not checked", so the counter enters the reference
  given on the phone.
- INS-05 the insurer's share is stored as an "insurance credit" payment and as an insured sale with
  its status; there is no general ledger yet, so the "insurer account" is the claims report.
- INS-06 the prescription (with its images), the pre-approval document and the card image are linked
  to the insured sale; INS-07 the claim file is **one generic CSV layout** carrying every field.
  Each insurer's Excel template, an insurer API and a zip of the supporting documents are not built.
- INS-08 the accountant enters the paid and rejected amount of each sale; reading a remittance file
  to match payments automatically is not built.
- CRM-01 the profile keeps one address; delivery addresses go into an address book from each order.
- ONL-01 the shop's API (catalogue, delivery options, checkout, tracking, rating) is built; **the patient
  app and web pages, patient accounts (OTP login), order history and reorder are not**. ONL-02
  white-label branding is not built.
- ONL-03 orders, photos and quotes over WhatsApp work end to end with Meta's Cloud API; a PDF or a voice
  note is flagged for the pharmacist, who answers it on WhatsApp (only images are attached to the order).
- ONL-07 the driver's list, map and call links, cash and proof photo are API endpoints; there is no
  driver app screen yet. ONL-09 sends WhatsApp messages; push notifications need the app.
- BR-ONL-2 refunds go through the payment port, but **no Paymob adapter is connected**:
  `UnconfiguredOnlinePaymentGateway` makes no payment links and leaves refunds for the accountant.
- ONL-06 zones are lists of area names; map polygons are not built.
- CRM-05 reminders go by WhatsApp or SMS once the pharmacy connects a provider. The reorder link points
  to a page that comes with online orders (8.12).
- CRM-07 segments: condition, inactive days, branch and tier; campaigns send immediately (no scheduling)
  and the queue has no per-provider rate limit yet.
- HSP-01 wards, rooms, beds and admissions are built, with the HIS visit number for an interface; **no
  HL7 or FHIR listener is written** (an integration engine such as Mirth calls the API). US-HSP-1 orders
  arrive by the same API; no HIS adapter is connected.
- HSP-08 the bill is per admission and exports a generic CSV; posting into a specific HIS billing
  interface or an insurer's claim, and invoicing a self-pay patient at the counter, are not built.
- Controlled medicines are refused for ward orders in this version: issuing them per dose needs
  register entries and a ward balance.
- REP-03 sales by manufacturer is not there (items have no manufacturer field yet), and there are no
  voids to report (a receipt is never voided, only returned).
- REP-04 the stock card is the inventory module's; count variances wait for stock counts (only
  adjustments are reported).
- REP-06 links the insurance, controlled-drug and credit reports; the accounting reports (P&L, VAT
  return, ledgers) wait for 8.9's general ledger.
- REP-07 exports Excel and CSV; **no PDF** yet. Category is a grouping, not a filter.
- REP-08 sends by WhatsApp or SMS (no e-mail gateway) and only the summary can be scheduled.
- REP-10 the dashboard API is one compact call for a phone; the screens are part of the React template.
- INT-01 push and e-mail are channels a user can choose, but no push service or e-mail gateway is
  connected yet: the log shows them as "no provider". The bell is an API; its screen is in the React template.
- INT-02/INT-03 the adapters are written and checked against Meta's and SMS Misr's documented formats,
  but **not yet run against the live services**: the templates must be registered and approved in WhatsApp
  Manager first, and SMS Misr's language codes (1 and 2 on its page, unnamed) confirmed with the account
  manager. SMS delivery reports are not read (WhatsApp's are).
- INT-04 subscription payments arrive by webhook and online orders use the payment port, but **no Paymob
  or Fawry adapter is written**.
- INT-11 credentials are saved and health is tracked; there is no "test connection" button yet.
- BR-CTL-1 controlled sales need the logged-in pharmacist and the patient's national ID on the server;
  the offline terminal itself is not built.

</details>

<details>
<summary><b>⚪ Not started</b></summary>

<br>

SUB-02, 05, 07-10, 13-18 · USR-05, 06, 08, 09, 13, 14 · POS-06 (always blocks), 08, 11, 12,
17-21 · INV-03, 10, 11, 13-16 · PUR-02, 05, 08, 09, 11-13 · ACC-01, 02, 08-13 · HSP-05 (ward stock
requests, floor stock and par levels), HSP-10 (crash carts) · REP-09 (custom report builder) · INT-05 (card
terminals), INT-06 (distributors), INT-07 (insurer/TPA connections), INT-08 (HL7 and FHIR).

</details>

---

## 🧭 Decisions and assumptions to confirm

1. **Selling prices include VAT**; the VAT part is taken out of the line total (`SaleLine.Create`).
2. **Rx-only and controlled items** need a licensed pharmacist on the sale (the cashier, or another
   user's PIN), on top of the prescription rules of BRD 8.6 and 8.7.
3. **Access tokens** are ASP.NET Core bearer tokens (8 hours, no refresh endpoint yet). They are
   protected with Data Protection keys: persist and share the key ring when running more than one
   instance. Switching to JWT only touches `Program.cs` and `AuthController`.
4. **Business rules are per installation** (`appsettings.json`), while the BRD wants several per tenant.
5. **Payment webhook** is protected by a shared-secret header; replace it with the gateway's own
   signature check when integrating Paymob or Fawry.
6. **Controlled medicines are not returned at the counter.** The BRD gives the register no
   "customer return" entry; a pharmacist records such stock with an adjustment instead.
7. **Allergies are codes** from the drug database: an ingredient (`AMOXICILLIN`) or a class
   (`PENICILLINS`). The screen should offer them from a list rather than free text.
8. **Prescription images** are encrypted with AES-GCM in files under `PrescriptionImages:Path`.
   The key (`PrescriptionImages:Key`, 32 bytes in Base64) must be kept out of source control and
   backed up: without it the images cannot be read. Every view and every register export is audited.
9. **Pharmacists now hold `stock.adjust`** in the seed, because only a pharmacist may adjust a
   controlled item.
10. **Transfer roles** (seed): branch managers, pharmacists and inventory clerks request, ship and
    receive; only the Owner approves and makes direct transfers. A transfer ships what the source has:
    a line with less stock ships less, and the receiver counts every shipped batch, even when 0 arrived.
11. **Rebalancing and branch comparison need `reports.branches`** (Owner, branch manager,
    accountant); everyone sees only the branches they are assigned to.
12. **Insured receipts get no counter discount** (the contract price is the agreed price), and they are
    **not returned at the counter**: the claim would no longer match. Corrections go through the
    insurer and a stock adjustment.
13. **Coverage category comes from the item**: controlled if it has a control table, otherwise
    prescription if it is Rx-only, otherwise over the counter. A "%" co-pay is the uncovered part of
    the coverage percentage; the "fixed" co-pay is per visit.
14. **Insurance roles** (seed): Owner and accountant set up insurers and plans (`insurance.manage`) and
    run claims (`insurance.claims`); branch managers, pharmacists and accountants register cards and
    pre-approvals (`insurance.cards`). Any cashier can sell to an insured patient.
15. **Pre-approval quantities are in the smallest unit** (tablets, capsules), the same unit the
    register and the stock use.
16. **The customer is the patient.** BRD 8.11's customer and BRD 8.6's patient are one record, so
    there is no second "customers" table to keep in step.
17. **Refill reminders have their own consent**, next to data processing and marketing (CRM-02 asks
    for those two). A reminder is a health message, so it is neither assumed nor covered by marketing.
18. **Receipts paid with points or on the account are refunded to the account** (store credit), so a
    refund never pays out cash the customer did not pay. Points used are therefore returned as account
    money, not as points.
19. **Controlled medicines get no refill reminder and earn no points by default**: they need a new
    prescription each time, and their names should not travel by WhatsApp.
20. **Anonymisation is refused** while the customer owes money (or holds credit) or an insurer still
    has to answer for their sales; card images are deleted as the last step.
21. **Customer roles** (seed): cashiers, pharmacists and branch managers register customers and record
    consents; health data is for pharmacists and the owner; credit limits for the owner, branch
    managers and accountants; campaigns for the owner and branch managers; privacy requests for the
    owner only.
22. **The delivery fee is not on the tax receipt**: the receipt lists the medicines; the fee is collected
    with the order (a pay-in on the driver's run, or inside the online payment). If the fee must appear
    on the ETA document, it needs a "delivery" service item.
23. **Online orders earn no loyalty points yet**, and they are not linked to a recorded prescription:
    the prescription photos stay on the order.
24. **An online-paid order leaves the branch only once it is paid**; a payment that arrives when the stock
    is gone leaves the order paid and quoted for the pharmacy to decide (cancel and refund, or wait).
25. **Online roles** (seed): pharmacists, cashiers and branch managers work the inbox; branch managers
    and the owner manage zones; drivers (role DRIVER) see and deliver only their own orders; refunds
    made by hand are recorded by the owner or the accountant.
26. **A hospital pharmacy counts against the plan's branches**, like a selling branch (it dispenses to
    wards and outpatients); only warehouses are free. The hospital module as a priced add-on (SUB-09) is
    not modelled yet.
27. **Unit price of a dose** = the branch's box price divided by the units in a box, at the time of
    issue, rounded like a unit sale at the counter. A dose is charged in whole units (half a tablet is
    one tablet issued).
28. **STAT verification window** is 60 minutes and the cart covers 24 hours (`BusinessRules.Hospital`).
    A PRN order's frequency is the shortest interval; PRN and STAT doses are sent one at a time.
29. **Duplicate-order alert** is Major (needs a reason) when the same medicine is active twice on the
    stay; a discharge medicine is compared only with the other discharge medicines.
30. **Hospital roles** (seed): HOSPITAL_PHARMACIST verifies, sends carts and doses, and returns; NURSE
    admits (without an HIS), enters orders and records the MAR; branch managers admit; the accountant
    sees and exports bills.
31. **Gross profit** = sales without VAT, after returns, minus the cost of the batches sold (each batch
    keeps its weighted-average unit cost when topped up, and that cost is frozen on the receipt line).
    Sales from before this version have no cost on their lines, so their profit reads as the whole net.
32. **Report periods are whole Cairo days**, start and end included; Egypt's summer time is taken from
    the time-zone database, so 08:00 is 06:00 UTC in winter and 05:00 UTC in summer.
33. **Reports to staff ignore the customer quiet hours** (the owner chose the time); every other
    message still waits for 09:00–21:00 Cairo.
34. **Supplier ageing** lays the supplier's balance over the newest receipts (payments are taken to
    clear the oldest first), each due its supplier's payment terms after receipt; what is left over is
    shown as over 90 days.
35. **Report roles** (seed): owners and branch managers get every report, the dashboard and schedules;
    accountants every report and the dashboard; pharmacists and inventory clerks the inventory reports.
36. **The forecasting is written in C#, not bought**: classic, explainable models (damped Holt,
    Croston-SBA, seasonal indices) run inside the application, the same input always gives the same
    output, and every number in a suggestion can be traced. Machine-learning models can replace the
    forecaster behind the same contract later (`ModelVersion` is saved on every forecast).
37. **Forecast weeks run Saturday to Friday** (the Egyptian working week), in Cairo time; the current,
    incomplete week is never part of the history.
38. **Lead time and minimum order** come from the supplier's terms for the item; without terms, 3 days
    and one box. The supplier is the preferred one, else the last one the item was received from, and
    the cost of a box is the last receipt's.
39. **One open suggestion per item**: a new run expires the undecided ones, and an item already accepted
    but not yet ordered is not suggested again.
40. **AI roles** (seed): owners, branch managers and inventory clerks see forecasts and decide
    suggestions; ordering them needs the purchase-order permission.
41. **Alerts go by permission, not by role name**: low stock and near expiry to whoever sees the
    inventory, shift variance to whoever may override at the till, online orders to whoever handles
    them, ETA rejections to whoever manages ETA, and integration failures to the owners. Each user's
    branches are respected. Without a choice of their own, users get alerts in the app only, and
    integration failures also by WhatsApp.
42. **Staff alerts ignore the customer quiet hours** (like reports), and go to the mobile on the user's
    record.
43. **The public API is read-only** in this version and starts with five scopes. Writing (orders,
    prices) can follow on the same clients and tokens.
44. **API limits** (`BusinessRules.Integrations`): Pro 120 and Enterprise 600 requests a minute per
    pharmacy, tokens last an hour, at most 10 webhooks and 5,000 rows per import file.
45. **An import is all-or-nothing per row, not per file**: valid rows go in even when others are
    rejected (AC-INT-1). A row that would duplicate an existing code, barcode, mobile or national ID is
    rejected, never merged. Opening stock enters as its own movement type, so it is not mistaken for a
    purchase.
46. **Import roles** (seed): owners, branch managers and inventory clerks import; only owners manage
    integrations, API clients and webhooks.
47. **One Meta app for all pharmacies**: each pharmacy's WhatsApp number is connected to RxSuite's Meta app,
    so one webhook address serves them all; the phone number id names the pharmacy. One number belongs to
    one pharmacy only.
48. **Template wording** (`WhatsAppTemplates`) is fixed text around numbered values, because Meta refuses a
    body that starts or ends with a value. Values lose their line breaks (Meta refuses those too), and the
    total is kept under 900 characters.
49. **A pharmacy's own account first**, then RxSuite's shared one (if set in `Messaging`), else nothing. A
    pharmacy that switches its own integration off sends nothing on that channel, not even through the
    shared account.
50. **SMS fallback**: when WhatsApp refuses a message, reports it undeliverable, or is not connected while
    SMS is, the message goes by SMS with the same text. An SMS failure has no further fallback.
51. **Staff alerts ignore quiet hours** at night too: the queue now picks alerts up with reports outside
    09:00–21:00 (before, alerts waited for the morning).
52. **Graph API version** is set in `Messaging:WhatsApp:GraphVersion` (v26.0); moving to a newer version is
    a settings change.

---

## 🔬 Verification status

Every push runs [`.github/workflows/ci.yml`](.github/workflows/ci.yml) on GitHub:

```mermaid
flowchart LR
    P["⬆️ push / PR"] --> B["🧱 .NET 11 SDK<br/>NuGet restore<br/>build, warnings = errors"]
    B --> C["✅ 532 behaviour checks"]
    P --> D[("🗄️ SQL Server 2022<br/>schema · seed · 16 procedure files<br/>missing-object check")]
    D --> A["🚀 API on that database"]
    A --> S["🔥 Smoke test<br/>sign-up → sale → return<br/>OAuth2 → public API → import<br/>every list and report"]
    A --> J["⏱️ Background jobs<br/>no errors in the log"]
    P --> W["⚛️ React build"]
```

| Check | Result |
|---|---|
| Build on .NET 11 | ✅ .NET 11 SDK with the real NuGet packages, no warnings |
| Behaviour | ✅ 532 checks of the use cases and domain rules (`tests/RxSuite.BehaviourChecks`) |
| SQL on a real server | ✅ SQL Server 2022: 97 tables, 268 procedures and 4 functions created, no procedure refers to a missing object |
| End to end | ✅ The API on that database: the main path of a new pharmacy (sign-up, staff, item, receipt, shift, sale, return), the 8.16 path (alerts, API client, OAuth2 token, public API, webhook, import with an error file), Meta's signed WhatsApp webhook turning a customer's message into an order, a pharmacist's clinical screens, and every list and report answer without a server error |
| Postman | ✅ The collection's 204 requests run against the API on SQL Server, in order, with no server error; the committed collection matches the code |
| Front end | ✅ The React template builds |

> [!NOTE]
> The first CI runs found what the sandbox build could not: a foreign key created before its table
> (`Sales → Patients`), an aggregate SQL Server rejects in a forecasting procedure, and a NuGet package
> that .NET 11 now ships with the platform. All three are fixed.
>
> Still to do before production: a first real WhatsApp and SMS message once the templates are approved,
> a load test, and the adapters still missing (ETA signing, Paymob/Fawry, insurers' APIs). See
> [Outside services](#-outside-services).

---

<p align="center">
  <img src="docs/assets/logo.svg" alt="RxSuite" width="56"><br>
  <sub>Built by <b>Muhammed Ragab Hussein</b> · RxSuite BRD v1.1</sub>
</p>
