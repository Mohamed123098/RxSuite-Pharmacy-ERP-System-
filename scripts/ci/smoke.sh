#!/usr/bin/env bash
# End-to-end smoke run against a live API on a real SQL Server database (used by CI).
#
# Part 1 walks the main path a new pharmacy takes and expects every step to succeed:
#   plans -> sign-up -> login -> staff, item, supplier -> goods receipt -> shift -> sale -> return
#   -> notifications -> API client -> OAuth2 token -> public API -> webhook -> import.
# Part 2 calls every list and report endpoint. A 4xx there can be a missing filter or a missing
# permission, but a 5xx means a stored procedure, a column or a mapping is wrong.
#
# Usage: HOST=http://localhost:5080 scripts/ci/smoke.sh   (needs curl and jq; exit code = failures)

set -uo pipefail
HOST="${HOST:-http://localhost:5080}"
FAILS=0
TOKEN=""
OUT=""
TODAY=$(date -u +%F)
MONTH_AGO=$(date -u -d '30 days ago' +%F)
STAMP=$(date -u +%s)

#region helpers
# call <name> <expected: 2xx|ok> <method> <path> [json body]
call() {
  local name=$1 expect=$2 method=$3 path=$4 body=${5:-}
  local args=(-s -o /tmp/smoke.out -w '%{http_code}' -X "$method" "$HOST$path")
  [[ -n "$TOKEN" ]] && args+=(-H "Authorization: Bearer $TOKEN")
  [[ -n "$body" ]] && args+=(-H 'Content-Type: application/json' --data "$body")
  local code; code=$(curl "${args[@]}")
  OUT=$(cat /tmp/smoke.out)
  if [[ "$expect" == "2xx" && "$code" =~ ^2 ]] || [[ "$expect" == "ok" && "$code" =~ ^[234] ]]; then
    printf '  ✅ %-46s %s\n' "$name" "$code"
  else
    printf '  ❌ %-46s %s  %s\n' "$name" "$code" "$(echo "$OUT" | head -c 400)"
    FAILS=$((FAILS + 1))
  fi
}
# The id of what was just created: create endpoints return a bare number or an object with an id.
idof() { echo "$OUT" | jq -r 'if type == "number" then . else (.id // .saleId // .jobId // empty) end' 2>/dev/null; }
#endregion

echo "== Part 1: the main path =="

#region platform and identity
TOKEN=""
call "plans (public)" 2xx GET /api/public/plans
EMAIL="owner$STAMP@example.com"
call "sign-up" 2xx POST /api/public/sign-up "{
  \"ownerName\": \"CI Owner\", \"mobile\": \"010$(printf '%08d' $((STAMP % 100000000)))\", \"email\": \"$EMAIL\", \"password\": \"pass1234\",
  \"pharmacyNameEn\": \"CI Pharmacy\", \"pharmacyNameAr\": \"صيدلية الاختبار\", \"customerType\": \"Pharmacy\",
  \"governorate\": \"Beni Suef\", \"city\": \"Beni Suef\", \"address\": \"1 Main St\",
  \"licenceNumber\": \"L-$STAMP\", \"commercialRegisterNumber\": \"CR-$STAMP\", \"taxRegistrationNumber\": \"TR-$STAMP\" }"
call "login" 2xx POST /api/auth/login "{ \"login\": \"$EMAIL\", \"password\": \"pass1234\" }"
TOKEN=$(echo "$OUT" | jq -r '.accessToken // empty')
[[ -z "$TOKEN" ]] && { echo "  ❌ no access token, stopping"; exit 99; }
call "subscription" 2xx GET /api/subscription
call "branches" 2xx GET /api/branches
BRANCH=$(echo "$OUT" | jq -r '.[0].id')
call "create pharmacist" 2xx POST /api/users "{
  \"fullName\": \"Dr CI\", \"mobile\": \"011$(printf '%08d' $((STAMP % 100000000)))\", \"email\": \"ph$STAMP@example.com\", \"password\": \"pass1234\",
  \"pin\": \"2222\", \"roleCode\": \"PHARMACIST\", \"branchIds\": [$BRANCH], \"isPharmacist\": true,
  \"licenceNumber\": \"PH-$STAMP\", \"licenceExpiry\": \"2030-12-31\" }"
#endregion

#region catalogue, purchasing, POS
call "create item" 2xx POST /api/items '{
  "code": "PARA500", "nameEn": "Paracetamol 500mg", "nameAr": "باراسيتامول ٥٠٠", "scientificName": "Paracetamol",
  "strength": "500mg", "dosageForm": "Tablet", "stripsPerBox": 3, "unitsPerStrip": 10, "officialPrice": 90,
  "sellingPrice": 90, "vatRate": 0, "etaItemCode": "EG-000-1", "isRxOnly": false, "controlSchedule": "None",
  "reorderLevel": 60, "barcodes": ["4006381333931"] }'
ITEM=$(idof)
call "create supplier" 2xx POST /api/suppliers '{ "nameEn": "Main Distributor", "nameAr": "الموزع الرئيسي", "type": "Distributor", "taxNumber": "", "phone": "", "paymentTermDays": 30, "creditLimit": 0 }'
SUPPLIER=$(idof)
call "goods receipt" 2xx POST /api/goods-receipts "{
  \"branchId\": $BRANCH, \"supplierId\": $SUPPLIER, \"purchaseOrderId\": null, \"supplierInvoiceNumber\": \"INV-1\",
  \"lines\": [ { \"itemId\": $ITEM, \"batchNumber\": \"B-2030-03\", \"expiryDate\": \"2030-03-31\", \"quantityBoxes\": 10, \"bonusBoxes\": 1, \"costPerBox\": 100, \"discountPercent\": 0, \"shelfLifeOverrideReason\": null } ] }"
call "POS search" 2xx GET "/api/items/search?branchId=$BRANCH&term=para"
call "open shift" 2xx POST /api/shifts "{ \"branchId\": $BRANCH, \"terminalCode\": \"POS-1\", \"openingFloat\": 200 }"
SHIFT=$(idof)
call "sale: 1 box + 1 strip, cash" 2xx POST /api/sales "{
  \"branchId\": $BRANCH, \"lines\": [ { \"itemId\": $ITEM, \"unit\": \"Box\", \"quantity\": 1 }, { \"itemId\": $ITEM, \"unit\": \"Strip\", \"quantity\": 1 } ],
  \"payments\": [ { \"method\": \"Cash\", \"amount\": 150 } ] }"
SALE=$(idof)
call "receipt" 2xx GET "/api/sales/$SALE"
call "return the strip" 2xx POST "/api/sales/$SALE/returns" '{ "lines": [ { "lineNumber": 2, "quantity": 1, "isResaleable": true } ], "refundMethod": "Cash", "reason": "CI" }'
call "X-report" 2xx GET "/api/shifts/$SHIFT"
call "stock card" 2xx GET "/api/stock/card?branchId=$BRANCH&itemId=$ITEM"
#endregion

#region BRD 8.16
call "notifications" 2xx GET /api/notifications
call "notification preferences" 2xx PUT /api/notifications/preferences '{ "preferences": [ { "type": "LowStock", "channels": "InApp, WhatsApp" } ] }'
call "integration health" 2xx GET /api/integrations/health
call "create API client" 2xx POST /api/integrations/api-clients '{ "name": "CI ERP", "scopes": ["items.read", "sales.read"] }'
CLIENT_ID=$(echo "$OUT" | jq -r '.clientId'); CLIENT_SECRET=$(echo "$OUT" | jq -r '.clientSecret')
OWNER_TOKEN=$TOKEN; TOKEN=""
code=$(curl -s -o /tmp/smoke.out -w '%{http_code}' -X POST "$HOST/api/public/oauth/token" \
  --data-urlencode grant_type=client_credentials --data-urlencode "client_id=$CLIENT_ID" --data-urlencode "client_secret=$CLIENT_SECRET")
API_TOKEN=$(jq -r '.access_token // empty' /tmp/smoke.out)
if [[ "$code" == 200 && -n "$API_TOKEN" ]]; then echo "  ✅ OAuth2 client credentials token                   200"; else echo "  ❌ OAuth2 token $code $(head -c 300 /tmp/smoke.out)"; FAILS=$((FAILS + 1)); fi
TOKEN=$API_TOKEN
call "public API: items" 2xx GET "/api/public/v1/items?pageSize=10"
[[ $(echo "$OUT" | jq '.items | length') -ge 1 ]] || { echo "  ❌ public API returned no items"; FAILS=$((FAILS + 1)); }
call "public API: sales" 2xx GET /api/public/v1/sales
code=$(curl -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $API_TOKEN" "$HOST/api/users")
if [[ "$code" =~ ^40[13]$ ]]; then echo "  ✅ API token refused on a staff endpoint             $code"; else echo "  ❌ API token reached /api/users: $code"; FAILS=$((FAILS + 1)); fi
TOKEN=$OWNER_TOKEN
call "create webhook" 2xx POST /api/integrations/webhooks '{ "url": "https://example.com/rxsuite-ci", "events": ["sale.created"] }'
code=$(curl -s -o /tmp/template.xlsx -w '%{http_code}' -H "Authorization: Bearer $TOKEN" "$HOST/api/imports/templates/Items")
if [[ "$code" == 200 ]]; then echo "  ✅ import template                                    200"; else echo "  ❌ import template $code"; FAILS=$((FAILS + 1)); fi
printf 'FullName,Mobile,BirthDate\nAhmed Saad,٠١٠٠٥٥٥١٢٣٤,1990-05-01\n,01112223344,\n' > /tmp/customers.csv
code=$(curl -s -o /tmp/smoke.out -w '%{http_code}' -H "Authorization: Bearer $TOKEN" -F "file=@/tmp/customers.csv;type=text/csv" "$HOST/api/imports/Customers?dryRun=false")
if [[ "$code" == 200 && $(jq '.validRows' /tmp/smoke.out) == 1 && $(jq '.invalidRows' /tmp/smoke.out) == 1 ]]; then
  echo "  ✅ import customers: 1 in, 1 rejected                200"
else echo "  ❌ import customers $code $(head -c 300 /tmp/smoke.out)"; FAILS=$((FAILS + 1)); fi
JOB=$(jq -r '.jobId' /tmp/smoke.out)
code=$(curl -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $TOKEN" "$HOST/api/imports/$JOB/errors")
if [[ "$code" == 200 ]]; then echo "  ✅ import error file                                  200"; else echo "  ❌ import error file $code"; FAILS=$((FAILS + 1)); fi
#endregion

#region WhatsApp: Meta's webhook (INT-02, BR-INT-1, ONL-03); runs when the API was given an app secret
if [[ -n "${META_APP_SECRET:-}" && -n "${META_VERIFY_TOKEN:-}" ]]; then
  code=$(curl -s -o /tmp/smoke.out -w '%{http_code}' "$HOST/api/webhooks/meta/whatsapp?hub.mode=subscribe&hub.verify_token=$META_VERIFY_TOKEN&hub.challenge=ch-$STAMP")
  if [[ "$code" == 200 && "$(cat /tmp/smoke.out)" == "ch-$STAMP" ]]; then echo "  ✅ Meta verifies the webhook address               200"; else echo "  ❌ Meta verification $code $(head -c 200 /tmp/smoke.out)"; FAILS=$((FAILS + 1)); fi
  code=$(curl -s -o /dev/null -w '%{http_code}' "$HOST/api/webhooks/meta/whatsapp?hub.mode=subscribe&hub.verify_token=wrong&hub.challenge=x")
  if [[ "$code" =~ ^40[13]$ ]]; then echo "  ✅ a wrong verify token is refused                    $code"; else echo "  ❌ wrong verify token gave $code"; FAILS=$((FAILS + 1)); fi

  PNID="ci$STAMP"
  call "connect WhatsApp (Meta Cloud API)" 2xx PUT /api/integrations/WhatsApp "{ \"provider\": \"Meta Cloud API\", \"credentials\": { \"phoneNumberId\": \"$PNID\", \"accessToken\": \"EAAci-not-real\" } }"
  call "a missing token is refused" ok PUT /api/integrations/Sms '{ "provider": "SMS Misr", "credentials": { "username": "u" } }'
  [[ "$(echo "$OUT" | jq -r '.title // .code // empty')" == *Credentials* || "$OUT" == *"needs"* ]] || { echo "  ❌ expected a credentials error: $OUT"; FAILS=$((FAILS + 1)); }

  call "inbox before" 2xx GET /api/online-orders
  BEFORE=$(echo "$OUT" | jq 'length')
  # A customer writes to the pharmacy's number: Meta's payload, signed with the app secret.
  printf '%s' "{\"object\":\"whatsapp_business_account\",\"entry\":[{\"id\":\"WABA\",\"changes\":[{\"field\":\"messages\",\"value\":{\"messaging_product\":\"whatsapp\",
\"metadata\":{\"display_phone_number\":\"201000000000\",\"phone_number_id\":\"$PNID\"},\"contacts\":[{\"profile\":{\"name\":\"CI Customer\"},\"wa_id\":\"201077$(printf '%06d' $((STAMP % 1000000)))\"}],
\"messages\":[{\"from\":\"201077$(printf '%06d' $((STAMP % 1000000)))\",\"id\":\"wamid.ci$STAMP\",\"timestamp\":\"$STAMP\",\"type\":\"text\",\"text\":{\"body\":\"عايز علبة بنادول\"}}],
\"statuses\":[{\"id\":\"wamid.unknown$STAMP\",\"status\":\"delivered\",\"timestamp\":\"$STAMP\",\"recipient_id\":\"201000000001\"}]}}]}]}" > /tmp/meta.json
  SIG="sha256=$(openssl dgst -sha256 -hmac "$META_APP_SECRET" -hex < /tmp/meta.json | sed 's/^.*= //')"
  code=$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -H "X-Hub-Signature-256: sha256=00$SIG" --data-binary @/tmp/meta.json "$HOST/api/webhooks/meta/whatsapp")
  if [[ "$code" == 401 ]]; then echo "  ✅ a wrong signature is refused                       401"; else echo "  ❌ wrong signature gave $code"; FAILS=$((FAILS + 1)); fi
  code=$(curl -s -o /tmp/smoke.out -w '%{http_code}' -X POST -H 'Content-Type: application/json' -H "X-Hub-Signature-256: $SIG" --data-binary @/tmp/meta.json "$HOST/api/webhooks/meta/whatsapp")
  if [[ "$code" == 200 ]]; then echo "  ✅ Meta's signed webhook (message + status)            200"; else echo "  ❌ signed webhook $code $(head -c 300 /tmp/smoke.out)"; FAILS=$((FAILS + 1)); fi
  call "inbox after" 2xx GET /api/online-orders
  AFTER=$(echo "$OUT" | jq 'length')
  if [[ $AFTER -eq $((BEFORE + 1)) ]]; then echo "  ✅ ONL-03 the WhatsApp message became an order in the right pharmacy"; else echo "  ❌ inbox $BEFORE -> $AFTER"; FAILS=$((FAILS + 1)); fi
fi
#endregion

echo "== Part 2: every list and report (no 5xx) =="

#region sweep
B=$BRANCH
for path in \
  "/api/users" "/api/audit-log?pageSize=20" "/api/suppliers" "/api/purchase-orders" "/api/eta-documents" \
  "/api/stock/alerts?branchId=$B" "/api/drugs?term=amox" "/api/patients?term=ahmed" "/api/prescribers" "/api/prescriptions/open" \
  "/api/controlled-register/status?branchId=$B" "/api/transfers" "/api/hq/stock-matrix?term=para" "/api/hq/rebalancing" \
  "/api/hq/branch-performance?from=$MONTH_AGO&to=$TODAY" "/api/insurance/insurers" "/api/insurance/pre-approvals" \
  "/api/insurance/claims/report?from=$MONTH_AGO&to=$TODAY" "/api/insurance/claims/ageing" "/api/customers?term=ahmed" \
  "/api/customers/credit-balances" "/api/loyalty/program" "/api/refill-reminders?from=$TODAY&to=$TODAY" "/api/campaigns" \
  "/api/online-orders" "/api/delivery-zones" "/api/hospital/wards?branchId=$B" "/api/hospital/orders/verification-queue?branchId=$B" \
  "/api/reports" "/api/reports/dashboard?branchId=$B" "/api/reports/dashboard" "/api/reports/schedules" \
  "/api/branches/$B/reorder-suggestions?lang=ar" "/api/branches/$B/forecast/analysis" "/api/notifications/log?from=$MONTH_AGO&to=$TODAY" "/api/integrations/api-clients" "/api/integrations/webhooks" \
  "/api/integrations/webhooks/deliveries" "/api/imports" "/api/sales/$SALE/labels"; do
  call "GET $path" ok GET "$path"
done
call "run forecast" 2xx POST "/api/branches/$B/forecast/run?horizonWeeks=4"
call "forecast of one item" ok GET "/api/branches/$B/forecast/items/$ITEM"
for code in sales payments returns discounts stock-on-hand expiry dead-stock slow-movers adjustments purchases price-changes \
  bonus supplier-ageing insurance-claims insurance-ageing credit-balances controlled-register controlled-monthly branch-performance eta-documents; do
  call "report $code" ok GET "/api/reports/$code?from=$MONTH_AGO&to=$TODAY&branchId=$B"
done
call "report export (xlsx)" ok GET "/api/reports/sales/export?from=$MONTH_AGO&to=$TODAY&format=Xlsx&lang=ar"

# Clinical screens belong to the licensed pharmacist, not the owner.
TOKEN=""
call "login as the pharmacist" 2xx POST /api/auth/login "{ \"login\": \"ph$STAMP@example.com\", \"password\": \"pass1234\" }"
TOKEN=$(echo "$OUT" | jq -r '.accessToken // empty')
call "create patient with an allergy" 2xx POST /api/patients '{ "fullName": "Mona Ali", "nationalId": "29001011234567", "mobile": "01011111111",
  "birthDate": "1990-01-01", "allergies": [ { "allergenCode": "PENICILLINS", "note": "rash" } ] }'
call "create prescriber" 2xx POST /api/prescribers '{ "fullName": "Dr Hany", "specialty": "GP", "licenceNumber": "LIC-77", "clinic": "Al Nour Clinic" }'
for path in "/api/patients?term=mona" "/api/prescribers?term=hany" "/api/prescriptions/open" "/api/sales/$SALE/labels" "/api/controlled-register/status?branchId=$B"; do
  call "GET $path (pharmacist)" ok GET "$path"
done
#endregion

echo
if [[ $FAILS -eq 0 ]]; then echo "SMOKE: all passed"; else echo "SMOKE: $FAILS failed"; fi
exit $FAILS
