// RxSuite behaviour checks: each Check(...) runs a use case through the real dispatcher and pipeline against the
// in-memory repositories in Fakes*.cs, and compares the result with what the BRD rule says. Exit code = failures.

using Microsoft.Extensions.DependencyInjection;
using RxSuite.Application;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Catalog;
using RxSuite.Application.Features.Identity;
using RxSuite.Application.Features.Inventory;
using RxSuite.Application.Features.Platform;
using RxSuite.Application.Features.Purchasing;
using RxSuite.Application.Features.Sales;
using RxSuite.Application.Features.Tax;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Controlled;
using RxSuite.Domain.Identity;
using RxSuite.Application.Features.Clinical;
using RxSuite.Application.Features.Controlled;
using RxSuite.Application.Features.Transfers;
using RxSuite.Domain.Transfers;
using RxSuite.Application.Features.Insurance;
using RxSuite.Domain.Insurance;
using RxSuite.Application.Features.Customers;
using RxSuite.Domain.Customers;
using RxSuite.Application.Features.Online;
using RxSuite.Domain.Online;
using RxSuite.Application.Features.Hospital;
using RxSuite.Domain.Hospital;
using RxSuite.Application.Features.Reports;
using RxSuite.Domain.Reports;
using RxSuite.Application.Features.Forecasting;
using RxSuite.Domain.Forecasting;
using RxSuite.Application.Features.Integrations;
using RxSuite.Domain.Integrations;
using RxSuite.Domain.Common;
using RxSuite.Domain.Inventory;
using RxSuite.Domain.Platform;
using RxSuite.Domain.Purchasing;
using RxSuite.Domain.Rules;
using RxSuite.Domain.Sales;
using RxSuite.Domain.Tax;

int fails = 0, n = 0;
void Check(string name, object? actual, object? expected) { n++; var ok = Equals(actual, expected) || (actual is string a && expected is string e && e.StartsWith("DomainException") && a.StartsWith(e)); if (!ok) fails++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {actual}" + (ok ? "" : $"  (expected {expected})")); }

var me = new Me(); var db = new Db(me); var images = new ImageStore(); var clock = new Clock(); var gateway = new Gateway(); var rules = new BusinessRules();
var services = new ServiceCollection().AddApplication().AddSingleton(rules).AddSingleton<IClock>(clock).AddSingleton<ISecretHasher, Hasher>()
    .AddSingleton<ICurrentUser>(me).AddSingleton<IEtaGateway>(gateway).AddSingleton<IUnitOfWork>(db).AddSingleton<IPrescriptionImageStore>(images);
foreach (var i in typeof(Db).GetInterfaces().Where(i => i != typeof(IUnitOfWork))) services.AddSingleton(i, db);
// REP-07: the real Excel/CSV writer from Infrastructure (internal, so created by reflection).
services.AddSingleton(typeof(IReportFileWriter), Activator.CreateInstance(typeof(RxSuite.Infrastructure.DependencyInjection).Assembly.GetType("RxSuite.Infrastructure.Services.ReportFileWriter")!, nonPublic: true)!);
services.AddSingleton(typeof(IImportFileReader), Activator.CreateInstance(typeof(RxSuite.Infrastructure.DependencyInjection).Assembly.GetType("RxSuite.Infrastructure.Services.ImportFileReader")!, nonPublic: true)!);
var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
using var scope = sp.CreateScope(); var d = scope.ServiceProvider.GetRequiredService<IDispatcher>(); var ct = CancellationToken.None;
async Task<Result<T>> Send<T>(IRequest<T> r) => await d.SendAsync(r, ct);
async Task<string> Throws<T>(IRequest<T> r) { try { var x = await d.SendAsync(r, ct); return "no throw: " + (x.IsSuccess ? "ok" : x.Error.Code); } catch (DomainException e) { return "DomainException: " + e.Message; } }

// ---- guards
Check("unauthenticated -> 401", (await Send(new GetBranchesQuery())).Error.Type, ErrorType.Unauthorized);
// ---- sign-up (AC-SUB-1)
Check("signup weak password", (await Send(new SignUpCommand("Owner", "0100", "o@x.com", "short", "Ph", "ص", CustomerType.Pharmacy, "Giza", "Giza", "St", "L1", "C1", "T1"))).Error.Type, ErrorType.Validation);
var su = await Send(new SignUpCommand("Owner", "0100", "O@X.com", "pass1234", "Ph", "ص", CustomerType.Pharmacy, "Giza", "Giza", "St", "L1", "C1", "T1"));
Check("signup ok", su.IsSuccess, true); Check("trial ends +14d", su.Value.TrialEndsOn, new DateOnly(2026, 11, 26)); Check("tenant in trial", db.Tenants[0].Status, TenantStatus.Trial);
Check("signup dup login", (await Send(new SignUpCommand("O2", "0100", "o2@x.com", "pass1234", "Ph", "ص", CustomerType.Pharmacy, "", "", "", "L", "", ""))).Error.Type, ErrorType.Conflict);
// ---- login + lockout (USR-04)
for (var i = 0; i < 4; i++) Check($"wrong password {i + 1}", (await Send(new LoginCommand("o@x.com", "bad"))).Error.Code, "Auth.Invalid");
Check("5th wrong -> locked", (await Send(new LoginCommand("o@x.com", "bad"))).Error.Code, "Auth.Locked");
Check("right password while locked", (await Send(new LoginCommand("o@x.com", "pass1234"))).Error.Code, "Auth.Locked");
clock.UtcNow = clock.UtcNow.AddMinutes(16);
var owner = (await Send(new LoginCommand("o@x.com", "pass1234"))).Value; me.Become(owner);
Check("login after lockout", owner.RoleCode, "OWNER"); Check("login not transactional", db.Tx.Count(t => t == "begin"), 1 + 1 /* two signups */);
int B = su.Value.BranchId;
// ---- users + plan limits (SUB-12)
var cashier = await Send(new CreateUserCommand("Cashier", "0101", "c@x.com", "pass1234", "1111", "CASHIER", new[] { B }, false, null, null));
var pharm = await Send(new CreateUserCommand("Pharm", "0102", "p@x.com", "pass1234", "2222", "PHARMACIST", new[] { B }, true, "LIC", new DateOnly(2027, 1, 1)));
var clerk = await Send(new CreateUserCommand("Clerk", "0103", "k@x.com", "pass1234", "3333", "INVENTORY", new[] { B }, false, null, null));
Check("users created", cashier.IsSuccess && pharm.IsSuccess && clerk.IsSuccess, true);
Check("pharmacist needs licence", await Throws(new CreateUserCommand("P2", "0109", "p2@x.com", "pass1234", null, "PHARMACIST", new[] { B }, true, null, null)), "DomainException: A pharmacist needs a licence number and ");
await Send(new CreateUserCommand("U5", "0104", "u5@x.com", "pass1234", null, "CASHIER", new[] { B }, false, null, null));
Check("6th user blocked by trial limit", (await Send(new CreateUserCommand("U6", "0105", "u6@x.com", "pass1234", null, "CASHIER", new[] { B }, false, null, null))).Error.Code, "Plan.LimitReached");
Check("2nd branch ok in trial", (await Send(new AddBranchCommand("B2", "", BranchType.Branch, ""))).IsSuccess, true);
Check("3rd branch blocked", (await Send(new AddBranchCommand("B3", "", BranchType.Branch, ""))).Error.Code, "Plan.LimitReached");
Check("warehouse is free", (await Send(new AddBranchCommand("W", "", BranchType.Warehouse, ""))).IsSuccess, true);
// ---- items (BR-POS-2, AC-USR-3)
var para = (await Send(new CreateItemCommand("PARA", "Paracetamol 500", "", "Paracetamol", "500mg", "Tablet", 3, 10, 90, 90, 0, "EG-1", false, ControlSchedule.None, 60, new[] { "622" }))).Value;
var amox = (await Send(new CreateItemCommand("AMOX", "Amoxicillin", "", "Amoxicillin", "500mg", "Capsule", 2, 8, 120, 120, 0, null, true, ControlSchedule.None, 0, null))).Value;
var cream = (await Send(new CreateItemCommand("CRM", "Face cream", "", "", "", "Cream", 1, 1, null, 114, 0.14m, null, false, ControlSchedule.None, 0, null))).Value;
me.Perms.Remove("prices.above-official");
Check("price above official blocked", await Throws(new ChangeItemPriceCommand(para, 95, null)), "DomainException: The selling price cannot exceed the offi");
var auditBefore = db.Audit.Count; await Send(new ChangeItemPriceCommand(cream, 114, "same"));
Check("price change audited old->new", db.Audit.Last() is { Action: "PriceChanged", OldValue: "114.00", NewValue: "114.00" }, true);
// ---- purchasing (AC-PUR-1/2/3)
var sup = (await Send(new CreateSupplierCommand("Dist", "", SupplierType.Distributor, "", "", 30, 0))).Value;
var po = (await Send(new CreatePurchaseOrderCommand(sup, B, null, null, new[] { new PurchaseOrderLineRequest(para, 300, 0, 100, 0) }))).Value;
Check("PO 30,000 -> pending approval", po.Status, PurchaseOrderStatus.PendingApproval);
var early = new GoodsReceiptLineRequest(para, "MAR", new DateOnly(2027, 3, 31), 10, 1, 100, 0, "ok");
Check("receive against unapproved PO", await Throws(new ReceiveGoodsCommand(B, sup, po.Id, "INV1", new[] { early })), "DomainException: This purchase order cannot receive good");
Check("rollback on exception", db.Tx.Last(), "rollback");
db.Batches.Clear(); db.Receipts.Clear(); db.SupplierBalance = 0; // the fake has no real rollback
Check("approve PO", (await Send(new ApprovePurchaseOrderCommand(po.Id))).IsSuccess, true);
Check("shelf life < 6 months needs reason", await Throws(new ReceiveGoodsCommand(B, sup, null, "I", new[] { early with { ShelfLifeOverrideReason = null } })), "DomainException: Batch MAR expires in less than 6 months");
var grn = await Send(new ReceiveGoodsCommand(B, sup, po.Id, "INV1", new[] { early, new GoodsReceiptLineRequest(para, "JUN", new DateOnly(2027, 6, 30), 5, 0, 100, 0, null) }));
Check("receipt ok", grn.IsSuccess, true); Check("PO partially received", grn.Value.PurchaseOrderStatus, PurchaseOrderStatus.PartiallyReceived);
Check("10+1 bonus -> 11 boxes = 330 units", db.Batches[0].Quantity, 330); Check("unit cost 90.91/30", Math.Round(db.Batches[0].UnitCost * 30, 2), 90.91m); Check("supplier balance", db.SupplierBalance, 1500m);
await Send(new ReceiveGoodsCommand(B, sup, null, "INV2", new[] { new GoodsReceiptLineRequest(amox, "A1", new DateOnly(2028, 1, 1), 4, 0, 80, 0, null), new GoodsReceiptLineRequest(cream, "C1", new DateOnly(2028, 1, 1), 10, 0, 50, 0, null) }));
// ---- shift + sale as cashier
me.Become((await Send(new LoginCommand("c@x.com", "pass1234"))).Value);
Check("cashier cannot create items (403)", (await Send(new CreateItemCommand("X", "X", "", "", "", "", 1, 1, null, 1, 0, null, false, ControlSchedule.None, 0, null))).Error.Type, ErrorType.Forbidden);
Check("sale without shift", (await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(para, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 100) }))).Error.Code, "Shift.NotOpen");
var shift = (await Send(new OpenShiftCommand(B, "POS-1", 200))).Value;
Check("second open shift refused", (await Send(new OpenShiftCommand(B, "POS-1", 0))).Error.Code, "Shift.AlreadyOpen");
var s1 = await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(para, UnitType.Box, 1), new SaleLineRequest(para, UnitType.Strip, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 150) }));
Check("sale ok", s1.IsSuccess, true); Check("AC-POS-3 strip = 30", s1.Value.Lines[1].UnitPrice, 30m); Check("total 120", s1.Value.Total, 120m); Check("change 30", s1.Value.ChangeGiven, 30m);
Check("AC-POS-2 FEFO took MAR batch (330-40)", db.Batches[0].Quantity, 290); Check("JUN untouched", db.Batches[1].Quantity, 150);
Check("ETA receipt queued", (s1.Value.EtaStatus, db.Docs[0].Type), (EtaDocumentStatus?)EtaDocumentStatus.Queued is var q ? (q, EtaDocumentType.Receipt) : default);
// FEFO spill-over: 12 boxes = 360 units > 290 in MAR
var s2 = await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(para, UnitType.Box, 12) }, new[] { new PaymentRequest(PaymentMethod.Card, 1000, "ref"), new PaymentRequest(PaymentMethod.Cash, 100) }));
Check("spill-over to JUN", (db.Batches[0].Quantity, db.Batches[1].Quantity), (0, 80)); Check("split payment: cash applied 80", db.Sales[1].Payments.First(p => p.Method == PaymentMethod.Cash).Amount, 80m);
Check("insufficient stock", (await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(para, UnitType.Box, 3) }, new[] { new PaymentRequest(PaymentMethod.Cash, 500) }))).Error.Code, "Stock.Insufficient");
Check("failed sale rolled back", db.Tx.Last(), "rollback");
Check("short payment", await Throws(new CreateSaleCommand(B, new[] { new SaleLineRequest(para, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 50) })), "DomainException: Payment is short by 40.00 EGP.");
// discount override (AC-USR-1, BR-USR-2)
var disc = new CreateSaleCommand(B, new[] { new SaleLineRequest(cream, UnitType.Box, 1, 15) }, new[] { new PaymentRequest(PaymentMethod.Cash, 100) });
Check("15% discount needs manager", (await Send(disc)).Error.Code, "Override.Refused");
Check("self approval refused", (await Send(disc with { DiscountApproval = new ManagerOverride(cashier.Value, "1111") })).Error.Message, "You cannot approve your own request.");
Check("wrong PIN refused", (await Send(disc with { DiscountApproval = new ManagerOverride(pharm.Value, "0000") })).Error.Code, "Override.Refused");
Check("clerk cannot approve", (await Send(disc with { DiscountApproval = new ManagerOverride(clerk.Value, "3333") })).Error.Message, "The approver is not allowed to approve this action.");
var s3 = await Send(disc with { DiscountApproval = new ManagerOverride(pharm.Value, "2222") });
Check("approved discount sale", s3.Value.Total, 96.90m); Check("VAT inside price (96.90 - 96.90/1.14)", s3.Value.VatTotal, 11.90m);
Check("override audited with both names", db.Audit.Last().Reason, "Cashier Cashier, approved by Pharm");
// Rx item needs pharmacist (BR-USR-4) and, since BRD 8.6, a recorded prescription (BR-RX-1)
me.Become((await Send(new LoginCommand("p@x.com", "pass1234"))).Value);
var walkIn = (await Send(new CreatePatientCommand("Walk-in", null, null, null, null))).Value;
var gp = (await Send(new CreatePrescriberCommand("Dr GP", "GP", "LIC-1", null))).Value;
var rxAmox = (await Send(new CreatePrescriptionCommand(B, walkIn, gp, null, clock.Today, null, new[] { new PrescriptionLineRequest(amox, UnitType.Strip, 2, 0, 1, 3, 5, null) }))).Value.Id;
me.Become((await Send(new LoginCommand("c@x.com", "pass1234"))).Value);
var rx0 = new CreateSaleCommand(B, new[] { new SaleLineRequest(amox, UnitType.Strip, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 60) });
Check("BR-RX-1 Rx-only without prescription refused", (await Send(rx0 with { PharmacistApproval = new ManagerOverride(pharm.Value, "2222") })).Error.Code, "Rx.PrescriptionRequired");
var rx = rx0 with { PrescriptionId = rxAmox };
Check("Rx-only by cashier refused", (await Send(rx)).Error.Message, "A licensed pharmacist must approve this sale with their PIN.");
var s4 = await Send(rx with { PharmacistApproval = new ManagerOverride(pharm.Value, "2222"), OfflineId = Guid.Parse("11111111-1111-1111-1111-111111111111"), Buyer = new BuyerRequest("Co", null, "123-456") });
Check("Rx sale approved by pharmacist", db.Sales.Last().PharmacistId, pharm.Value); Check("B2B buyer -> e-invoice", db.Docs.Last().Type, EtaDocumentType.Invoice);
var again = await Send(rx with { PharmacistApproval = new ManagerOverride(pharm.Value, "2222"), OfflineId = Guid.Parse("11111111-1111-1111-1111-111111111111") });
Check("BR-POS-5 offline id not duplicated", (again.Value.Id, db.Sales.Count), (s4.Value.Id, 4));
clock.UtcNow = new DateTime(2027, 1, 2, 10, 0, 0, DateTimeKind.Utc);
Check("expired licence refused", (await Send(rx with { PharmacistApproval = new ManagerOverride(pharm.Value, "2222") })).Error.Message, "The approver is not a pharmacist with a valid licence.");
clock.UtcNow = new DateTime(2026, 11, 12, 11, 0, 0, DateTimeKind.Utc);
// recall (AC-POS-4) on a chosen batch
me.Become(owner); await Send(new RecallBatchCommand(cream, "C1", "EDA recall")); me.Become((await Send(new LoginCommand("c@x.com", "pass1234"))).Value);
Check("recalled batch blocked", (await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(cream, UnitType.Box, 1, 0, db.Batches.First(b => b.BatchNumber == "C1").Id) }, new[] { new PaymentRequest(PaymentMethod.Cash, 200) }))).Error.Code, "Stock.BatchRecalled");
Check("recalled batch skipped by FEFO", (await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(cream, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 200) }))).Error.Code, "Stock.Insufficient");
// buyer id threshold (BR-POS-6)
Check("buyer id rule", (Throws2(() => Sale.Create(1, 1, 1, 1, null, null, null, 0, new[] { SaleLine.Create(1, db.Items[0], UnitType.Box, 2000, 90, 0, 0, new[] { new BatchAllocation(1, 60000, 1) }) }, new[] { new TenderedPayment(PaymentMethod.Card, 180000, null) }, clock.UtcNow, 150000))), "This receipt is large enough to require the buyer's name and national ID.");
// ---- return (Figure 12)
var ret = await Send(new ReturnSaleCommand(s2.Value.Id, new[] { new ReturnLineRequest(1, 2, true) }, RefundMethod.Cash, "changed mind"));
Check("refund 2 of 12 boxes = 180", ret.Value.RefundTotal, 180m); Check("stock back to original batch", db.Batches[0].Quantity, 60); Check("return doc type", ret.Value.EtaDocumentType, EtaDocumentType.ReturnReceipt);
Check("return doc references original", db.Docs.Last().OriginalDocumentId, db.Docs.First(x => x.SaleId == s2.Value.Id).Id);
Check("cannot return more than remaining", await Throws(new ReturnSaleCommand(s2.Value.Id, new[] { new ReturnLineRequest(1, 11, true) }, RefundMethod.Cash, "x")), "DomainException: Line 1: only 10 can still be returned.");
var ret2 = await Send(new ReturnSaleCommand(s2.Value.Id, new[] { new ReturnLineRequest(1, 10, false) }, RefundMethod.Cash, "damaged"));
Check("non-resaleable not restocked", (ret2.Value.RefundTotal, db.Batches[0].Quantity, db.Batches[1].Quantity), (900m, 60, 80));
clock.UtcNow = clock.UtcNow.AddDays(15);
Check("return after policy days", await Throws(new ReturnSaleCommand(s1.Value.Id, new[] { new ReturnLineRequest(1, 1, true) }, RefundMethod.Cash, "late")), "DomainException: The return period of 14 days has passed ");
clock.UtcNow = new DateTime(2026, 11, 12, 12, 0, 0, DateTimeKind.Utc);
// ---- shift close (Figure 11)
await Send(new RecordCashMovementCommand(shift, CashMovementType.PayOut, 20, "tea")); await Send(new RecordCashMovementCommand(shift, CashMovementType.PayIn, 1000, "bank"));
var x = (await Send(new GetShiftSummaryQuery(shift))).Value;
// cash: s1 120 + s2 80 + s3 96.90 + s4 60 = 356.90 ; refunds 1080 ; payout 20 ; float 200
Check("X-report expected cash", x.ExpectedCash, 200 + 356.90m - 1080 - 20 + 1000);
Check("variance without note", await Throws(new CloseShiftCommand(shift, x.ExpectedCash + 10, null, null)), "DomainException: A cash variance needs a note from the c");
Check("big variance needs manager", (await Send(new CloseShiftCommand(shift, x.ExpectedCash + 100, "?", null))).Error.Code, "Override.Refused");
var z = await Send(new CloseShiftCommand(shift, x.ExpectedCash + 100, "found cash", new ManagerOverride(pharm.Value, "2222")));
Check("shift closed with approved variance", (z.Value.Status, z.Value.Variance), (ShiftStatus.Closed, (decimal?)100m));
// ---- disabled user is stopped at once (AC-USR-2)
me.Become(owner); var u5 = db.Users.First(u => u.Email == "u5@x.com");
var u5login = (await Send(new LoginCommand("u5@x.com", "pass1234"))).Value;
Check("disable user", (await Send(new DisableUserCommand(u5.Id))).IsSuccess, true);
me.Become(u5login); Check("disabled user's token no longer works", (await Send(new GetBranchesQuery())).Error.Type, ErrorType.Unauthorized);
Check("disabled user cannot log in", (await Send(new LoginCommand("u5@x.com", "pass1234"))).Error.Code, "Auth.Invalid");
// ---- stock adjust (BR-INV-3)
me.Become((await Send(new LoginCommand("k@x.com", "pass1234"))).Value);
var jun = db.Batches[1];
Check("small adjustment ok", (await Send(new AdjustStockCommand(jun.Id, -10, AdjustmentReason.Damage, null, null))).IsSuccess, true);
Check("adjust below zero", (await Send(new AdjustStockCommand(jun.Id, -500, AdjustmentReason.Theft, null, new ManagerOverride(owner.UserId, "x")))).Error.Type, ErrorType.Forbidden);
var amoxBatch = db.Batches.First(b => b.BatchNumber == "A1"); // 64 units at 5 EGP ; lose 60 = 300 < 1000 ok
rules.Inventory.GetType().GetProperty("AdjustmentApprovalLimit")!.SetValue(rules.Inventory, 100m);
Check("large loss needs approval", (await Send(new AdjustStockCommand(amoxBatch.Id, -60, AdjustmentReason.Theft, null, null))).Error.Code, "Override.Refused");
// ==== BRD 8.6 prescriptions and 8.7 controlled drugs ====
me.Become(owner);
db.AddDrug(1, "Amoxicillin 500", true, ControlSchedule.None, new IngredientInfo("AMOXICILLIN", "Amoxicillin", "PENICILLINS", 500, 3000, null));
db.AddDrug(2, "Warfarin 5", true, ControlSchedule.None, new IngredientInfo("WARFARIN", "Warfarin", "ANTICOAGULANTS", 5, null, null));
db.AddDrug(3, "Aspirin 75", false, ControlSchedule.None, new IngredientInfo("ASPIRIN", "Aspirin", "SALICYLATES", 75, 4000, 16));
db.AddDrug(4, "Ibuprofen 400", false, ControlSchedule.None, new IngredientInfo("IBUPROFEN", "Ibuprofen", "NSAIDS", 400, 2400, null));
db.AddDrug(5, "Tramadol 50", true, ControlSchedule.Psychotropic, new IngredientInfo("TRAMADOL", "Tramadol", "OPIOIDS", 50, 400, 12));
db.Interactions.Add(new DrugInteraction("ASPIRIN", "WARFARIN", AlertSeverity.Major, "Higher risk of bleeding.", "Avoid"));
db.Interactions.Add(new DrugInteraction("IBUPROFEN", "WARFARIN", AlertSeverity.Major, "Higher risk of bleeding.", "Avoid"));
var amoxD = (await Send(new CreateItemCommand("AMX2", "Amoxicillin 500", "أموكسيسيلين", "Amoxicillin", "500mg", "Capsule", 2, 8, 120, 120, 0, null, false, ControlSchedule.None, 0, null, DrugId: 1))).Value;
Check("RX-01 the drug database makes the item Rx-only", db.Items.Last().IsRxOnly, true);
var warf = (await Send(new CreateItemCommand("WRF", "Warfarin 5", "", "Warfarin", "5mg", "Tablet", 1, 10, 50, 50, 0, null, false, ControlSchedule.None, 0, null, DrugId: 2))).Value;
var asp = (await Send(new CreateItemCommand("ASP", "Aspirin 75", "", "Aspirin", "75mg", "Tablet", 1, 10, 10, 10, 0, null, false, ControlSchedule.None, 0, null, DrugId: 3))).Value;
var ibu = (await Send(new CreateItemCommand("IBU", "Ibuprofen 400", "", "Ibuprofen", "400mg", "Tablet", 1, 10, 20, 20, 0, null, false, ControlSchedule.None, 0, null, DrugId: 4))).Value;
var tram = (await Send(new CreateItemCommand("TRM", "Tramadol 50", "ترامادول", "Tramadol", "50mg", "Capsule", 1, 10, 40, 40, 0, null, false, ControlSchedule.None, 0, null, DrugId: 5, ControlledLimitPerPrescription: 20, ControlledLimitPerPatient: 30))).Value;
Check("CTL-01 control table comes from the drug database", db.Items.Last().ControlSchedule, ControlSchedule.Psychotropic);
Check("limits only for controlled items", await Throws(new CreateItemCommand("BAD", "Bad", "", "", "", "", 1, 1, null, 1, 0, null, false, ControlSchedule.None, 0, null, ControlledLimitPerPrescription: 5)), "DomainException: Dispensing limits apply only to controlled items.");
Check("unknown drug refused", (await Send(new CreateItemCommand("BAD2", "Bad", "", "", "", "", 1, 1, null, 1, 0, null, false, ControlSchedule.None, 0, null, DrugId: 99))).Error.Code, "Drug.NotFound");
GoodsReceiptLineRequest In(int item, string batch, int boxes) => new(item, batch, new DateOnly(2028, 6, 30), boxes, 0, 10, 0, null);
Check("CTL-02 a non-pharmacist cannot receive controlled items", (await Send(new ReceiveGoodsCommand(B, sup, null, "INV3", new[] { In(tram, "T1", 5) }))).Error.Code, "Controlled.PharmacistOnly");
await Send(new ReceiveGoodsCommand(B, sup, null, "INV4", new[] { In(amoxD, "AX", 5), In(warf, "W1", 5), In(asp, "S1", 5), In(ibu, "I1", 5) }));
Check("ordinary receipt writes no register entry", db.Register.Count, 0);
var ph = (await Send(new LoginCommand("p@x.com", "pass1234"))).Value; me.Become(ph);
Check("pharmacist receives controlled", (await Send(new ReceiveGoodsCommand(B, sup, null, "INV5", new[] { In(tram, "T1", 5) }))).IsSuccess, true);
Check("CTL-04 purchase entry with running balance", (db.Register.Last().Type, db.Register.Last().Quantity, db.Register.Last().Balance), (RegisterEntryType.Purchase, 50, 50));
// patients and prescribers
var pat = (await Send(new CreatePatientCommand("Mona", "29001011234567", "01001234567", new DateOnly(1990, 1, 1), new[] { new PatientAllergy("penicillins", "rash") }))).Value;
Check("allergy code stored in upper case", db.Patients.Last().Allergies[0].AllergenCode, "PENICILLINS");
Check("second patient with the same national ID refused", (await Send(new CreatePatientCommand("Mona 2", "29001011234567", null, null, null))).Error.Code, "Patient.Exists");
Check("national ID must have 14 digits", await Throws(new CreatePatientCommand("X", "123", null, null, null)), "DomainException: An Egyptian national ID has 14 digits.");
var child = (await Send(new CreatePatientCommand("Omar", null, null, new DateOnly(2018, 5, 1), null))).Value;
var doc = (await Send(new CreatePrescriberCommand("Dr Hany", "GP", "LIC-77", "Clinic"))).Value;
var docNoLicence = (await Send(new CreatePrescriberCommand("Dr Sara", null, null, null))).Value;
// RX-02 / RX-03 alerts panel
var a1 = (await Send(new CheckMedicinesQuery(pat, new[] { new ItemToCheck(amoxD) }))).Value;
Check("AC-RX-1 penicillin allergy + amoxicillin -> contraindicated alert", (a1[0].Type, a1[0].Severity, a1[0].RequiresOverride), (AlertType.Allergy, AlertSeverity.Contraindicated, true));
Check("RX-02 warfarin + aspirin -> major interaction", (await Send(new CheckMedicinesQuery(null, new[] { new ItemToCheck(warf), new ItemToCheck(asp) }))).Value.Single().Severity, AlertSeverity.Major);
Check("RX-02 aspirin under 16 -> age warning", (await Send(new CheckMedicinesQuery(child, new[] { new ItemToCheck(asp) }))).Value.Single().Type, AlertType.AgeWarning);
Check("RX-02 2 x 400 mg x 4 a day -> above 2400 mg", (await Send(new CheckMedicinesQuery(null, new[] { new ItemToCheck(ibu, 2, 4) }))).Value.Single().Type, AlertType.MaxDailyDose);
Check("RX-02 1 x 400 mg x 3 a day -> no alert", (await Send(new CheckMedicinesQuery(null, new[] { new ItemToCheck(ibu, 1, 3) }))).Value.Count, 0);
me.Become(owner); var amoxGeneric = (await Send(new CreateItemCommand("AMX3", "Amoxicillin generic", "", "Amoxicillin", "500mg", "Capsule", 2, 8, 90, 90, 0, null, false, ControlSchedule.None, 0, null, DrugId: 1))).Value; me.Become(ph);
var dup = (await Send(new CheckMedicinesQuery(null, new[] { new ItemToCheck(amoxD), new ItemToCheck(amoxGeneric) }))).Value.Single();
Check("RX-02 duplicate therapy: two brands of amoxicillin", (dup.Type, dup.Severity, dup.Code), (AlertType.DuplicateTherapy, AlertSeverity.Major, "DUPLICATE:AMOXICILLIN"));
Check("the same item on two lines is not a duplicate", (await Send(new CheckMedicinesQuery(null, new[] { new ItemToCheck(amoxD), new ItemToCheck(amoxD) }))).Value.Count, 0);
Check("an item with no drug data raises nothing", (await Send(new CheckMedicinesQuery(null, new[] { new ItemToCheck(amoxD), new ItemToCheck(amox) }))).Value.Count, 0);
// AC-RX-2: 3 boxes prescribed, 1 dispensed, 2 left
var rx1 = (await Send(new CreatePrescriptionCommand(B, pat, doc, "RX-100", clock.Today, "infection", new[] { new PrescriptionLineRequest(amoxD, UnitType.Box, 3, 0, 1, 3, 7, null) }))).Value;
Check("RX-03 alerts shown when the prescription is recorded", rx1.Alerts.Any(a => a.Type == AlertType.Allergy), true);
await Send(new OpenShiftCommand(B, "POS-2", 0));
var sell = new CreateSaleCommand(B, new[] { new SaleLineRequest(amoxD, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 200) }, PrescriptionId: rx1.Id);
Check("BR-RX-2 contraindicated alert needs an override", (await Send(sell)).Error.Code, "Clinical.OverrideRequired");
Check("blank reason is not an override", (await Send(sell with { AlertOverrides = new[] { new AlertOverride(rx1.Alerts[0].Code, " ") } })).Error.Code, "Clinical.OverrideRequired");
var okSale = await Send(sell with { AlertOverrides = new[] { new AlertOverride(rx1.Alerts[0].Code, "Prescriber confirmed by phone") }, CounsellingNote = "Take after meals" });
Check("sale with override", okSale.IsSuccess, true);
var rx1Now = (await Send(new GetPrescriptionQuery(rx1.Id))).Value;
Check("AC-RX-2 two boxes remain", (rx1Now.Lines[0].RemainingInUnit, rx1Now.Status), (2m, PrescriptionStatus.PartiallyDispensed));
Check("dispense keeps the alert and the reason", (db.Dispenses.Last().Alerts.Count, db.Dispenses.Last().Overrides[0].Reason, db.Dispenses.Last().CounsellingNote), (1, "Prescriber confirmed by phone", "Take after meals"));
Check("override audited", db.Audit.Any(a => a.Action == "AlertOverridden" && a.RecordId == okSale.Value.Id.ToString()), true);
Check("cannot dispense more than is left", await Throws(sell with { Lines = new[] { new SaleLineRequest(amoxD, UnitType.Box, 3) }, AlertOverrides = new[] { new AlertOverride(rx1.Alerts[0].Code, "ok") } }), "DomainException: Amoxicillin 500: only 2 Box left");
Check("rollback restored the prescription", (await Send(new GetPrescriptionQuery(rx1.Id))).Value.Lines[0].RemainingInUnit, 2m);
var labels = (await Send(new GetDispenseLabelsQuery(okSale.Value.Id))).Value;
Check("RX-07 Arabic label", labels[0].DirectionsAr, "1 Capsule 3 مرات يوميًا لمدة 7 أيام.");
Check("RX-07 English label", labels[0].DirectionsEn, "Take 1 capsule 3 times a day for 7 days.");
// BR-RX-1 "record later"
var warfSale = new CreateSaleCommand(B, new[] { new SaleLineRequest(warf, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 100) });
Check("BR-RX-1 off: prescription required", (await Send(warfSale)).Error.Code, "Rx.PrescriptionRequired");
R.Set(rules.Clinical, "AllowRecordPrescriptionLater", true);
Check("BR-RX-1 on: a pharmacist may record later", ((await Send(warfSale)).IsSuccess, db.Dispenses.Last().PrescriptionPending), (true, true));
R.Set(rules.Clinical, "AllowRecordPrescriptionLater", false);
// current medication from an earlier visit is checked (RX-02 + RX-08)
var rxW = (await Send(new CreatePrescriptionCommand(B, pat, doc, "RX-101", clock.Today, null, new[] { new PrescriptionLineRequest(warf, UnitType.Box, 1, 2, 1, 1, 30, null) }))).Value.Id;
await Send(warfSale with { PrescriptionId = rxW });
var withCurrent = (await Send(new CheckMedicinesQuery(pat, new[] { new ItemToCheck(asp) }))).Value.Single();
Check("aspirin vs warfarin the patient already takes", (withCurrent.Severity, withCurrent.Message.Contains("already takes")), (AlertSeverity.Major, true));
Check("RX-08 history across visits", (await Send(new GetPatientProfileQuery(pat))).Value.History.Count, 2);
// CTL-03 details and the image (RX-05, BR-RX-3)
SaleLineRequest Tram(int strips) => new(tram, UnitType.Strip, strips);
var rxT = (await Send(new CreatePrescriptionCommand(B, pat, docNoLicence, null, clock.Today, null, new[] { new PrescriptionLineRequest(tram, UnitType.Strip, 1, 0, 1, 2, 5, null) }))).Value.Id;
var tSale = new CreateSaleCommand(B, new[] { Tram(1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 40) }, PrescriptionId: rxT);
var missing = (await Send(tSale)).Error;
Check("CTL-03 missing licence, number and image", (missing.Code, missing.Message), ("Controlled.DetailsMissing", "A controlled medicine needs the prescriber's licence number, the prescription number, an image of the prescription before it is dispensed."));
var rxT2 = (await Send(new CreatePrescriptionCommand(B, pat, doc, "RX-200", clock.Today, null, new[] { new PrescriptionLineRequest(tram, UnitType.Strip, 3, 0, 1, 2, 5, null) }))).Value.Id;
Check("CTL-03 image still missing", (await Send(tSale with { PrescriptionId = rxT2 })).Error.Message.Contains("an image of the prescription"), true);
byte[] png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
Check("RX-05 a JPEG sent as PNG is refused", (await Send(new AddPrescriptionImageCommand(rxT2, "image/png", new byte[] { 0xFF, 0xD8, 0xFF, 0 }))).Error.Code, "Image.Type");
Check("RX-05 a text file is refused", (await Send(new AddPrescriptionImageCommand(rxT2, "image/png", "hello"u8.ToArray()))).Error.Code, "Image.Type");
var img = (await Send(new AddPrescriptionImageCommand(rxT2, "image/png", png))).Value;
var viewed = (await Send(new GetPrescriptionImageQuery(rxT2, img))).Value;
Check("BR-RX-3 image read back and the view is logged", (viewed.Content.SequenceEqual(png), db.Audit.Last().Action), (true, "PrescriptionImageViewed"));
// CTL-02 at the till: a cashier with a pharmacist's PIN is not enough
me.Become((await Send(new LoginCommand("c@x.com", "pass1234"))).Value); await Send(new OpenShiftCommand(B, "POS-1", 0));
Check("CTL-02 cashier + pharmacist PIN refused for controlled", (await Send(tSale with { PrescriptionId = rxT2, PharmacistApproval = new ManagerOverride(pharm.Value, "2222") })).Error.Code, "Controlled.PharmacistOnly");
me.Become(ph);
// CTL-08 limits: 20 units per prescription, 30 per patient in 30 days
var over = (await Send(tSale with { PrescriptionId = rxT2, Lines = new[] { Tram(3) }, Payments = new[] { new PaymentRequest(PaymentMethod.Cash, 120) } })).Error;
Check("CTL-08 per-prescription limit raises an alert", (over.Code, over.Message.Contains($"CTL-LIMIT-RX:{tram}")), ("Clinical.OverrideRequired", true));
var t2 = await Send(tSale with { PrescriptionId = rxT2 });
var e2 = db.Register.Last();
Check("AC-CTL-1 register entry with patient ID and Rx image; balance down by 10", (e2.Type, e2.Quantity, e2.Balance, e2.PatientNationalId, e2.PrescriptionImageId, e2.PrescriberLicence), (RegisterEntryType.Dispense, -10, 40, "29001011234567", (int?)img, "LIC-77"));
var rxT3 = (await Send(new CreatePrescriptionCommand(B, pat, doc, "RX-300", clock.Today, null, new[] { new PrescriptionLineRequest(tram, UnitType.Strip, 3, 0, 1, 2, 5, null) }))).Value.Id;
await Send(new AddPrescriptionImageCommand(rxT3, "image/png", png));
Check("20 units: at both limits, allowed", (await Send(tSale with { PrescriptionId = rxT3, Lines = new[] { Tram(2) }, Payments = new[] { new PaymentRequest(PaymentMethod.Cash, 80) } })).IsSuccess, true);
var both = (await Send(tSale with { PrescriptionId = rxT3 })).Error.Message;
Check("CTL-08 both limits exceeded", (both.Contains($"CTL-LIMIT-RX:{tram}"), both.Contains($"CTL-LIMIT-PATIENT:{tram}")), (true, true));
Check("with documented reasons it goes through", (await Send(tSale with { PrescriptionId = rxT3, AlertOverrides = new[] { new AlertOverride($"CTL-LIMIT-RX:{tram}", "Cancer pain, oncologist letter"), new AlertOverride($"CTL-LIMIT-PATIENT:{tram}", "Cancer pain, oncologist letter") } })).IsSuccess, true);
Check("register balance 50-10-20-10", db.Register.Last().Balance, 10);
Check("controlled items are not returned at the counter", (await Send(new ReturnSaleCommand(t2.Value.Id, new[] { new ReturnLineRequest(1, 1, true) }, RefundMethod.Cash, "x"))).Error.Code, "Controlled.NoCounterReturn");
// CTL-06 signed balance check and US-CTL-3 alerts
Check("count must be signed with the pharmacist's own PIN", (await Send(new RecordBalanceCheckCommand(B, tram, 10, "0000", null))).Error.Code, "Override.Refused");
Check("count matches", (await Send(new RecordBalanceCheckCommand(B, tram, 10, "2222", null))).Value.IsMismatch, false);
Check("a mismatch needs a note", await Throws(new RecordBalanceCheckCommand(B, tram, 9, "2222", null)), "DomainException: The count does not match the register.");
Check("mismatch recorded and audited", ((await Send(new RecordBalanceCheckCommand(B, tram, 9, "2222", "one strip missing"))).Value.IsMismatch, db.Audit.Last().Action), (true, "BalanceMismatch"));
me.Become(owner);
Check("US-CTL-3 owner sees the mismatch", (await Send(new GetControlledStatusQuery(B, true))).Value.Single().ItemId, tram);
// CTL-05 corrections, BR-CTL-2
Check("owner cannot write to the register", (await Send(new CorrectRegisterEntryCommand(e2.Id, 0, "typo"))).Error.Code, "Controlled.PharmacistOnly");
me.Become(ph);
Check("correction added", (await Send(new CorrectRegisterEntryCommand(e2.Id, 0, "Wrong national ID typed"))).IsSuccess, true);
Check("correction points to the original, which is unchanged", (db.Register.Last().Type, db.Register.Last().CorrectsEntryId, db.Register.Last().Balance, e2.Quantity), (RegisterEntryType.Correction, (long?)e2.Id, 10, -10));
Check("a correction of a correction is refused", await Throws(new CorrectRegisterEntryCommand(db.Register.Last().Id, 0, "x")), "DomainException: Correct the original entry, not another correction.");
// destruction through a stock adjustment (CTL-04)
var tBatch = db.Batches.First(b => b.BatchNumber == "T1");
me.Become((await Send(new LoginCommand("k@x.com", "pass1234"))).Value);
Check("inventory clerk cannot adjust a controlled item", (await Send(new AdjustStockCommand(tBatch.Id, -1, AdjustmentReason.Damage, null, null))).Error.Code, "Controlled.PharmacistOnly");
me.Become(ph);
await Send(new AdjustStockCommand(tBatch.Id, -1, AdjustmentReason.Damage, "broken capsule", null));
Check("damage -> destruction entry", (db.Register.Last().Type, db.Register.Last().Quantity, db.Register.Last().Balance), (RegisterEntryType.Destruction, -1, 9));
// CTL-07 export
var csv = (await Send(new ExportControlledRegisterQuery(B, tram, clock.Today.AddDays(-1), clock.Today.AddDays(1)))).Value;
var csvText = System.Text.Encoding.UTF8.GetString(csv.Content, 3, csv.Content.Length - 3);
Check("CTL-07 CSV with BOM, Arabic header and patient ID", (csv.Content[0], csv.Content[1], csv.Content[2], csvText.Contains("الرصيد"), csvText.Contains("29001011234567")), ((byte)0xEF, (byte)0xBB, (byte)0xBF, true, true));
Check("export audited", db.Audit.Last().Action, "RegisterExported");
me.Become(owner);
// ==== BRD 8.8 multi-branch and warehouse ====
int B2 = db.Branches[1].Id, W = db.Branches[2].Id;
await Send(new ReceiveGoodsCommand(W, sup, null, "INV-W", new[] { new GoodsReceiptLineRequest(para, "WH1", new DateOnly(2028, 1, 1), 20, 0, 90, 0, null) }));
var whBatch = db.Batches.Single(b => b.BranchId == W && b.BatchNumber == "WH1");
Check("warehouse stocked: 20 boxes = 600 units", whBatch.Quantity, 600);
Check("a transfer needs two locations", await Throws(new RequestTransferCommand(B, B, new[] { new TransferLineRequest(para, UnitType.Box, 1) }, null)), "DomainException: A transfer needs two different locations.");
var tr = (await Send(new RequestTransferCommand(W, B, new[] { new TransferLineRequest(para, UnitType.Box, 20) }, "weekly refill"))).Value;
Check("US-MBR-2 request recorded", db.Transfers.Last().Status, TransferStatus.Requested);
Check("cannot ship before approval", await Throws(new ShipTransferCommand(tr)), "DomainException: Only an approved transfer can be shipped (it is Requested).");
await Send(new ApproveTransferCommand(tr));
var shipped = (await Send(new ShipTransferCommand(tr))).Value;
Check("MBR-03 shipped FEFO from the warehouse batch", (shipped.Status, shipped.Batches.Single().BatchNumber, shipped.Batches.Single().QuantitySent), (TransferStatus.InTransit, "WH1", 600));
Check("BR-MBR-1 out of the warehouse", db.Batches.Single(b => b.Id == whBatch.Id).Quantity, 0);
var matrix = (await Send(new GetStockMatrixQuery("PARA"))).Value.Single();
Check("MBR-05 in transit counts in the tenant total, not in a branch", (matrix.InTransit, matrix.Branches.Single(b => b.BranchId == B).InTransitHere, matrix.TenantTotal - matrix.Branches.Sum(b => b.Sellable + b.NotSellable)), (600, 600, 600));
Check("a shortage needs a note", await Throws(new ReceiveTransferCommand(tr, new[] { new TransferReceiptLine(whBatch.Id, 540) }, null)), "DomainException: Less than shipped arrived.");
Check("every shipped batch must be counted", await Throws(new ReceiveTransferCommand(tr, Array.Empty<TransferReceiptLine>(), "x")), "DomainException: Batch WH1 was shipped: enter how much arrived, even if 0.");
var got = (await Send(new ReceiveTransferCommand(tr, new[] { new TransferReceiptLine(whBatch.Id, 540) }, "2 boxes crushed in the van"))).Value;
var arrived = db.Batches.Single(b => b.BranchId == B && b.BatchNumber == "WH1");
Check("AC-MBR-1 18 of 20 boxes received, 2 short", (got.Status, got.Batches.Single().QuantityReceived, got.Batches.Single().Shortage), (TransferStatus.ReceivedWithShortage, (int?)540, 60));
Check("BR-MBR-2 same batch and expiry at the destination", (arrived.Quantity, arrived.ExpiryDate, arrived.UnitCost), (540, new DateOnly(2028, 1, 1), whBatch.UnitCost));
Check("AC-MBR-1 the source is told about the shortage", db.Audit.Last() is { Action: "TransferShortage", BranchId: var src } && src == W, true);
Check("shortages listed for HQ", (await Send(new GetTransfersQuery(null, TransferStatus.ReceivedWithShortage))).Value.Single().TotalShortage, 60);
Check("stock card: transfer out and in", (db.Moves.Any(m => m.Type == MovementType.TransferOut && m.Quantity == -600), db.Moves.Any(m => m.Type == MovementType.TransferIn && m.Quantity == 540)), (true, true));
var cancelled = (await Send(new RequestTransferCommand(W, B, new[] { new TransferLineRequest(para, UnitType.Box, 1) }, null))).Value;
await Send(new CancelTransferCommand(cancelled, "ordered by mistake"));
Check("a cancelled transfer cannot be approved", await Throws(new ApproveTransferCommand(cancelled)), "DomainException: A transfer cannot go from Cancelled to Approved.");
Check("nothing in stock -> nothing to ship", await Throws(new ShipTransferCommand((await Send(new CreateDirectTransferCommand(W, B, new[] { new TransferLineRequest(para, UnitType.Box, 1) }, null))).Value)), "DomainException: None of the items is in stock at the source.");
// BR-MBR-3: controlled items, pharmacist at each end, register entries at both branches
var ph2 = await Send(new CreateUserCommand("Pharm2", "0106", "p2@x.com", "pass1234", "4444", "PHARMACIST", new[] { B2 }, true, "LIC-2", new DateOnly(2027, 6, 1)));
var trT = (await Send(new CreateDirectTransferCommand(B, B2, new[] { new TransferLineRequest(tram, UnitType.Unit, 5) }, null))).Value;
Check("MBR-04 direct transfer is approved at once", db.Transfers.Last().Status, TransferStatus.Approved);
Check("controlled: owner cannot ship", (await Send(new ShipTransferCommand(trT))).Error.Code, "Controlled.PharmacistOnly");
me.Become(ph); await Send(new ShipTransferCommand(trT));
Check("BR-MBR-3 register out at the source", (db.Register.Last().Type, db.Register.Last().BranchId, db.Register.Last().Quantity, db.Register.Last().Balance), (RegisterEntryType.TransferOut, B, -5, 4));
Check("receiver must work at the destination", (await Send(new ReceiveTransferCommand(trT, new[] { new TransferReceiptLine(tBatch.Id, 5) }, null))).Error.Code, "Auth.Branch");
me.Become((await Send(new LoginCommand("p2@x.com", "pass1234"))).Value);
await Send(new ReceiveTransferCommand(trT, new[] { new TransferReceiptLine(tBatch.Id, 5) }, null));
Check("BR-MBR-3 register in at the destination", (db.Register.Last().Type, db.Register.Last().BranchId, db.Register.Last().Quantity, db.Register.Last().Balance), (RegisterEntryType.TransferIn, B2, 5, 5));
// MBR-02 branch price and visibility
me.Become(owner);
await Send(new SetBranchItemSettingCommand(B, para, 85, 100, 2000, false));
Check("branch price change audited", (db.Audit.Last().Action, db.Audit.Last().OldValue, db.Audit.Last().NewValue), ("BranchPriceChanged", "90.00", "85.00"));
Check("min above max refused", await Throws(new SetBranchItemSettingCommand(B, para, null, 10, 5, false)), "DomainException: The minimum stock cannot be above the maximum.");
await Send(new SetBranchItemSettingCommand(B, cream, null, null, null, true));
me.Become(ph);
var branchSale = await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(para, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 100) }));
Check("US-MBR-1 the branch sells at its own price", (branchSale.Value.Lines[0].UnitPrice, branchSale.Value.Total), (85m, 85m));
Check("a hidden item is not sold in the branch", (await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(cream, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 200) }))).Error.Code, "Item.NotSoldHere");
me.Become(owner);
var perf = (await Send(new GetBranchPerformanceQuery(clock.Today.AddDays(-29), clock.Today))).Value.Single();
Check("MBR-08 margin and stock days", (perf.GrossMargin, perf.MarginPercent, perf.StockDays), (500m, (decimal?)50.0m, (decimal?)180.0m));
Check("MBR-08 dates checked", (await Send(new GetBranchPerformanceQuery(clock.Today, clock.Today.AddDays(-1)))).Error.Code, "Performance.Dates");

// ==== BRD 8.10 insurance ====
me.Become(owner);
var vitc = (await Send(new CreateItemCommand("VITC", "Vitamin C 1g", "", "Ascorbic acid", "1g", "Tablet", 1, 10, 200, 200, 0, null, false, ControlSchedule.None, 0, null))).Value;
var vitd = (await Send(new CreateItemCommand("VITD", "Vitamin D 50k", "", "Cholecalciferol", "50000IU", "Capsule", 1, 10, 100, 100, 0, null, false, ControlSchedule.None, 0, null))).Value;
await Send(new ReceiveGoodsCommand(B, sup, null, "INV-I", new[] { In(vitc, "VC1", 10), In(vitd, "VD1", 10) }));
var misr = (await Send(new CreateInsurerCommand("Misr Insurance", "misr"))).Value;
Check("insurer code in upper case", db.Insurers.Single().Code, "MISR");
Check("coverage above 100% refused", await Throws(new CreatePlanCommand(misr, "Bad", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 120, 0, 0, 0, null, null, FormularyMode.Open, 0, null)), "DomainException: ");
var gold = (await Send(new CreatePlanCommand(misr, "Gold", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 90, 80, 0, 0, null, 300, FormularyMode.Open, 0,
    new[] { new PlanItem(para, PlanItemRule.Excluded, null), new PlanItem(vitd, PlanItemRule.RequiresApproval, 90) }))).Value;
var card = (await Send(new CreateInsuranceCardCommand(pat, gold, "M-555", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), null, null))).Value;
var oldCard = (await Send(new CreateInsuranceCardCommand(pat, gold, "M-OLD", new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31), null, null))).Value;
var elig = (await Send(new CheckEligibilityQuery(card))).Value;
Check("INS-03 no API: valid card, call the insurer", (elig.CardValid, elig.PlanValid, elig.CheckedOnline), (true, true, false));
me.Become(ph);
var rxI = (await Send(new CreatePrescriptionCommand(B, pat, doc, "RX-INS", clock.Today, null, new[] { new PrescriptionLineRequest(vitc, UnitType.Box, 1, 0, 1, 1, 10, null) }))).Value.Id;
await Send(new AddPrescriptionImageCommand(rxI, "image/png", png));
var insSale = new CreateSaleCommand(B, new[] { new SaleLineRequest(vitc, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 40) }, PrescriptionId: rxI, Insurance: new InsuranceRequest(card));
Check("INS-03 no reference -> call the insurer", (await Send(insSale)).Error.Code, "Insurance.EligibilityRequired");
Check("no counter discount on an insured sale", (await Send(insSale with { InvoiceDiscountPercent = 5, Insurance = new InsuranceRequest(card, "TEL-1") })).Error.Code, "Insurance.NoDiscount");
Check("the insurance credit is not tendered by hand", (await Send(insSale with { Insurance = new InsuranceRequest(card, "TEL-1"), Payments = new[] { new PaymentRequest(PaymentMethod.InsuranceCredit, 160) } })).Error.Code, "Insurance.CreditTendered");
Check("expired card refused", (await Send(insSale with { Insurance = new InsuranceRequest(oldCard, "TEL-1") })).Error.Code, "Insurance.CardInvalid");
db.Eligibility = new EligibilityResult(true, false, null, "Membership suspended");
Check("INS-03 the insurer's API says no", (await Send(insSale with { Insurance = new InsuranceRequest(card, "TEL-1") })).Error.Message, "Membership suspended");
db.Eligibility = new EligibilityResult(false, false, null, null);
var a1Sale = await Send(insSale with { Insurance = new InsuranceRequest(card, "TEL-1") });
var a1Ins = db.InsuranceSales.Last();
Check("AC-INS-1 200 EGP at 80% -> insurer 160, patient 40", (a1Sale.Value.Total, a1Ins.InsurerShare, a1Ins.PatientShare), (200m, 160m, 40m));
Check("INS-05 insurer share on credit, patient pays cash", (db.Sales.Last().Payments.Single(p => p.Method == PaymentMethod.InsuranceCredit).Amount, db.Sales.Last().Payments.Single(p => p.Method == PaymentMethod.Cash).Amount, a1Sale.Value.ChangeGiven), (160m, 40m, 0m));
Check("insured sale keeps the eligibility reference", (a1Ins.EligibilityReference, a1Ins.Status), ("TEL-1", InsuranceSaleStatus.Unclaimed));
var exSale = await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(para, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 85) }, Insurance: new InsuranceRequest(card, "TEL-2")));
Check("BR-INS-1 excluded item: patient pays it all", (db.InsuranceSales.Last().InsurerShare, db.InsuranceSales.Last().PatientShare), (0m, 85m));
var dSale = new CreateSaleCommand(B, new[] { new SaleLineRequest(vitd, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 90) }, Insurance: new InsuranceRequest(card, "TEL-3"));
Check("BR-INS-2 contract price 90 instead of 100", (await Send(dSale)).Value.Total, 90m);
Check("INS-04 no pre-approval: not covered", db.InsuranceSales.Last().InsurerShare, 0m);
var pa = (await Send(new RequestPreApprovalCommand(card, null, new[] { new PreApprovalItemRequest(vitd, 10) }))).Value;
Check("a pending pre-approval cannot be used", (await Send(dSale with { Insurance = new InsuranceRequest(card, "TEL-4", pa) })).Error.Code, "Insurance.PreApprovalUnusable");
Check("approval number required", await Throws(new RecordPreApprovalDecisionCommand(pa, new[] { new PreApprovalItemRequest(vitd, 10) }, null, null)), "DomainException: ");
Check("INS-04 approved", (await Send(new RecordPreApprovalDecisionCommand(pa, new[] { new PreApprovalItemRequest(vitd, 10) }, "PA-77", null))).Value, PreApprovalStatus.Approved);
var paSale = await Send(dSale with { Insurance = new InsuranceRequest(card, "TEL-4", pa), Payments = new[] { new PaymentRequest(PaymentMethod.Cash, 18) } });
Check("INS-04 approved item covered: 80% of 90", (db.InsuranceSales.Last().InsurerShare, db.InsuranceSales.Last().PatientShare), (72m, 18m));
Check("pre-approval used once", (db.PreApprovals.Single().UsedBySaleId, (await Send(dSale with { Insurance = new InsuranceRequest(card, "TEL-5", pa) })).Error.Code), ((long?)paSale.Value.Id, "Insurance.PreApprovalUnusable"));
await Send(insSale with { Insurance = new InsuranceRequest(card, "TEL-6"), PrescriptionId = null, Payments = new[] { new PaymentRequest(PaymentMethod.Cash, 132) } });
Check("annual limit 300: 232 used, only 68 left", (db.InsuranceSales.Last().InsurerShare, db.InsuranceSales.Last().PatientShare), (68m, 132m));
Check("insured sales are not returned at the counter", (await Send(new ReturnSaleCommand(a1Sale.Value.Id, new[] { new ReturnLineRequest(1, 1, true) }, RefundMethod.Cash, "x"))).Error.Code, "Insurance.NoCounterReturn");
// INS-07 claims, BR-INS-3
me.Become(ph);
Check("pharmacist cannot make claims", (await Send(new GenerateClaimBatchCommand(misr, 2026, 11))).Error.Type, ErrorType.Forbidden);
me.Become(owner);
Check("no claim for a future month", (await Send(new GenerateClaimBatchCommand(misr, 2026, 12))).Error.Code, "Claim.Month");
var batch = (await Send(new GenerateClaimBatchCommand(misr, 2026, 11))).Value;
Check("BR-INS-3 only the sale with a prescription image is claimed", (batch.SaleCount, batch.ClaimedTotal, batch.Excluded.Count), (1, 160m, 2));
Check("excluded sales say why", batch.Excluded[0].Reason, "No prescription image attached (BR-INS-3).");
Check("claimed sale linked to the batch", (a1Ins.Status, a1Ins.ClaimBatchId), (InsuranceSaleStatus.Claimed, (int?)batch.BatchId));
var file = (await Send(new ExportClaimBatchQuery(batch.BatchId))).Value;
var fileText = System.Text.Encoding.UTF8.GetString(file.Content, 3, file.Content.Length - 3);
Check("US-INS-2 claim file: BOM, Arabic header, member and amounts", (file.Content[0], fileText.Contains("رقم العضوية"), fileText.Contains("\"M-555\""), fileText.Contains("\"160.00\"")), ((byte)0xEF, true, true, true));
Check("claim file download audited", db.Audit.Last().Action, "ClaimBatchExported");
var pay = new RecordInsurerPaymentCommand(batch.BatchId, 100, "TRF-9", clock.Today, new[] { new ClaimSettlementLine(a1Sale.Value.Id, 100, 60, "Above contract price") });
Check("payment before submission refused", (await Send(pay)).Error.Code, "Claim.NotSubmitted");
Check("the refused payment changed nothing", a1Ins.Status, InsuranceSaleStatus.Claimed);
await Send(new SubmitClaimBatchCommand(batch.BatchId));
Check("paid lines must add up to the transfer", (await Send(pay with { Amount = 90 })).Error.Code, "Payment.Mismatch");
Check("a rejection needs a reason", await Throws(pay with { Lines = new[] { new ClaimSettlementLine(a1Sale.Value.Id, 100, 60, null) } }), "DomainException: ");
var settled = (await Send(pay)).Value;
Check("INS-08 partly paid, batch settled", (settled.Sales.Single().Status, settled.Status, settled.PaidTotal, settled.RejectedTotal), (InsuranceSaleStatus.PartiallyPaid, ClaimBatchStatus.Settled, 100m, 60m));
var report = (await Send(new GetInsuranceReportQuery(clock.Today.AddDays(-1), clock.Today))).Value;
Check("INS-09 rejection rate 60 / 160 = 37.5%", (report.Insurers.Single().RejectionRatePercent, report.TopRejectionReasons.Single().Reason), ((decimal?)37.5m, "Above contract price"));
Check("resubmission needs a note", (await Send(new ResubmitRejectedClaimsCommand(new[] { a1Sale.Value.Id }, " "))).Error.Code, "Resubmit.Note");
Check("INS-08 resubmitted", (await Send(new ResubmitRejectedClaimsCommand(new[] { a1Sale.Value.Id }, "Contract price corrected"))).Value, 1);
Check("resubmission keeps what was paid and claims the rest", (a1Ins.Status, a1Ins.ClaimAmount, a1Ins.PaidAmount, a1Ins.InsurerShare, a1Ins.ResubmissionCount), (InsuranceSaleStatus.Unclaimed, 60m, 100m, 160m, 1));
var batch2 = (await Send(new GenerateClaimBatchCommand(misr, 2026, 11))).Value;
Check("the rejected 60 joins the next batch", (batch2.SaleCount, batch2.ClaimedTotal), (1, 60m));
await Send(new SubmitClaimBatchCommand(batch2.BatchId));
Check("INS-09 ageing: 60 EGP within 30 days", (await Send(new GetInsuranceAgeingQuery())).Value.Single().Days0To30, 60m);
var settled2 = (await Send(new RecordInsurerPaymentCommand(batch2.BatchId, 60, "TRF-10", clock.Today, new[] { new ClaimSettlementLine(a1Sale.Value.Id, 60, 0, null) }))).Value;
Check("second answer: fully paid, 160 in total", (settled2.Sales.Single().Status, a1Ins.PaidAmount), (InsuranceSaleStatus.Paid, 160m));

// ==== BRD 8.11 customers and loyalty ====
var cashierTok = (await Send(new LoginCommand("c@x.com", "pass1234"))).Value;
me.Become(cashierTok);
var ali = (await Send(new CreateCustomerCommand("Ali Hassan", "+20 100 555 1234", Gender.Male, new DateOnly(1980, 3, 1), null, "Beni Suef", null,
    new[] { new ConsentRequest(ConsentType.DataProcessing, true, ConsentChannel.InPerson), new ConsentRequest(ConsentType.RefillReminders, true, ConsentChannel.InPerson) }))).Value;
Check("CRM-01 mobile stored in one format", db.Patients.Single(x => x.Id == ali).Mobile, "01005551234");
Check("CRM-01 one customer per mobile", (await Send(new CreateCustomerCommand("Other", "0100-555-1234"))).Error.Code, "Customer.MobileExists");
Check("a mobile must be Egyptian", await Throws(new CreateCustomerCommand("X", "12345")), "DomainException: An Egyptian mobile number has 11 digits and starts with 01.");
Check("US-CRM-1 found by mobile typed any way", (await Send(new FindCustomersQuery("+20 100 555"))).Value.Single().Id, ali);
Check("CRM-02 two consents recorded with channel", db.ConsentLog.Count(c => c.Patient == ali), 2);
Check("CRM-02 marketing asked separately", (await Send(new RecordConsentCommand(ali, ConsentType.Marketing, true, ConsentChannel.WhatsApp))).Value, true);
Check("the same decision twice changes nothing", (await Send(new RecordConsentCommand(ali, ConsentType.Marketing, true, ConsentChannel.Phone))).Value, false);
Check("BR-CRM-2 cashier cannot record a condition", (await Send(new AddChronicConditionCommand(ali, "diabetes", null))).Error.Type, ErrorType.Forbidden);
me.Become(ph);
await Send(new AddChronicConditionCommand(ali, "diabetes", "type 2"));
Check("pharmacist sees the conditions", (await Send(new GetCustomerQuery(ali))).Value.Health!.Conditions.Single().ConditionCode, "DIABETES");
me.Become(cashierTok);
Check("BR-CRM-2 cashier's profile has no health data", (await Send(new GetCustomerQuery(ali))).Value.Health is null, true);
// CRM-04 points
me.Become(cashierTok);
Check("cashier cannot set up loyalty", (await Send(new ConfigureLoyaltyCommand(true, 1, 1, 1, 0, 0.1m, 50, 12, null, null))).Error.Type, ErrorType.Forbidden);
me.Become(owner);
Check("an active programme needs a point value", await Throws(new ConfigureLoyaltyCommand(true, 1, 1, 1, 0, 0, 50, 12, null, null)), "DomainException: ");
await Send(new ConfigureLoyaltyCommand(true, 1, 1, 1, 0, 0.1m, 50, 12, new[] { new LoyaltyTier("Silver", 300, 1.5m) }, new[] { para }));
me.Become(ph);
var crmS1 = (await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(vitc, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 200) }, CustomerId: ali))).Value;
Check("CRM-04 200 EGP earns 200 points", (crmS1.Customer!.PointsEarned, crmS1.Customer.PointsBalance, db.Sales.Last().PatientId), (200, 200, (int?)ali));
await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(para, UnitType.Box, 1), new SaleLineRequest(vitd, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 185) }, CustomerId: ali));
Check("an excluded item earns nothing", db.PointsOf(ali), 300);
Check("300 points a year reach Silver", (await Send(new GetCustomerQuery(ali))).Value.Loyalty.Tier, "Silver");
var redeemSale = new CreateSaleCommand(B, new[] { new SaleLineRequest(vitc, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 190) }, CustomerId: ali, RedeemPoints: 100);
Check("points need a customer", (await Send(redeemSale with { CustomerId = null })).Error.Code, "Customer.Required");
Check("at least 50 points at a time", (await Send(redeemSale with { RedeemPoints = 30 })).Error.Code, "Loyalty.Minimum");
Check("no more points than the balance", (await Send(redeemSale with { RedeemPoints = 900 })).Error.Code, "Loyalty.Balance");
Check("points are not tendered by hand", (await Send(redeemSale with { RedeemPoints = 0, Payments = new[] { new PaymentRequest(PaymentMethod.LoyaltyPoints, 10), new PaymentRequest(PaymentMethod.Cash, 190) } })).Error.Code, "Loyalty.PointsTendered");
var crmS3 = (await Send(redeemSale)).Value;
Check("CRM-04 100 points pay 10 EGP", crmS3.Payments.Single(x => x.Method == PaymentMethod.LoyaltyPoints).Amount, 10m);
Check("Silver earns x1.5 on the 190 paid: 285", (crmS3.Customer!.PointsEarned, crmS3.Customer.PointsBalance), (285, 485));
Check("oldest points used first", db.Points.First(x => x.Entry.SaleId == crmS1.Id).Lot!.RemainingPoints, 100);
Check("a receipt paid with points is not refunded in cash", (await Send(new ReturnSaleCommand(crmS3.Id, new[] { new ReturnLineRequest(1, 1, true) }, RefundMethod.Cash, "x"))).Error.Code, "Return.UseAccount");
await Send(new ReturnSaleCommand(crmS1.Id, new[] { new ReturnLineRequest(1, 1, true) }, RefundMethod.Cash, "changed mind"));
Check("a return takes back the points it earned", db.PointsOf(ali), 285);
// CRM-06 credit account
var onAccount = new CreateSaleCommand(B, new[] { new SaleLineRequest(vitd, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.CustomerCredit, 100) }, CustomerId: ali);
Check("no account, no credit sale", (await Send(onAccount)).Error.Code, "Credit.NoAccount");
me.Become(cashierTok);
Check("cashier cannot set a credit limit", (await Send(new SetCreditLimitCommand(ali, 150))).Error.Type, ErrorType.Forbidden);
me.Become(owner); await Send(new SetCreditLimitCommand(ali, 150)); me.Become(ph);
var creditSale = (await Send(onAccount)).Value;
Check("CRM-06 sale on account", (creditSale.Customer!.OnAccount, creditSale.Customer.AccountBalance), (100m, 100m));
Check("credit limit 150: only 50 more", (await Send(onAccount)).Error.Code, "Credit.LimitExceeded");
var cashBefore = db.Cash.Count;
Check("CRM-06 payment collected, 40 left", (await Send(new CollectCreditPaymentCommand(ali, B, 60, PaymentMethod.Cash, null))).Value, 40m);
Check("cash payment goes into the shift as a pay-in", (db.Cash.Count - cashBefore, db.Cash.Last().t, db.Cash.Last().a), (1, CashMovementType.PayIn, 60m));
Check("no more than what is owed", await Throws(new CollectCreditPaymentCommand(ali, B, 50, PaymentMethod.Card, null)), "DomainException: ");
var statement = (await Send(new GetCreditStatementQuery(ali, clock.Today, clock.Today))).Value;
Check("CRM-06 statement with running balance", (statement.Lines.Count, statement.Lines[0].Balance, statement.ClosingBalance), (2, 100m, 40m));
await Send(new ReturnSaleCommand(creditSale.Id, new[] { new ReturnLineRequest(1, 1, true) }, RefundMethod.StoreCredit, "not needed"));
Check("refund of an account sale goes to the account", db.Credit.Where(c => c.Patient == ali).Sum(c => c.Entry.Amount), -60m);
Check("store credit needs a customer", (await Send(new ReturnSaleCommand(db.Sales.First(x => x.PatientId == null && x.Payments.All(p => p.Method == PaymentMethod.Cash)).Id, new[] { new ReturnLineRequest(1, 1, true) }, RefundMethod.StoreCredit, "x"))).Error.Code, "Return.NoCustomer");
// CRM-05 refill reminders, AC-CRM-1
Check("AC-CRM-1 30 days from 1 March: reminded on 26 March", RefillReminder.Schedule(1, 1, 1, 1, null, new DateOnly(2027, 3, 1), 30, 5).DueOn, new DateOnly(2027, 3, 26));
Check("days of supply from the dose: 30 tablets, 1 a day", RefillReminder.DaysOfSupplyFor(30, 1, 1), (int?)30);
var rxAli = (await Send(new CreatePrescriptionCommand(B, ali, doc, "RX-CRM", clock.Today, null, new[] { new PrescriptionLineRequest(vitc, UnitType.Box, 3, 0, 1, 1, 30, null) }))).Value.Id;
await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(vitc, UnitType.Box, 3) }, new[] { new PaymentRequest(PaymentMethod.Cash, 600) }, PrescriptionId: rxAli));
var rem = db.Reminders.Single(r => r.PatientId == ali);
Check("earlier prescription sales got reminders too (8.6 patients)", db.Reminders.Count(r => r.PatientId != ali) > 0, true);
Check("CRM-05 reminder from the prescription's dose", (rem.PatientId, rem.DaysOfSupply, rem.RunsOutOn, rem.DueOn), (ali, 30, clock.Today.AddDays(30), clock.Today.AddDays(25)));
Check("prescription sale linked to its patient", db.Sales.Last().PatientId, (int?)ali);
var sara = (await Send(new CreateCustomerCommand("Sara", "01112223344"))).Value;
me.Become(cashierTok); Check("BR-CRM-2 cashier cannot schedule reminders (health data)", (await Send(new ScheduleRefillReminderCommand(sara, vitd, B, 10))).Error.Type, ErrorType.Forbidden); me.Become(ph);
await Send(new ScheduleRefillReminderCommand(sara, vitd, B, 5));
await Send(new ScheduleRefillReminderCommand(ali, vitc, B, 30));
Check("a new supply replaces the waiting reminder", (rem.Status, db.Reminders.Count(r => r.PatientId == ali && r.Status == RefillReminderStatus.Scheduled)), (RefillReminderStatus.Cancelled, 1));
var keepClock = clock.UtcNow;
clock.UtcNow = new DateTime(clock.Today.AddDays(25).Year, clock.Today.AddDays(25).Month, clock.Today.AddDays(25).Day, 8, 0, 0, DateTimeKind.Utc);
Check("due reminders become messages", (await Send(new QueueDueRefillRemindersCommand())).Value, 1);
Check("no consent: skipped with the reason", db.Reminders.Single(r => r.PatientId == sara).Note, "No consent to refill reminders.");
Check("the message names the medicine and the reorder link", (db.Messages.Single().Body.Contains("Vitamin C"), db.Messages.Single().Body.Contains("/reorder/")), (true, true));
Check("no provider yet: the message waits 30 minutes, no attempt used", ((await Send(new SendQueuedMessagesCommand())).Value, db.Messages.Single().Status,
    db.Messages.Single().NextAttemptAtUtc, db.Messages.Single().Attempts), (0, MessageStatus.Queued, (DateTime?)clock.UtcNow.AddMinutes(30), 0));
db.MessageOutcome = MessageOutcome.Sent;
clock.UtcNow = clock.UtcNow.AddHours(13);
Check("no messages after 9 pm Cairo", (await Send(new SendQueuedMessagesCommand())).Value, 0);
clock.UtcNow = clock.UtcNow.AddHours(-13).AddMinutes(31);
Check("sent within hours", ((await Send(new SendQueuedMessagesCommand())).Value, db.Messages.Single().Status), (1, MessageStatus.Sent));
clock.UtcNow = keepClock;
// CRM-07 campaigns, BR-CRM-1
me.Become(owner);
Check("segment: diabetic customers", (await Send(new PreviewSegmentQuery(new SegmentCriteria("diabetes")))).Value, new SegmentPreviewDto(1, 1, 1));
var everyone = (await Send(new PreviewSegmentQuery(new SegmentCriteria()))).Value;
Check("BR-CRM-1 only consenting customers are messaged", (everyone.Matched > 1, everyone.WillReceive), (true, 1));
Check("segment: inactive 60 days (Ali bought today)", (await Send(new PreviewSegmentQuery(new SegmentCriteria(InactiveDays: 60)))).Value.Matched, 0);
var camp = (await Send(new CreateCampaignCommand("Winter", MessageChannel.Sms, "{name}، خصم 10% على الفيتامينات", new SegmentCriteria()))).Value;
Check("campaign queued for 1 of the matched", (await Send(new SendCampaignCommand(camp))).Value, 1);
Check("{name} filled in", db.Messages.Last().Body.StartsWith("Ali Hassan"), true);
Check("a campaign is sent once", await Throws(new SendCampaignCommand(camp)), "DomainException: This campaign was already sent.");
// CRM-08 privacy
me.Become(cashierTok);
Check("cashier cannot export customer data", (await Send(new ExportCustomerDataQuery(ali))).Error.Type, ErrorType.Forbidden);
me.Become(owner);
var dataFile = (await Send(new ExportCustomerDataQuery(ali))).Value;
var dataText = System.Text.Encoding.UTF8.GetString(dataFile.Content);
Check("CRM-08 export: profile, conditions, purchases, points", (dataText.Contains("Ali Hassan"), dataText.Contains("DIABETES"), dataText.Contains("Vitamin C"), dataText.Contains("\"points\"")), (true, true, true, true));
Check("export audited", db.Audit.Last().Action, "CustomerDataExported");
Check("not anonymised with money on the account", (await Send(new AnonymiseCustomerCommand(ali, "Request by phone 2 Dec"))).Error.Code, "Privacy.OpenBalance");
Check("not anonymised while an insurer owes", (await Send(new AnonymiseCustomerCommand(pat, "x"))).Error.Code, "Privacy.OpenClaims");
await Send(new AdjustCreditCommand(ali, 60, "Refunded the store credit in cash"));
var aliSales = db.Sales.Count(x => x.PatientId == ali);
await Send(new AnonymiseCustomerCommand(ali, "Request by phone 2 Dec"));
var gone = db.Patients.Single(x => x.Id == ali);
Check("BR-CRM-3 personal and health fields removed", (gone.FullName, gone.Mobile, gone.NationalId, gone.Conditions.Count, gone.HasConsent(ConsentType.Marketing)), ($"Anonymised customer {ali}", (string?)null, (string?)null, 0, false));
Check("BR-CRM-3 sales history kept", db.Sales.Count(x => x.PatientId == ali), aliSales);
Check("points forfeited, reminders stopped", (db.PointsOf(ali), db.Reminders.Any(r => r.PatientId == ali && r.Status == RefillReminderStatus.Scheduled)), (0, false));
Check("no longer found at the counter", (await Send(new FindCustomersQuery("0100555"))).Value.Count, 0);
me.Become(ph);
Check("an anonymised customer cannot be chosen", (await Send(new CreateSaleCommand(B, new[] { new SaleLineRequest(vitd, UnitType.Box, 1) }, new[] { new PaymentRequest(PaymentMethod.Cash, 100) }, CustomerId: ali))).Error.Code, "Customer.Anonymised");
me.Become(owner);

// ==== BRD 8.12 online orders and delivery ====
me.Become(owner);
var tid = owner.TenantId;
await Send(new DisableUserCommand(clerk.Value));   // frees a trial seat for the driver
var drvR = await Send(new CreateUserCommand("Driver Sayed", "01099998888", "d@x.com", "pass1234", "2222", "DRIVER", new[] { B }, false, null, null));
Check("driver user created (role DRIVER)", drvR.IsSuccess, true);
var driverTok = (await Send(new LoginCommand("d@x.com", "pass1234"))).Value;
await Send(new ReceiveGoodsCommand(B, sup, null, "INV-O", new[] { In(vitc, "VC2", 10), In(amox, "AO1", 10) }));
me.Become(cashierTok);
Check("cashier cannot set delivery zones", (await Send(new SaveDeliveryZoneCommand(null, B, "Z", new[] { "x" }, 1, 0, 30))).Error.Type, ErrorType.Forbidden);
me.Become(owner);
Check("ONL-06 a zone needs an area", await Throws(new SaveDeliveryZoneCommand(null, B, "Empty", new string[0], 10, 0, 30)), "DomainException: A zone needs at least one area.");
await Send(new SaveDeliveryZoneCommand(null, B, "East", new[] { "Nasr City", "Heliopolis" }, 20, 100, 45));
me.IsAuthenticated = false;
var catalogue = (await Send(new GetCatalogueQuery(tid, null, B))).Value;
Check("ONL-11 the public catalogue hides prescription items", (catalogue.Any(x => x.ItemId == vitc), catalogue.Any(x => x.ItemId == amox)), (true, false));
Check("ONL-06 fee for an area typed loosely", (await Send(new GetDeliveryOptionsQuery(tid, "  nasr   CITY "))).Value.Single().Fee, 20m);
var webOrder = new PlaceOnlineOrderCommand(tid, OrderChannel.Web, "01005556666", "Hoda", Fulfilment.Delivery, null, "Heliopolis", "12 Merghany St",
    OrderPaymentMethod.CashOnDelivery, new[] { new OrderLineRequest(vitc, UnitType.Box, 1) }, null, null);
Check("ONL-11 prescription items cannot be ordered from the catalogue", (await Send(webOrder with { Lines = new[] { new OrderLineRequest(amox, UnitType.Box, 1) } })).Error.Code, "Order.RxItem");
Check("ONL-05 an area nobody delivers to", (await Send(webOrder with { Area = "Giza" })).Error.Code, "Order.NoDelivery");
Check("ONL-06 minimum order for the zone (one tablet, 20 EGP)", (await Send(webOrder with { Lines = new[] { new OrderLineRequest(vitc, UnitType.Unit, 1) } })).Error.Code, "Order.Minimum");
var placed = (await Send(webOrder)).Value;
Check("ONL-01 / ONL-05 order routed to the covering branch with its fee", (placed.Status, placed.BranchId, placed.ItemsTotal, placed.DeliveryFee), (OrderStatus.New, (int?)B, 200m, 20m));
var hoda = db.OnlineOrders.Single(o => o.Id == placed.OrderId).PatientId;
Check("a new customer is created from the mobile; the address is kept", (db.Patients.Single(x => x.Id == hoda).FullName, db.Addresses.Any(a => a.Patient == hoda)), ("Hoda", true));
Check("ONL-09 the customer gets the tracking link", (db.Messages.Last().Purpose, db.Messages.Last().Body.Contains(placed.TrackingToken)), (MessagePurpose.OrderUpdate, true));
Check("US-ONL-2 tracking without login", ((await Send(new TrackOrderQuery(placed.TrackingToken))).Value.Status, (await Send(new TrackOrderQuery(placed.TrackingToken))).Value.Total), (OrderStatus.New, 220m));
Check("a wrong token finds nothing", (await Send(new TrackOrderQuery("0123456789abcdef0123456789abcdef"))).Error.Type, ErrorType.NotFound);
me.Become(cashierTok);
var vitcBefore = db.StockOf(vitc, B);
await Send(new ConfirmOnlineOrderCommand(placed.OrderId));
Check("BR-ONL-3 stock reserved when confirmed", vitcBefore - db.StockOf(vitc, B), 10);
var inboxRow = (await Send(new GetOrderInboxQuery(B))).Value.Single(x => x.Order.Id == placed.OrderId);
Check("ONL-04 inbox with SLA timer", (inboxRow.Order.Status, inboxRow.SlaMinutes, inboxRow.IsLate), (OrderStatus.Confirmed, (int?)10, false));
clock.UtcNow = clock.UtcNow.AddMinutes(20);
Check("ONL-04 late after 10 minutes without starting", (await Send(new GetOrderInboxQuery(B))).Value.Single(x => x.Order.Id == placed.OrderId).IsLate, true);
clock.UtcNow = clock.UtcNow.AddMinutes(-20);
Check("ready before preparing is refused", await Throws(new AdvanceOnlineOrderCommand(placed.OrderId, OrderStep.MarkReady)), "DomainException: ");
await Send(new AdvanceOnlineOrderCommand(placed.OrderId, OrderStep.StartPreparing));
await Send(new AdvanceOnlineOrderCommand(placed.OrderId, OrderStep.MarkReady));
var driverUser = db.Users.Single(u => u.Email == "d@x.com").Id;
Check("a driver must start a run first", (await Send(new DispatchOnlineOrderCommand(placed.OrderId, driverUser))).Error.Code, "Driver.NotOnRun");
me.Become(driverTok);
Check("the driver cannot see the inbox", (await Send(new GetOrderInboxQuery(B))).Error.Type, ErrorType.Forbidden);
var run = (await Send(new StartDeliveryRunCommand(B, 100))).Value;
me.Become(cashierTok);
await Send(new DispatchOnlineOrderCommand(placed.OrderId, driverUser));
Check("ONL-09 out for delivery message with the amount", db.Messages.Last().Body.Contains("220.00"), true);
me.Become(driverTok);
var myList = (await Send(new GetMyDeliveriesQuery())).Value.Single();
Check("US-ONL-4 the driver's list: cash to collect, map and call links", (myList.AmountToCollect, myList.MapLink.Contains("Merghany"), myList.CallLink), (220m, true, "tel:01005556666"));
Check("the run cannot end with orders out", (await Send(new EndDeliveryRunCommand(run, 0, null, null))).Error.Code, "Run.OrdersOut");
Check("cash on delivery collected in full", (await Send(new MarkDeliveredCommand(placed.OrderId, 200))).Error.Code, "Delivery.Cash");
var deliveredSale = (await Send(new MarkDeliveredCommand(placed.OrderId, 220, new UploadedImage("image/png", png)))).Value;
var webSale = db.Sales.Single(x => x.Id == deliveredSale);
Check("ONL-07 delivered: receipt on the driver's run, for the customer", (webSale.ShiftId, webSale.PatientId, webSale.Total, webSale.Payments.Single().Method), (run, (int?)hoda, 200m, PaymentMethod.Cash));
Check("the receipt takes the reserved stock: none moved twice", vitcBefore - db.StockOf(vitc, B), 10);
Check("proof photo kept; customer told", (db.OnlineOrders.Single(o => o.Id == placed.OrderId).ProofImageKey is not null, db.Messages.Last().Body.Contains("تم توصيل")), (true, true));
var runReport = (await Send(new GetDeliveryRunQuery(run))).Value;
Check("ONL-08 run: 100 float + 200 items + 20 fee", (runReport.Delivered, runReport.CashFromOrders, runReport.ExpectedCash), (1, 220m, 320m));
var ended = (await Send(new EndDeliveryRunCommand(run, 320, null, null))).Value;
Check("ONL-08 run closed with no variance", (ended.IsOpen, ended.Variance), (false, (decimal?)0m));
me.IsAuthenticated = false;
await Send(new RateOrderCommand(placed.TrackingToken, 5, "سريع"));
Check("ONL-10 rated once", (db.OnlineOrders.Single(o => o.Id == placed.OrderId).Rating, await Throws(new RateOrderCommand(placed.TrackingToken, 4, null))), ((int?)5, "DomainException: This order was already rated."));
// US-ONL-1 / AC-ONL-1: prescription on WhatsApp, pharmacist quote, payment link
var w1 = (await Send(new ReceiveWhatsAppMessageCommand(tid, "+20 100 123 4567", null, "عايز الروشتة دي", new UploadedImage("image/png", png)))).Value;
Check("ONL-03 WhatsApp message opens an order for the known customer", (db.OnlineOrders.Single(o => o.Id == w1).PatientId, db.OnlineOrders.Single(o => o.Id == w1).BranchId), (pat, (int?)null));
Check("a second message joins the same order", (await Send(new ReceiveWhatsAppMessageCommand(tid, "01001234567", null, "ومعاها فيتامين", null))).Value, w1);
me.Become(cashierTok);
Check("unassigned WhatsApp orders show in the inbox", (await Send(new GetOrderInboxQuery(B))).Value.Any(x => x.Order.Id == w1), true);
Check("pricing needs a branch", (await Send(new QuoteOnlineOrderCommand(w1, new[] { new OrderLineRequest(amox, UnitType.Box, 1) }))).Error.Code, "Order.Unassigned");
await Send(new AssignOnlineOrderCommand(w1, B, Fulfilment.Delivery, "Nasr City", "5 Abbas St"));
Check("BR-ONL-1 a cashier cannot price prescription items", await Throws(new QuoteOnlineOrderCommand(w1, new[] { new OrderLineRequest(amox, UnitType.Box, 1) })), "DomainException: Prescription items are priced by a pharmacist (BR-ONL-1).");
db.PaymentConfigured = true;
me.Become(ph);
var quoteTotal = (await Send(new QuoteOnlineOrderCommand(w1, new[] { new OrderLineRequest(amox, UnitType.Box, 1) }, OrderPaymentMethod.Online))).Value;
Check("ONL-03 quote with a payment link sent on WhatsApp", (quoteTotal, db.Messages.Last().Body.Contains($"https://pay.test/{w1}")), (140m, true));
Check("an online order is not sent out before it is paid", db.OnlineOrders.Single(o => o.Id == w1).PaymentStatus, OrderPaymentStatus.Unpaid);
me.IsAuthenticated = false;
var amoxBefore = db.StockOf(amox, B);
Check("the paid amount must match the quote", (await Send(new RecordOnlinePaymentCommand(tid, w1, "PMB-1", 100))).Error.Code, "Payment.Amount");
Check("AC-ONL-1 paid -> preparing", (await Send(new RecordOnlinePaymentCommand(tid, w1, "PMB-1", 140))).Value, OrderStatus.Preparing);
Check("AC-ONL-1 stock reserved and confirmation sent", (amoxBefore - db.StockOf(amox, B), db.Messages.Last().Body.Contains("تم تأكيد")), (16, true));
Check("the provider calling twice changes nothing", (await Send(new RecordOnlinePaymentCommand(tid, w1, "PMB-1", 140))).Value, OrderStatus.Preparing);
me.Become(cashierTok);
db.RefundOutcome = RefundOutcome.NotConfigured;
Check("BR-ONL-2 cancelled after payment: refund waiting", (await Send(new CancelOnlineOrderCommand(w1, "Out of the brand the doctor wrote"))).Value, OrderPaymentStatus.RefundPending);
Check("BR-ONL-3 reservation released on cancel", db.StockOf(amox, B), amoxBefore);
Check("cashier cannot record a refund", (await Send(new RecordOrderRefundCommand(w1, "TRX-9"))).Error.Type, ErrorType.Forbidden);
me.Become(owner);
await Send(new RecordOrderRefundCommand(w1, "TRX-9"));
Check("BR-ONL-2 refund recorded", db.OnlineOrders.Single(o => o.Id == w1).PaymentStatus, OrderPaymentStatus.Refunded);
// pickup at the branch
me.IsAuthenticated = false;
var pickup = (await Send(webOrder with { Fulfilment = Fulfilment.Pickup, BranchId = B, Area = null, Address = null })).Value;
Check("pickup has no delivery fee", pickup.DeliveryFee, 0m);
me.Become(ph);
await Send(new ConfirmOnlineOrderCommand(pickup.OrderId));
await Send(new AdvanceOnlineOrderCommand(pickup.OrderId, OrderStep.StartPreparing));
await Send(new AdvanceOnlineOrderCommand(pickup.OrderId, OrderStep.MarkReady));
Check("ONL-09 ready for pickup message", db.Messages.Last().Body.Contains("جاهز للاستلام"), true);
var pickupSale = (await Send(new CompletePickupCommand(pickup.OrderId, new[] { new PaymentRequest(PaymentMethod.Cash, 200) }))).Value;
Check("pickup: receipt at the counter, order delivered", (db.Sales.Single(x => x.Id == pickupSale).ShiftId == db.Shifts.First(x => x.CashierId == db.Users.Single(u => u.Email == "p@x.com").Id && x.IsOpen).Id, db.OnlineOrders.Single(o => o.Id == pickup.OrderId).Status), (true, OrderStatus.Delivered));
me.Become(owner);


// ---- Hospital inpatient pharmacy (BRD 8.13)
var hsSaved = clock.UtcNow; var t0 = new DateTime(clock.UtcNow.Year, clock.UtcNow.Month, clock.UtcNow.Day, 6, 0, 0, DateTimeKind.Utc); clock.UtcNow = t0;
me.Become(owner);
Check("BR-SUB-2 a hospital pharmacy counts against the trial's branches", (await Send(new AddBranchCommand("Hosp", "", BranchType.Hospital, ""))).Error.Code, "Plan.LimitReached");
var hospital = Branch.Create(owner.TenantId, "Nile Hospital pharmacy", "", BranchType.Hospital, ""); await db.AddBranchAsync(hospital, ct); var H = hospital.Id;   // an Enterprise customer
Check("HSP-01 wards belong to hospital branches only", (await Send(new CreateWardCommand(B, "M1", "Medical", null))).Error.Code, "Hospital.NotHospital");
var ward = (await Send(new CreateWardCommand(H, "med1", "Medical 1", new[] { new BedRequest("101", "101-A"), new BedRequest("101", "101-B") }))).Value;
Check("HSP-01 ward saved with its beds", (db.Wards.Single(w => w.Id == ward).Code, db.Wards.Single(w => w.Id == ward).Beds.Count), ("MED1", 2));
Check("a bed code is unique in its ward", await Throws(new AddBedsCommand(ward, new[] { new BedRequest("102", "101-a") })), "DomainException: Bed 101-a already exists in ward MED1.");
Check("beds added", (await Send(new AddBedsCommand(ward, new[] { new BedRequest("102", "102-A") }))).Value, 3);
var hBeds = db.Wards.Single(w => w.Id == ward).Beds; int bedA = hBeds[0].Id, bedB = hBeds[1].Id, bedC = hBeds[2].Id;
var adm = (await Send(new AdmitPatientCommand(H, pat, null, "MRN-1001", ward, bedA, PayerType.SelfPay, ExternalId: "V-77"))).Value;
Check("HSP-01 (HL7 A01) patient admitted", db.Admissions.Single(a => a.Id == adm).Status, AdmissionStatus.Admitted);
Check("one patient per bed", (await Send(new AdmitPatientCommand(H, walkIn, null, "MRN-1009", ward, bedA, PayerType.SelfPay))).Error.Code, "Bed.Taken");
Check("one admission per HIS visit", (await Send(new AdmitPatientCommand(H, walkIn, null, "MRN-1009", ward, bedB, PayerType.SelfPay, ExternalId: "V-77"))).Error.Code, "Admission.Exists");
Check("one stay per patient at a time", (await Send(new AdmitPatientCommand(H, pat, null, "MRN-1001", ward, bedC, PayerType.SelfPay))).Error.Code, "Admission.PatientAdmitted");
Check("an insured stay needs the card", await Throws(new AdmitPatientCommand(H, walkIn, null, "MRN-1009", ward, bedB, PayerType.Insurance)), "DomainException: An insured admission needs the insurance card.");
var adm2 = (await Send(new AdmitPatientCommand(H, null, new NewPatientRequest("Karim Adel", null, "01229998887", null), "MRN-1002", ward, bedB, PayerType.HisAccount, PayerReference: "HIS-ACC-5"))).Value;
Check("a new patient is registered at admission", db.Patients.Any(p => p.FullName == "Karim Adel" && p.Id == db.Admissions.Single(a => a.Id == adm2).PatientId), true);
me.Become(ph); me.Branches.Add(H);
await Send(new ReceiveGoodsCommand(H, sup, null, "HINV-1", new[] { In(para, "HP1", 2), In(amoxD, "HA1", 2) }));
var paraH = db.StockOf(para, H);
Check("controlled medicines are not sent to wards in this version", (await Send(new CreateMedicationOrderCommand(adm, tram, 1, MedicationRoute.Oral, 8, PrescriberId: doc))).Error.Code, "Hospital.Controlled");
Check("STAT has no frequency", await Throws(new CreateMedicationOrderCommand(adm, para, 1, MedicationRoute.Oral, 8, IsStat: true, PrescriberId: doc)), "DomainException: A STAT order has no frequency.");
var paraOrder = (await Send(new CreateMedicationOrderCommand(adm, para, 1, MedicationRoute.Oral, 8, PrescriberId: doc))).Value;
var amoxOrder = (await Send(new CreateMedicationOrderCommand(adm, amoxD, 1, MedicationRoute.Oral, 8, PrescriberName: "Dr Sami"))).Value;
var dupOrder = (await Send(new CreateMedicationOrderCommand(adm, para, 2, MedicationRoute.Oral, 6, PrescriberId: doc))).Value;
Check("BR-HSP-1 nothing goes to the ward before verification", (await Send(new GetCartQuery(ward, t0))).Value.DoseCount, 0);
var queue = (await Send(new GetVerificationQueueQuery(H))).Value;
Check("HSP-03 the queue holds the 3 orders", queue.Count, 3);
Check("HSP-03 allergy alert: penicillin-allergic patient, amoxicillin ordered", queue.Single(q => q.Order.Id == amoxOrder).Alerts.Any(a => a.Type == AlertType.Allergy), true);
Check("HSP-03 duplicate-order alert: paracetamol ordered twice", queue.Single(q => q.Order.Id == dupOrder).Alerts.Any(a => a.Type == AlertType.DuplicateOrder), true);
Check("rejecting needs a reason", await Throws(new RejectMedicationOrderCommand(dupOrder, " ")), "DomainException: Say why the order is rejected.");
await Send(new RejectMedicationOrderCommand(dupOrder, "Duplicate of order " + paraOrder));
Check("once the twin is rejected the order verifies cleanly", (await Send(new VerifyMedicationOrderCommand(paraOrder))).IsSuccess, true);
Check("BR-RX-2 a major alert needs the pharmacist's reason", (await Send(new VerifyMedicationOrderCommand(amoxOrder))).Error.Code, "Clinical.OverrideRequired");
var amoxAlert = queue.Single(q => q.Order.Id == amoxOrder).Alerts.First(a => a.Type == AlertType.Allergy).Code;
await Send(new VerifyMedicationOrderCommand(amoxOrder, new[] { new AlertOverride(amoxAlert, "Tolerated amoxicillin in 2025 admission; rash was with another drug") }));
Check("the override is kept on the order", db.MedOrders.Single(o => o.Id == amoxOrder).Overrides.Single().Reason.StartsWith("Tolerated"), true);
me.Become(cashierTok);
Check("a cashier cannot verify ward orders", (await Send(new GetVerificationQueueQuery(H))).Error.Type, ErrorType.Forbidden);
me.Become(ph); me.Branches.Add(H);
var cart = (await Send(new GetCartQuery(ward, t0))).Value;
var monaCart = cart.Patients.Single(p => p.AdmissionId == adm);
Check("AC-HSP-1 every 8 hours -> 3 doses in the 24-hour cart, labelled for the patient", (monaCart.Doses.Count(l => l.OrderId == paraOrder), monaCart.PatientName, monaCart.Doses[0].Mrn, monaCart.Doses[0].BedCode),
    (3, "Mona", "MRN-1001", "101-A"));
Check("AC-HSP-1 dose times 06:00, 14:00, 22:00", string.Join(",", monaCart.Doses.Where(l => l.OrderId == paraOrder).Select(l => l.ScheduledAtUtc.ToString("HH:mm"))), "06:00,14:00,22:00");
Check("pick list: units per item", cart.Items.Single(i => i.ItemId == para).Units, 3);
var sent = (await Send(new IssueCartCommand(ward, t0))).Value;
Check("HSP-04 cart sent: 6 doses, charged at the unit price", (sent.DosesIssued, sent.ChargedTotal), (6, 3 * 3m + 3 * 7.5m));
Check("HSP-04 stock leaves the hospital pharmacy (FEFO, ward issue)", (paraH - db.StockOf(para, H), db.Moves.Count(m => m.Type == MovementType.WardIssue)), (3, 6));
Check("issued doses leave the next cart list", (await Send(new GetCartQuery(ward, t0))).Value.DoseCount, 0);
Check("the same cart cannot be sent twice", (await Send(new IssueCartCommand(ward, t0))).Error.Code, "Cart.Empty");
var paraDoses = db.Doses.Where(d => d.OrderId == paraOrder).OrderBy(d => d.ScheduledAtUtc).ToList();
clock.UtcNow = t0.AddMinutes(10);
await Send(new RecordAdministrationCommand(paraDoses[0].Id, DoseStatus.Given));
Check("US-HSP-2 held needs a reason", await Throws(new RecordAdministrationCommand(paraDoses[1].Id, DoseStatus.Held)), "DomainException: Say why the dose was held or refused.");
await Send(new RecordAdministrationCommand(paraDoses[1].Id, DoseStatus.Held, "Nil by mouth for endoscopy"));
var mar = (await Send(new GetMarQuery(ward, t0, t0.AddHours(24)))).Value;
Check("HSP-06 MAR: given by the nurse, held with the reason", (mar.Single(m => m.DoseId == paraDoses[0].Id).NurseName, mar.Single(m => m.DoseId == paraDoses[1].Id).Reason, mar.Count), ("Pharm", "Nil by mouth for endoscopy", 6));
Check("a given dose cannot come back", await Throws(new ReturnDosesCommand(new[] { paraDoses[0].Id })), "DomainException: A dose that was given cannot be returned.");
var beforeReturn = db.StockOf(para, H);
Check("HSP-07 two unused doses back on the shelf and credited", ((await Send(new ReturnDosesCommand(new[] { paraDoses[1].Id, paraDoses[2].Id }))).Value, db.StockOf(para, H) - beforeReturn), (6m, 2));
// STAT and PRN (BR-HSP-1)
var stat = (await Send(new CreateMedicationOrderCommand(adm2, para, 2, MedicationRoute.Oral, null, IsStat: true, PrescriberId: doc))).Value;
Check("BR-HSP-1 a STAT dose leaves before verification", (await Send(new IssueSingleDoseCommand(stat, SingleDoseKind.Stat))).IsSuccess, true);
Check("a STAT order is a single dose", (await Send(new IssueSingleDoseCommand(stat, SingleDoseKind.Stat))).Error.Code, "Dose.StatGiven");
var prn = (await Send(new CreateMedicationOrderCommand(adm2, para, 1, MedicationRoute.Oral, 6, IsPrn: true, PrescriberId: doc, Instructions: "For fever above 38.5"))).Value;
Check("a PRN dose needs a verified order", await Throws(new IssueSingleDoseCommand(prn, SingleDoseKind.Prn)), "DomainException: The pharmacist has not verified this order (BR-HSP-1).");
clock.UtcNow = t0.AddMinutes(75);
var q2 = (await Send(new GetVerificationQueueQuery(H))).Value;
Check("BR-HSP-1 an unverified STAT is flagged overdue after 60 minutes and comes first", (q2[0].Order.Id, q2[0].IsOverdue, q2[0].DosesAlreadyIssued), (stat, true, 1));
await Send(new VerifyMedicationOrderCommand(stat));
var prnAlert = q2.Single(q => q.Order.Id == prn).Alerts.Single(a => a.Type == AlertType.DuplicateOrder).Code;
await Send(new VerifyMedicationOrderCommand(prn, new[] { new AlertOverride(prnAlert, "STAT given once; PRN for later fever") }));
Check("a PRN dose of a verified order", (await Send(new IssueSingleDoseCommand(prn, SingleDoseKind.Prn))).IsSuccess, true);
Check("PRN and STAT orders are not in the scheduled cart", (await Send(new GetCartQuery(ward, t0.AddHours(24)))).Value.Patients.Any(p => p.AdmissionId == adm2), false);
// discharge (HL7 A03, HSP-09) and the bill (HSP-08, BR-HSP-2)
var home = (await Send(new CreateMedicationOrderCommand(adm, para, 1, MedicationRoute.Oral, 8, IsDischargeMedication: true, PrescriberId: doc, Instructions: "After meals"))).Value;
Check("continuing a ward medicine at home is not a duplicate", (await Send(new VerifyMedicationOrderCommand(home))).IsSuccess, true);
me.Become(owner);
var bill = (await Send(new GetAdmissionBillQuery(adm))).Value;
var paraLine = bill.Lines.Single(l => l.ItemId == para);
Check("BR-HSP-2 bill = doses issued minus doses returned", (paraLine.DosesIssued, paraLine.DosesReturned, paraLine.UnitsCharged, bill.Total), (3, 2, 1, 3m + 3 * 7.5m));
Check("the bill shows doses still on the ward", bill.DosesStillOnWard, 3);
var billCsv = (await Send(new ExportAdmissionBillQuery(adm))).Value;
Check("HSP-08 bill exported for the HIS with MRN and visit number", System.Text.Encoding.UTF8.GetString(billCsv.Content).Contains("\"MRN-1001\",\"V-77\",\"Mona\""), true);
await Send(new DischargePatientCommand(adm));
Check("HL7 A03 discharge stops ward orders and keeps the discharge medicine", (db.MedOrders.Single(o => o.Id == paraOrder).Status, db.MedOrders.Single(o => o.Id == home).Status), (MedicationOrderStatus.Stopped, MedicationOrderStatus.Verified));
var summary = (await Send(new GetDischargeSummaryQuery(adm))).Value;
Check("HSP-09 discharge print in Arabic with the allergy", (summary.Medications.Single().DoseAr, summary.Allergies.Single()), ("1 وحدة بالفم كل 8 ساعات", "PENICILLINS"));
Check("the bed is free after discharge", (await Send(new GetWardBoardQuery(ward))).Value.Single(b => b.BedId == bedA).AdmissionId, null);
Check("no new orders after discharge", await Throws(new CreateMedicationOrderCommand(adm, para, 1, MedicationRoute.Oral, 8, PrescriberId: doc)), "DomainException: The patient has been discharged.");
clock.UtcNow = hsSaved;

// ---- Reports (BRD 8.14)
var rpSaved = clock.UtcNow;
me.Become(owner);
var lib = (await Send(new GetReportLibraryQuery())).Value;
Check("REP-03..06 the owner's library: 13 reports here, the rest linked to their modules", (lib.Count(r => r.Link is null), lib.Count(r => r.Link is not null)), (13, 7));
var soldWithCost = db.Sales.Last(x => x.Lines.Any(l => l.Allocations.Count > 0)).Lines.First(l => l.Allocations.Count > 0).Allocations[0];
Check("BR-REP-2 the batch cost is kept on the receipt at the time of sale", soldWithCost.UnitCost > 0 && soldWithCost.UnitCost == db.Batches.First(x => x.Id == soldWithCost.BatchId).UnitCost, true);
var rpFrom = clock.Today.AddDays(-300);
var salesRep = (await Send(new RunReportQuery("sales", From: rpFrom))).Value;
var paraLines = db.Sales.Where(x => x.TenantId == owner.TenantId && x.SoldAtUtc >= RxSuite.Domain.Common.CairoTime.StartOfDayUtc(rpFrom) && x.SoldAtUtc < RxSuite.Domain.Common.CairoTime.StartOfDayUtc(clock.Today.AddDays(1)))
    .SelectMany(x => x.Lines).Where(l => l.ItemId == para).ToList();
var paraRow = salesRep.Rows.Single(r => (string?)r[0] == "Paracetamol 500");
Check("REP-03 sales by item: profit = sales without VAT - cost of the batches sold (BR-REP-2)", paraRow[8],
    paraLines.Sum(l => l.LineTotal - l.VatAmount) - paraLines.Sum(l => Math.Round(l.Allocations.Sum(a => a.Quantity * a.UnitCost), 2)));
Check("REP-03 columns and the totals row (receipts are not summed)", (salesRep.Columns.Count, salesRep.Totals![1], (decimal)salesRep.Totals[3]!), (10, (object?)null, salesRep.Rows.Sum(r => (decimal)r[3]!)));
Check("default grouping is by item, period to today", (db.ReportCalls.Last().GroupBy, db.ReportCalls.Last().ToDate), ("item", (DateOnly?)clock.Today));
Check("group by must be one of the report's options", (await Send(new RunReportQuery("sales", GroupBy: "weather"))).Error.Code, "Report.GroupBy");
Check("a period cannot end in the future", (await Send(new RunReportQuery("sales", To: clock.Today.AddDays(1)))).Error.Code, "Report.Period");
Check("dead stock looks back 7 to 730 days", (await Send(new RunReportQuery("dead-stock", Days: 3))).Error.Code, "Report.Days");
Check("dead stock defaults to 90 days", ((await Send(new RunReportQuery("dead-stock"))).IsSuccess, db.ReportCalls.Last().Days), (true, (int?)90));
Check("expiry looks ahead (near-expiry window by default)", ((await Send(new RunReportQuery("expiry"))).IsSuccess, db.ReportCalls.Last().ToDate), (true, (DateOnly?)clock.Today.AddDays(rules.Inventory.NearExpiryDays)));
Check("an unknown report", (await Send(new RunReportQuery("weather"))).Error.Type, ErrorType.NotFound);
Check("a report of another module points there", (await Send(new RunReportQuery("insurance-claims"))).Error.Code, "Report.Elsewhere");
var kpi = KpiDto.From(new KpiRow { Sales = 1140, Returns = 0, NetSales = 1000, Cost = 700, Transactions = 10 });
Check("REP-02 KPIs: gross profit, margin and average basket", (kpi.GrossProfit, kpi.MarginPercent, kpi.AverageBasket), (300m, 30m, 114m));
var dash = (await Send(new GetDashboardQuery())).Value;
Check("REP-01 the owner's dashboard covers every branch", dash.BranchIds.Count, db.Branches.Count(x => x.TenantId == owner.TenantId));
// REP-07 export
var xl = (await Send(new ExportReportQuery(new RunReportQuery("sales", From: rpFrom)))).Value; File.WriteAllBytes("/tmp/rx-report.xlsx", xl.Content);
using (var zipR = new System.IO.Compression.ZipArchive(new MemoryStream(xl.Content)))
{
    var sheet = new StreamReader(zipR.GetEntry("xl/worksheets/sheet1.xml")!.Open()).ReadToEnd();
    var wellFormed = zipR.Entries.All(e => { try { System.Xml.Linq.XDocument.Load(e.Open()); return true; } catch { return false; } });
    Check("REP-07 Excel: a real workbook, right-to-left with Arabic headings, well-formed XML", (xl.FileName.EndsWith(".xlsx"), zipR.Entries.Count, sheet.Contains("rightToLeft=\"1\""), sheet.Contains("مجمل الربح"), wellFormed), (true, 6, true, true, true));
    Check("REP-07 Excel: numbers are numbers (money style), the totals row is labelled", (sheet.Contains("s=\"2\"><v>"), sheet.Contains("الإجمالي")), (true, true));
}
var csvFile = (await Send(new ExportReportQuery(new RunReportQuery("sales", From: rpFrom), ReportFormat.Csv, Arabic: false))).Value;
Check("REP-07 CSV: UTF-8 with BOM, English headings", (csvFile.Content[0], System.Text.Encoding.UTF8.GetString(csvFile.Content).Contains("\"Gross profit\"")), ((byte)0xEF, true));
Check("an export is logged", db.Audit.Last().Action, "ReportExported");
me.Become(cashierTok);
Check("a cashier has no reports", ((await Send(new GetReportLibraryQuery())).Value.Count, (await Send(new RunReportQuery("sales"))).Error.Code), (0, "Auth.Forbidden"));
// BR-REP-1: a branch manager sees their branch only
me.Become(owner); me.AllBranches = false; me.Branches = new() { B };
await Send(new RunReportQuery("stock-on-hand"));
Check("BR-REP-1 a report covers the manager's branches only", string.Join(",", db.ReportCalls.Last().BranchIds), B.ToString());
Check("BR-REP-1 another branch is refused", (await Send(new RunReportQuery("stock-on-hand", BranchId: H))).Error.Code, "Auth.Branch");
Check("BR-REP-1 the dashboard too", string.Join(",", (await Send(new GetDashboardQuery())).Value.BranchIds), B.ToString());
Check("supplier ageing is the whole chain's: not for a branch manager", (await Send(new RunReportQuery("supplier-ageing"))).Error.Code, "Report.TenantWide");
Check("a manager's schedule names the branch", (await Send(new CreateReportScheduleCommand("x", ReportFrequency.Daily, new TimeOnly(8, 0), new[] { "01001234567" }))).Error.Code, "Schedule.Branch");
// REP-08 schedules (AC-REP-1)
me.Become(owner);
var day0 = RxSuite.Domain.Common.CairoTime.StartOfDayUtc(clock.Today);   // Cairo midnight in UTC
clock.UtcNow = day0.AddHours(7);
var schedId = (await Send(new CreateReportScheduleCommand("ملخص اليوم", ReportFrequency.Daily, new TimeOnly(8, 0), new[] { "+20 100 123 4567" }))).Value;
var sch = db.Schedules.Single(x => x.Id == schedId);
Check("AC-REP-1 next run: 08:00 Cairo today", (sch.NextRunAtUtc, sch.Recipients.Single()), (day0.AddHours(8), "01001234567"));
Check("a schedule needs a recipient", await Throws(new CreateReportScheduleCommand("x", ReportFrequency.Daily, new TimeOnly(8, 0), Array.Empty<string>())), "DomainException: Add at least one mobile number.");
Check("a monthly schedule runs on day 1-28", await Throws(new CreateReportScheduleCommand("x", ReportFrequency.Monthly, new TimeOnly(8, 0), new[] { "01001234567" }, DayOfMonth: 30)), "DomainException: Choose a day of the month from 1 to 28.");
clock.UtcNow = day0.AddHours(8).AddMinutes(-1);
Check("nothing at 07:59", (await Send(new RunDueReportSchedulesCommand())).Value, 0);
clock.UtcNow = day0.AddHours(8);
me.IsAuthenticated = false;
Check("AC-REP-1 at 08:00 the background job queues the summary", (await Send(new RunDueReportSchedulesCommand())).Value, 1);
var rmsg = db.Messages.Last();
Check("AC-REP-1 a WhatsApp report to the owner: figures, top item and alerts", (rmsg.Purpose, rmsg.PatientId, rmsg.Mobile, rmsg.Body.Contains("المبيعات:"), rmsg.Body.Contains("مجمل الربح"), rmsg.Body.Contains("4 صنف وصل لحد الطلب")),
    (MessagePurpose.Report, (int?)null, "01001234567", true, true, true));
Check("the next run is tomorrow at 08:00, and it runs once", (sch.NextRunAtUtc, (await Send(new RunDueReportSchedulesCommand())).Value), (day0.AddDays(1).AddHours(8), 0));
db.MessageOutcome = MessageOutcome.Sent; db.SentBodies.Clear();
db.Messages.Add(OutboundMessage.Queue(owner.TenantId, pat, MessageChannel.WhatsApp, "01001234567", "offer for customers", MessagePurpose.Campaign, 0, clock.UtcNow));
await Send(new SendQueuedMessagesCommand());
Check("08:00 is before customer hours: the report goes, the customer offer waits", (db.SentBodies.Any(x => x.Contains("ملخص اليوم")), db.SentBodies.Contains("offer for customers")), (true, false));
db.MessageOutcome = MessageOutcome.NotConfigured; db.Messages.Last().Cancel();
me.Become(owner);
Check("send now queues the report without moving the schedule", ((await Send(new SendReportNowCommand(schedId))).Value, sch.NextRunAtUtc), (1, day0.AddDays(1).AddHours(8)));
var weekly = ReportSchedule.Create(1, "w", ScheduledReport.Summary, ReportFrequency.Weekly, new TimeOnly(9, 0), DayOfWeek.Sunday, null, null, MessageChannel.WhatsApp, new[] { "01001234567" }, 1, new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc));
Check("weekly: next Sunday 09:00 Cairo, covering the 7 days to Saturday", (weekly.NextRunAtUtc, weekly.PeriodFor(weekly.NextRunAtUtc)), (new DateTime(2026, 12, 6, 7, 0, 0), new ReportPeriod(new DateOnly(2026, 11, 29), new DateOnly(2026, 12, 5))));
var monthly = ReportSchedule.Create(1, "m", ScheduledReport.Summary, ReportFrequency.Monthly, new TimeOnly(8, 0), null, 1, null, MessageChannel.Sms, new[] { "01001234567" }, 1, new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc));
Check("monthly: 1 January, covering December", (monthly.NextRunAtUtc, monthly.PeriodFor(monthly.NextRunAtUtc)), (new DateTime(2027, 1, 1, 6, 0, 0), new ReportPeriod(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31))));
Check("Egypt summer time: 08:00 Cairo is 05:00 UTC in June", sch.NextRunAfter(new DateTime(2027, 6, 10, 0, 0, 0, DateTimeKind.Utc)), new DateTime(2027, 6, 10, 5, 0, 0));
await Send(new DisableReportScheduleCommand(schedId));
clock.UtcNow = day0.AddDays(1).AddHours(8);
Check("a disabled schedule does not run", (await Send(new RunDueReportSchedulesCommand())).Value, 0);
clock.UtcNow = rpSaved;

// ---- AI demand forecasting (BRD 8.15)
// The calendar
Check("forecast weeks start on Saturday", ForecastWeek.StartOf(new DateOnly(2026, 12, 3)), new DateOnly(2026, 11, 28));
Check("AI-01 Ramadan and Eid al-Adha from the Hijri calendar", (EgyptCalendar.HijriEvent(new DateOnly(2026, 3, 1)), EgyptCalendar.HijriEvent(new DateOnly(2027, 2, 20)), EgyptCalendar.HijriEvent(new DateOnly(2026, 5, 28)), EgyptCalendar.HijriEvent(new DateOnly(2026, 7, 1))),
    ((CalendarEvent?)CalendarEvent.Ramadan, (CalendarEvent?)CalendarEvent.Ramadan, (CalendarEvent?)CalendarEvent.EidAlAdha, (CalendarEvent?)null));
Check("AI-01 public holidays: Coptic Easter 2026 and Sham el-Nessim the day after", (EgyptCalendar.OrthodoxEaster(2026), EgyptCalendar.IsPublicHoliday(new DateOnly(2026, 4, 13)), EgyptCalendar.IsPublicHoliday(new DateOnly(2026, 10, 6))),
    (new DateOnly(2026, 4, 12), true, true));
// The forecaster
var fcWeek0 = new DateOnly(2026, 5, 2);   // a Saturday, 26 weeks before 31 Oct
var fcOptions = new ForecastOptions(HorizonWeeks: 12);
var steady = Enumerable.Range(0, 26).Select(t => 10.0 + (t % 3 - 1)).ToArray();
var fSteady = DemandForecaster.Forecast(1, steady, fcWeek0, SeasonalProfile.None, fcOptions)!;
Check("AI-01 a steady item: smoothing, about 10 a week for 12 weeks, MAPE under 20%", (fSteady.Method, fSteady.Weeks.Count, Math.Abs(fSteady.Weeks[0].Quantity - 10) < 1.5, fSteady.Mape < 20),
    (ForecastMethod.Smoothing, 12, true, true));
Check("AI-05 every week has a range around the forecast", fSteady.Weeks.All(w => w.Low <= w.Quantity && w.Quantity <= w.High && w.Low >= 0), true);
var rising = Enumerable.Range(0, 26).Select(t => 10.0 + t).ToArray();
var fRising = DemandForecaster.Forecast(2, rising, fcWeek0, SeasonalProfile.None, fcOptions)!;
Check("AI-01 a rising item keeps rising (damped)", (fRising.TrendPerWeek > 0.5, fRising.Weeks[0].Quantity > 30, fRising.Weeks[11].Quantity > fRising.Weeks[0].Quantity), (true, true, true));
var lumpy = Enumerable.Range(0, 26).Select(t => t % 4 == 0 ? 6.0 : 0).ToArray();
var fLumpy = DemandForecaster.Forecast(3, lumpy, fcWeek0, SeasonalProfile.None, fcOptions)!;
Check("AI-01 an item sold every fourth week: Croston, about 1.5 a week", (fLumpy.Method, Math.Abs(fLumpy.Weeks[0].Quantity - 1.5) < 0.6), (ForecastMethod.Intermittent, true));
var fNew = DemandForecaster.Forecast(4, new[] { 4.0, 6, 5 }, fcWeek0, SeasonalProfile.None, fcOptions)!;
Check("AI-02 a new item (3 weeks): its average with the category's pattern", (fNew.Method, fNew.Weeks[0].Quantity), (ForecastMethod.CategoryPattern, 5.0));
var winterStart = new DateOnly(2024, 11, 2);   // two years of a category with a winter peak and a Ramadan lift
var catTotals = Enumerable.Range(0, 104).Select(t =>
{
    var w = winterStart.AddDays(7 * t);
    var month = ForecastWeek.Middle(w).Month;
    var v = 100.0 * (month is 12 or 1 ? 1.8 : 1.0);
    return EgyptCalendar.EventsIn(w).Contains(CalendarEvent.Ramadan) ? v * 1.5 : v;
}).ToArray();
var profile = DemandForecaster.LearnProfile(catTotals, winterStart);
Check("AI-01 the category learns its winter peak and the Ramadan lift", (profile.MonthIndex[12] > 1.3, profile.MonthIndex[7] < 1.05, profile.EventLift[CalendarEvent.Ramadan] > 1.15), (true, true, true));
var fSeason = DemandForecaster.Forecast(5, Enumerable.Range(0, 26).Select(t => 10.0).ToArray(), new DateOnly(2026, 5, 2), profile, fcOptions)!;
Check("AI-01 the item's forecast follows its category's season (December above November)", fSeason.Weeks.First(w => w.WeekStart.Month == 12).Quantity > fSeason.Weeks.First(w => w.WeekStart.Month == 11).Quantity, true);
// Classification (AI-04)
var abc = StockClassifier.Abc(new[] { (1, 800m), (2, 100m), (3, 60m), (4, 30m), (5, 10m) });
Check("AI-04 ABC by value: 80% A, next 15% B, rest C", string.Concat(Enumerable.Range(1, 5).Select(i => abc[i].ToString())), "ABBCC");
Check("AI-04 XYZ: steady X, erratic Z", (StockClassifier.Xyz(new double[] { 10, 10, 11, 9 }).Class, StockClassifier.Xyz(new double[] { 0, 30, 0, 0, 25, 0 }).Class), (XyzClass.X, XyzClass.Z));
var fcNow = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
Check("AI-04 dead: stock and no sale for 90 days; slow: over 180 days of cover", (StockClassifier.Movement(50, fcNow.AddDays(-120), 0, fcNow, 90, 180).Dead, StockClassifier.Movement(400, fcNow.AddDays(-3), 7, fcNow, 90, 180).Slow),
    (true, true));
// The reorder planner (AI-03)
var flat = new ItemForecast(9, ForecastMethod.Smoothing, Enumerable.Range(1, 12).Select(h => new WeekForecast(new DateOnly(2026, 12, 5).AddDays(7 * (h - 1)), 14, 10, 18, 1, Array.Empty<CalendarEvent>())).ToList(), 14, 0, 3, 12, 10, 26);
var plan = ReorderPlanner.Plan(new ReorderInput(9, "X", 10, 5, 0, null, null, 7, 7, 5, flat), 1.65, true)!;
Check("AI-03 order = forecast for lead time + review + safety stock - on hand - on order, in boxes, at least the supplier's minimum",
    (plan.ForecastUnits, plan.SafetyStockUnits, plan.NeedUnits, plan.SuggestedBoxes, plan.ReasonEn.Contains("supplier's minimum")), (28.0, 4.95, 28, 5, true));
Check("AI-03 enough stock: no suggestion", ReorderPlanner.Plan(new ReorderInput(9, "X", 10, 60, 0, null, null, 7, 7, 1, flat), 1.65, true), null);
var mm = ReorderPlanner.Plan(new ReorderInput(9, "X", 10, 10, 5, 20, 60, 7, 7, 1, null), 1.65, false)!;
Check("BR-AI-1 under 8 weeks of history the min/max levels decide", (mm.Basis, mm.NeedUnits, mm.SuggestedBoxes, mm.ReasonAr.Contains("أقل من 8 أسابيع")), (SuggestionBasis.MinMax, 45, 5, true));
Check("AI-06 feedback: the median of the last decisions, between 0.5 and 1.5", (ReorderSuggestion.BiasFrom(new[] { 0.5, 0.6, 0.5, 0.7 }).Bias, ReorderSuggestion.BiasFrom(new[] { 0.0, 0.0, 0.0 }).Bias, ReorderSuggestion.BiasFrom(new[] { 2.0, 1.0 }).Bias), (0.55, 0.5, 1.0));
// AC-AI-1: a branch with 6 months of history
me.Become(owner);
var fcSaved = clock.UtcNow; clock.UtcNow = fcNow;
var fcThisWeek = ForecastWeek.StartOf(new DateOnly(2026, 12, 3));
for (var t = 1; t <= 26; t++)
    db.FcSales.Add((owner.TenantId, B, new WeeklySales { ItemId = para, WeekStart = fcThisWeek.AddDays(-7 * t).ToDateTime(TimeOnly.MinValue), Units = 60 + (t % 2 == 0 ? 4 : -4) }));
db.FcItems.Add((owner.TenantId, B, new ForecastItemContext { ItemId = para, ItemName = "Paracetamol 500", CategoryKey = "N02", UnitsPerBox = 30, OnHandUnits = 40, StockValue = 80, SalesValue = 9000, LastSoldAtUtc = fcNow.AddDays(-1), SupplierId = sup, LeadTimeDays = 7, MinOrderBoxes = 1, LastCostPerBox = 60 }));
db.FcItems.Add((owner.TenantId, B, new ForecastItemContext { ItemId = vitc, ItemName = "Vitamin C 1g", CategoryKey = "OTC", UnitsPerBox = 10, OnHandUnits = 100, StockValue = 900, SalesValue = 0, LastSoldAtUtc = fcNow.AddDays(-150), SupplierId = sup, LastCostPerBox = 90 }));
var ordersBefore = db.Orders.Count;
Check("a forecast looks 4 to 12 weeks ahead", (await Send(new RunForecastCommand(B, 20))).Error.Code, "Forecast.Horizon");
var fcRun = (await Send(new RunForecastCommand(B))).Value;
Check("BR-AI-1 26 weeks of history: forecasts are used", (fcRun.Basis, fcRun.WeeksOfHistory, fcRun.ItemsForecast, fcRun.Suggestions), (SuggestionBasis.Forecast, 26, 1, 1));
var sugg = (await Send(new GetReorderSuggestionsQuery(B))).Value;
var ps = sugg.Suggestions.Single();
Check("AC-AI-1 each suggestion shows forecast demand, current stock, suggested quantity and reason",
    (ps.ItemId, Math.Abs(ps.ForecastUnits - 120) < 10, ps.OnHandUnits, ps.SuggestedBoxes >= 3, ps.Reason.StartsWith("المتوقع"), ps.Reason.Contains("الرصيد 40")), (para, true, 40, true, true, true));
Check("BR-AI-2 a run never orders", db.Orders.Count, ordersBefore);
var analysis = (await Send(new GetStockAnalysisQuery(B))).Value;
Check("AI-04 / US-AI-2 Vitamin C is dead stock; paracetamol is class A", (analysis.DeadItems, analysis.DeadStockValue, analysis.Items.Single(i => i.ItemId == para).Abc), (1, 900m, AbcClass.A));
Check("AI-04 the ABC/XYZ matrix has 9 cells", (analysis.Matrix.Count, analysis.Matrix.Sum(c => c.Items)), (9, 2));
var view = (await Send(new GetItemForecastQuery(B, para))).Value;
Check("forecast view: 26 weeks of history next to 12 forecast weeks, with accuracy", (view.History.Count, view.Forecast.Count, view.Stats!.Wape is not null, view.History[^1].Units), (26, 12, true, 56m));
me.Become(cashierTok);
Check("a cashier cannot see reorder suggestions", (await Send(new GetReorderSuggestionsQuery(B))).Error.Code, "Auth.Forbidden");
me.Become(owner);
// AI-06 decisions and the order (BR-AI-2)
Check("an edit orders at least one box", await Throws(new DecideSuggestionsCommand(new[] { new SuggestionDecision(ps.Id, SuggestionAction.Edit, 0) })), "DomainException: Order at least one box, or reject the suggestion.");
Check("nothing accepted yet: nothing to order", (await Send(new OrderAcceptedSuggestionsCommand(B))).Error.Code, "Suggestion.NoneAccepted");
await Send(new DecideSuggestionsCommand(new[] { new SuggestionDecision(ps.Id, SuggestionAction.Edit, ps.SuggestedBoxes - 1, "shelf is small") }));
Check("AI-06 the edit is kept", (db.Suggestions.Single(x => x.Id == ps.Id).Status, db.Suggestions.Single(x => x.Id == ps.Id).FinalBoxes), (SuggestionStatus.Edited, (int?)(ps.SuggestedBoxes - 1)));
Check("a decided suggestion cannot be decided again", await Throws(new DecideSuggestionsCommand(new[] { new SuggestionDecision(ps.Id, SuggestionAction.Accept) })), "DomainException: The suggestion for Paracetamol 500 was already edited.");
var made = (await Send(new OrderAcceptedSuggestionsCommand(B))).Value;
var madePo = db.Orders.Last();
Check("BR-AI-2 the user's accepted suggestion becomes a purchase order to the supplier", (made.Count, madePo.SupplierId, madePo.Lines.Single().QuantityBoxes, madePo.Lines.Single().UnitCost, db.Suggestions.Single(x => x.Id == ps.Id).Status),
    (1, sup, ps.SuggestedBoxes - 1, 60m, SuggestionStatus.Ordered));
// AI-06: three rejections pull the next suggestion down
foreach (var k in Enumerable.Range(0, 3))
{
    await Send(new RunForecastCommand(B));
    var open = db.Suggestions.Single(x => x.BranchId == B && x.IsPending);
    await Send(new DecideSuggestionsCommand(new[] { new SuggestionDecision(open.Id, SuggestionAction.Reject, Note: "too much") }));
}
await Send(new RunForecastCommand(B));
var afterFeedback = db.Suggestions.Single(x => x.BranchId == B && x.IsPending);
Check("AI-06 the users' decisions adjust the next suggestion, and it says so", (afterFeedback.ForecastUnits < (decimal)ps.ForecastUnits * 0.6m, afterFeedback.ReasonEn.Contains("adjusted ×0.50 from your last 4 decisions")), (true, true));
await Send(new RunForecastCommand(B));
Check("a new run expires the undecided suggestion of the last one", (afterFeedback.Status, db.Suggestions.Count(x => x.BranchId == B && x.IsPending)), (SuggestionStatus.Expired, 1));
// BR-AI-1 on a young branch, and the nightly job
for (var t = 1; t <= 5; t++)
    db.FcSales.Add((owner.TenantId, B2, new WeeklySales { ItemId = para, WeekStart = fcThisWeek.AddDays(-7 * t).ToDateTime(TimeOnly.MinValue), Units = 20 }));
db.FcItems.Add((owner.TenantId, B2, new ForecastItemContext { ItemId = para, ItemName = "Paracetamol 500", CategoryKey = "N02", UnitsPerBox = 30, OnHandUnits = 10, MinStock = 30, MaxStock = 90, SupplierId = sup, LastCostPerBox = 60 }));
me.IsAuthenticated = false;
Check("the nightly job runs every branch without a run today", (await Send(new RunDueForecastsCommand())).Value, 1);
var young = db.Suggestions.Single(x => x.BranchId == B2 && x.IsPending);
Check("BR-AI-1 5 weeks of history: min/max decides (up to 90 = 3 boxes)", (db.FcRuns.Last().Run.Basis, young.Basis, young.SuggestedBoxes), (SuggestionBasis.MinMax, SuggestionBasis.MinMax, 3));
me.Become(owner);
Check("AI-03 supplier terms: lead time 0-90 days", (await Send(new SetSupplierItemTermsCommand(sup, para, 100))).Error.Code, "Terms.LeadTime");
Check("AI-03 supplier terms saved", ((await Send(new SetSupplierItemTermsCommand(sup, para, 5, 2))).IsSuccess, db.Terms.Last()), (true, (sup, para, 5, 2, true)));
clock.UtcNow = fcSaved;

// ---- Notifications and integrations (BRD 8.16)
var inSaved = clock.UtcNow;
me.Become(owner);
var ownerUser = db.Users.Single(u => u.Id == owner.UserId);
// INT-10 / AC-INT-1: the import wizard
Check("GTIN check digits: EAN-13, UPC-A, EAN-8 valid; a wrong digit, letters or 3 digits are not",
    (Gtin.IsValid("4006381333931"), Gtin.IsValid("036000291452"), Gtin.IsValid("96385074"), Gtin.IsValid("4006381333932"), Gtin.IsValid("ABCDEFGH"), Gtin.IsValid("123")),
    (true, true, true, false, false, false));
var template = (await Send(new GetImportTemplateQuery(ImportKind.Items))).Value;
var reader = (IImportFileReader)scope.ServiceProvider.GetRequiredService(typeof(IImportFileReader));
var templateSheet = reader.Read(template.Content, template.FileName);
Check("US-INT-3 the items template reads back with its columns (the title lines above are skipped)", (template.FileName.EndsWith(".xlsx"), templateSheet.Headers.Contains("Code"), templateSheet.Headers.Contains("SellingPrice"), templateSheet.Rows.Count), (true, true, true, 0));
var itemCols = new[] { "Code", "NameEn", "Barcodes", "StripsPerBox", "UnitsPerStrip", "SellingPrice", "VatRate", "RxOnly" };
var itemRows = new[]
{
    new object?[] { "IMP1", "Imported One", "4006381333931", "2", "10", "45.50", "0", "no" },
    new object?[] { "IMP2", "Imported Two", "036000291452", "1", "20", "30", "14", "yes" },
    new object?[] { "IMP3", "Bad barcode one", "123", "1", "10", "10", "0", "no" },
    new object?[] { "IMP4", "Bad barcode two", "4006381333932", "1", "10", "10", "0", "no" },
    new object?[] { "IMP5", "Bad barcode three", "ABCDEFGH", "1", "10", "10", "0", "no" }
};
var writer = (IReportFileWriter)scope.ServiceProvider.GetRequiredService(typeof(IReportFileWriter));
var upload = writer.Write(new RxSuite.Application.Features.Reports.ReportTable("items", "Items", "Items", "filled by the customer",
    itemCols.Select(c => new RxSuite.Application.Features.Reports.ReportColumn(c, c, c, RxSuite.Application.Features.Reports.ColumnKind.Text)).ToList(),
    itemRows.Select(r => (IReadOnlyList<object?>)r.ToList()).ToList(), null, clock.UtcNow), RxSuite.Application.Features.Reports.ReportFormat.Xlsx, false);
var itemsBefore = db.Items.Count;
var dry = (await Send(new ImportCommand(ImportKind.Items, "items.xlsx", upload.Content))).Value;
Check("AC-INT-1 check first: 2 valid rows, 3 rejected for their barcodes, nothing saved", (dry.TotalRows, dry.ValidRows, dry.InvalidRows, dry.Imported, db.Items.Count - itemsBefore, dry.Errors.All(e => e.Errors.Contains("Invalid barcode"))),
    (5, 2, 3, 0, 0, true));
var imported = (await Send(new ImportCommand(ImportKind.Items, "items.xlsx", upload.Content, DryRun: false))).Value;
Check("AC-INT-1 import: the valid rows go in", (imported.Imported, db.Items.Count - itemsBefore, db.Items.Single(i => i.Code == "IMP2").VatRate, db.Items.Single(i => i.Code == "IMP2").IsRxOnly), (2, 2, 0.14m, true));
var errorFile = (await Send(new GetImportErrorFileQuery(imported.JobId))).Value;
var errorSheet = reader.Read(errorFile.Content, errorFile.FileName);
Check("AC-INT-1 an error file lists the 3 rejected rows with their reasons", (errorSheet.Rows.Count, errorSheet.Rows.Select(r => r.Get("Row")).Order().First(), errorSheet.Rows.All(r => r.Get("Errors").StartsWith("Invalid barcode"))), (3, "7", true));
Check("the user hears when the import is done", db.Notifications.Last().Type == NotificationType.ImportFinished && db.Notifications.Last().UserId == owner.UserId, true);
var reimport = (await Send(new ImportCommand(ImportKind.Items, "items.xlsx", upload.Content))).Value;
Check("importing the same file again: codes and barcodes already there", (reimport.ValidRows, reimport.Errors.Any(e => e.Errors.Contains("Code IMP1 already exists") && e.Errors.Contains("belongs to another item"))), (0, true));
Check("a file without the required columns", (await Send(new ImportCommand(ImportKind.Prices, "p.csv", System.Text.Encoding.UTF8.GetBytes("Code,Price\nA,1\n")))).Error.Code, "Import.Columns");
var customersCsv = System.Text.Encoding.UTF8.GetBytes("﻿FullName,Mobile,BirthDate\nAhmed Saad,٠١٠٠٥٥٥١٢٣٤,1990-05-01\nSara Adel,01005551234,\nNo Phone,,31/12/1985\n,01112223344,\n");
var cust = (await Send(new ImportCommand(ImportKind.Customers, "customers.csv", customersCsv, DryRun: false))).Value;
Check("customers from CSV: Arabic digits read, a mobile twice in the file and a missing name rejected", (cust.ValidRows, cust.InvalidRows, db.Patients.Any(p => p.Mobile == "01005551234" && p.FullName == "Ahmed Saad")), (2, 2, true));
var stockCsv = System.Text.Encoding.UTF8.GetBytes($"ItemCode;BatchNumber;ExpiryDate;Quantity;UnitCost\nIMP1;OB-1;{clock.Today.AddYears(1):yyyy-MM-dd};200;2.10\nIMP1;OB-2;2020-01-01;10;2\nNOPE;X;2030-01-01;5;1\n");
Check("opening stock needs the branch", (await Send(new ImportCommand(ImportKind.OpeningStock, "s.csv", stockCsv))).Error.Code, "Import.Branch");
var opening = (await Send(new ImportCommand(ImportKind.OpeningStock, "s.csv", stockCsv, B, DryRun: false))).Value;
var imp1 = db.Items.Single(i => i.Code == "IMP1").Id;
Check("opening stock: the batch goes in; expired stock and unknown items are rejected", (opening.ValidRows, opening.InvalidRows, db.Batches.Single(x => x.ItemId == imp1 && x.BatchNumber == "OB-1").Quantity), (1, 2, 200));
var prices = (await Send(new ImportCommand(ImportKind.Prices, "p.csv", System.Text.Encoding.UTF8.GetBytes("ItemCode,SellingPrice\nIMP1,49.75\nIMP9,10\n"), DryRun: false))).Value;
Check("prices: updated, unknown code rejected", (prices.ValidRows, db.Items.Single(i => i.Id == imp1).SellingPrice), (1, 49.75m));
me.Become(cashierTok);
Check("a cashier cannot import", (await Send(new GetImportTemplateQuery(ImportKind.Items))).Error.Code, "Auth.Forbidden");
// INT-01 notification centre, US-INT-1 preferences, BR-INT-1 log
me.Become(owner);
db.StockAlerts.Add(new StockAlertCounts { TenantId = owner.TenantId, BranchId = B, BranchName = "Main", LowStockItems = 3, NearExpiryBatches = 2, NearExpiryValue = 750 });
me.IsAuthenticated = false;
var raised = (await Send(new RaiseStockAlertsCommand())).Value;
me.Become(owner);
var bell = (await Send(new GetMyNotificationsQuery())).Value;
Check("INT-01 the morning alerts reach the users who see the stock (the owner among them), in the app", (raised > 1, bell.Items.Any(n => n.Type == NotificationType.LowStock && n.Title.Contains("3 item(s)")), bell.Items.First(n => n.Type == NotificationType.LowStock).Deliveries.Single().Channel),
    (true, true, NotificationChannels.InApp));
me.IsAuthenticated = false;
Check("the same alert is not raised twice the same day", (await Send(new RaiseStockAlertsCommand())).Value, 0);
me.Become(owner);
await Send(new SetMyNotificationPreferencesCommand(new[] { new PreferenceDto(NotificationType.LowStock, NotificationChannels.InApp | NotificationChannels.WhatsApp | NotificationChannels.Email, false),
    new PreferenceDto(NotificationType.NearExpiry, NotificationChannels.None, false) }));
var prefs = (await Send(new GetMyNotificationPreferencesQuery())).Value;
Check("US-INT-1 my channels per alert; the rest keep the default", (prefs.Single(p => p.Type == NotificationType.LowStock).IsDefault, prefs.Single(p => p.Type == NotificationType.OnlineOrder).Channels), (false, NotificationChannels.InApp));
clock.UtcNow = inSaved.AddDays(1);
var messagesBefore = db.Messages.Count;
me.IsAuthenticated = false;
await Send(new RaiseStockAlertsCommand());
me.Become(owner);
var low = db.Notifications.Last(n => n.UserId == owner.UserId && n.Type == NotificationType.LowStock);
Check("US-INT-1 the next day: in the app, queued for WhatsApp, e-mail has no provider; the switched-off alert does not come",
    (low.Deliveries.Select(d => (d.Channel, d.Status)).OrderBy(x => x.Channel).ToList() is var ds && ds.Contains((NotificationChannels.WhatsApp, DeliveryStatus.Queued)) && ds.Contains((NotificationChannels.Email, DeliveryStatus.NoProvider)),
     db.Notifications.Any(n => n.UserId == owner.UserId && n.Type == NotificationType.NearExpiry && n.CreatedAtUtc >= inSaved.AddDays(1))),
    (true, false));
var alertMsg = db.Messages.Last(m => m.Purpose == MessagePurpose.Alert);
Check("INT-01 the WhatsApp alert is a staff message with the staff-alert template", (alertMsg.PatientId, alertMsg.Mobile, alertMsg.ReferenceId, alertMsg.Template), ((int?)null, ownerUser.Mobile, low.Id, WhatsAppTemplates.StaffAlert));
// INT-03: WhatsApp fails, the same message goes by SMS
db.MessageOutcome = MessageOutcome.Sent; db.WhatsAppDown = true; db.SentLog.Clear();
me.IsAuthenticated = false;
await Send(new SendQueuedMessagesCommand());
Check("INT-03 WhatsApp refused: the message is queued again as SMS", (alertMsg.Channel, alertMsg.Status, alertMsg.LastError!.StartsWith("WhatsApp failed")), (MessageChannel.Sms, MessageStatus.Queued, true));
await Send(new SendQueuedMessagesCommand());
Check("INT-03 then it goes by SMS", (alertMsg.Status, db.SentLog.Any(x => x.Channel == MessageChannel.Sms && x.Body.StartsWith("Main: 3 item(s)"))), (MessageStatus.Sent, true));
Check("INT-11 WhatsApp's health records the failures", db.IntegrationRows.Single(i => i.TenantId == owner.TenantId && i.Type == IntegrationType.WhatsApp).Status is IntegrationStatus.Degraded or IntegrationStatus.Down, true);
foreach (var k in Enumerable.Range(0, 3)) db.Messages.Add(OutboundMessage.QueueAlert(owner.TenantId, MessageChannel.WhatsApp, "01001234567", "test " + k, 0, clock.UtcNow));
await Send(new SendQueuedMessagesCommand());
db.WhatsAppDown = false; db.MessageOutcome = MessageOutcome.NotConfigured;
me.Become(owner);
Check("INT-11 three failures in a row: WhatsApp is down and the owner is alerted once", (db.IntegrationRows.Single(i => i.TenantId == owner.TenantId && i.Type == IntegrationType.WhatsApp).Status,
    db.Notifications.Count(n => n.UserId == owner.UserId && n.Type == NotificationType.IntegrationFailure)), (IntegrationStatus.Down, 1));
var log = (await Send(new GetNotificationLogQuery(DateOnly.FromDateTime(inSaved), DateOnly.FromDateTime(clock.UtcNow)))).Value;
Check("BR-INT-1 the log shows every channel, with the message's own status", log.Any(r => r.NotificationId == low.Id && r.Channel == NotificationChannels.WhatsApp && r.MessageStatus == (byte)MessageStatus.Sent), true);
await Send(new MarkNotificationsReadCommand());
Check("mark all read", (await Send(new GetMyNotificationsQuery())).Value.Unread, 0);
// INT-11 credentials are stored encrypted and never shown
await Send(new ConfigureIntegrationCommand(IntegrationType.Sms, "SMS Misr", new Dictionary<string, string> { ["username"] = "rx", ["password"] = "S3cret!", ["sender"] = "TOKEN1" }));
var health = (await Send(new GetIntegrationHealthQuery())).Value;
var smsRow = db.IntegrationRows.Single(i => i.TenantId == owner.TenantId && i.Type == IntegrationType.Sms);
Check("INT-11 credentials kept encrypted; the screen shows the field names only", (smsRow.ProtectedCredentials!.Contains("S3cret"), string.Join(",", health.Integrations.Single(i => i.Type == IntegrationType.Sms).CredentialKeys), health.Integrations.Count),
    (false, "password,sender,username", 9));
Check("INT-11 the health screen lists the retry queues", health.Queues.Select(q => q.Queue).Contains("Webhooks"), true);
// INT-09 webhooks
Check("a webhook must be https", await Throws(new CreateWebhookCommand("http://hooks.example.com/rx", new[] { "sale.created" })), "DomainException: A webhook address must be an https:// URL.");
Check("a webhook cannot point inside a network", await Throws(new CreateWebhookCommand("https://10.0.0.5/rx", new[] { "sale.created" })), "DomainException: A webhook address must be a public host name");
var hook = (await Send(new CreateWebhookCommand("https://hooks.example.com/rx", new[] { "stock.low", "sale.created" }))).Value;
Check("INT-09 the signing secret is shown once", (hook.SigningSecret.StartsWith("whsec_"), db.Hooks.Single().ProtectedSecret.Contains(hook.SigningSecret)), (true, false));
clock.UtcNow = inSaved.AddDays(2);
me.IsAuthenticated = false;
await Send(new RaiseStockAlertsCommand());
db.HookResults.Enqueue(new WebhookSendResult(false, 503, "HTTP 503"));
await Send(new SendDueWebhooksCommand());
var delivery = db.HookDeliveries.Single();
Check("INT-11 a failed delivery waits a minute and tries again", (delivery.Status, delivery.Attempts, delivery.NextAttemptAtUtc), (WebhookDeliveryStatus.Pending, 1, clock.UtcNow.AddMinutes(1)));
clock.UtcNow = clock.UtcNow.AddMinutes(1);
await Send(new SendDueWebhooksCommand());
var posted = db.Posted.Last();
Check("INT-09 delivered, signed with the subscription's secret (HMAC-SHA256 of time.payload)",
    (delivery.Status, posted.Event, posted.Signature == WebhookSubscription.Sign(hook.SigningSecret, posted.Payload, clock.UtcNow), posted.Payload.Contains("\"lowStockItems\":3")),
    (WebhookDeliveryStatus.Delivered, "stock.low", true, true));
me.Become(owner);
Check("a delivered event is not sent again by hand", await Throws(new RetryWebhookDeliveryCommand(delivery.Id)), "DomainException: This delivery already succeeded.");
// INT-09 API clients, OAuth2 client credentials, BR-INT-2
Check("an API client asks for known scopes", await Throws(new CreateApiClientCommand("ERP", new[] { "items.write" })), "DomainException: Unknown scope items.write");
var apiClient = (await Send(new CreateApiClientCommand("Chain ERP", new[] { "items.read", "sales.read" }))).Value;
Check("INT-09 client id and secret; only the secret's hash is kept", (apiClient.ClientId.StartsWith("rxc_"), apiClient.ClientSecret.StartsWith("rxs_"), db.ApiClients.Single().SecretHash == ApiClient.Hash(apiClient.ClientSecret)), (true, true, true));
me.IsAuthenticated = false;
Check("OAuth2: a wrong secret is refused", (await Send(new IssueApiTokenCommand(apiClient.ClientId, "rxs_wrong"))).Error.Code, "invalid_client");
var grant = (await Send(new IssueApiTokenCommand(apiClient.ClientId, apiClient.ClientSecret, "items.read"))).Value;
Check("OAuth2: the token gets the scopes asked for, and the plan's rate (BR-INT-2)", (string.Join(" ", grant.Scopes), grant.RequestsPerMinute, grant.ExpiresInSeconds), ("items.read", 120, 3600));
// The API client's identity, as the token gives it
me.IsAuthenticated = true; me.TenantId = grant.TenantId; me.UserId = 0; me.UserName = grant.ClientId; me.AllBranches = true; me.Perms = grant.Scopes.Select(ApiScopes.Permission).ToHashSet();
Check("INT-09 the public API answers within the token's scopes, paged", ((await Send(new ApiGetItemsQuery(new PageRequest(1, 2)))).Value is { Items.Count: 2, HasMore: true }, (await Send(new ApiGetSalesQuery())).Error.Code), (true, "Auth.Forbidden"));
Check("an API token reaches nothing but the public API", (await Send(new GetMyNotificationsQuery())).Error.Code, "Auth.Required");
Check("a page has at most 500 rows", (await Send(new ApiGetItemsQuery(new PageRequest(1, 1000)))).Error.Code, "Api.Page");
me.Become(owner);
await Send(new RevokeApiClientCommand(apiClient.Id));
me.IsAuthenticated = true; me.TenantId = grant.TenantId; me.UserId = 0; me.UserName = grant.ClientId; me.Perms = grant.Scopes.Select(ApiScopes.Permission).ToHashSet();
Check("a revoked client is refused at once, even with a token still valid", (await Send(new ApiGetItemsQuery())).Error.Code, "Auth.Required");
me.IsAuthenticated = false;
Check("and gets no new token", (await Send(new IssueApiTokenCommand(apiClient.ClientId, apiClient.ClientSecret))).Error.Code, "invalid_client");
me.Become(owner);
clock.UtcNow = inSaved;

// ---- WhatsApp Cloud API and SMS Misr adapters (INT-02, INT-03, BR-INT-1, ONL-03)
me.Become(owner);
// INT-02: the templates as registered with Meta, and the values each kind of message carries
Check("every template: {{1}}..{{n}} match its variables, and no variable starts or ends the body (Meta's rule)",
    WhatsAppTemplates.All.All(t => new[] { t.Arabic, t.English }.All(text =>
        Enumerable.Range(1, t.Variables.Count).All(i => text.Contains("{{" + i + "}}")) && !text.Contains("{{" + (t.Variables.Count + 1) + "}}")
        && (t.Category == "AUTHENTICATION" || (!text.TrimStart().StartsWith("{{") && !text.TrimEnd().EndsWith("}}"))))), true);
var refillMsg = db.Messages.First(m => m.Purpose == MessagePurpose.RefillReminder);
Check("refill reminder: name, medicine, date and reorder link, in the template's order", (refillMsg.TemplateParameters.Count, refillMsg.TemplateParameters[1], refillMsg.TemplateParameters[3].Contains("/reorder/")),
    (4, "Vitamin C 1g", true));
var orderMsg = db.Messages.First(m => m.Purpose == MessagePurpose.OrderUpdate);
Check("order update: number, what happened, link", (orderMsg.TemplateParameters.Count, orderMsg.TemplateParameters[0] == orderMsg.ReferenceId.ToString(), orderMsg.TemplateParameters[2].Contains("/track/") || orderMsg.TemplateParameters[2].StartsWith("http")),
    (3, true, true));
var campaignMsg = db.Messages.First(m => m.Purpose == MessagePurpose.Campaign && m.TemplateParameters.Count > 0);
Check("campaign: first name and the offer", (campaignMsg.TemplateParameters.Count, campaignMsg.TemplateParameters[0]), (2, "Ali"));
Check("report and alert: two values each", (db.Messages.First(m => m.Purpose == MessagePurpose.Report).TemplateParameters.Count,
    db.Messages.First(m => m.Purpose == MessagePurpose.Alert && m.TemplateParameters.Count > 0).TemplateParameters.Count), (2, 2));
Check("a template's values must match its variables", Throws2(() => OutboundMessage.QueueAlert(1, MessageChannel.WhatsApp, "01001234567", "x", 1, clock.UtcNow, ["only one"])),
    "Template rx_staff_alert has 2 variable(s), not 1.");
// BR-INT-1 / INT-03: Meta's status reports
OutboundMessage SentWhatsApp(string wamid)
{
    var m = OutboundMessage.QueueAlert(owner.TenantId, MessageChannel.WhatsApp, "01001234567", "Low stock", 0, clock.UtcNow, ["Low stock", "3 items"]);
    m.AssignId(9000 + db.Messages.Count); db.Messages.Add(m); m.MarkSent(wamid, clock.UtcNow); return m;
}
var waA = SentWhatsApp("wamid.A"); var waB = SentWhatsApp("wamid.B");
me.IsAuthenticated = false;
var applied = (await Send(new ApplyWhatsAppStatusesCommand([
    new ProviderStatusReport("wamid.A", ProviderStatus.Read, clock.UtcNow.AddMinutes(2)),
    new ProviderStatusReport("wamid.A", ProviderStatus.Delivered, clock.UtcNow.AddMinutes(1)),
    new ProviderStatusReport("wamid.B", ProviderStatus.Failed, clock.UtcNow.AddMinutes(1), "131026: Message undeliverable"),
    new ProviderStatusReport("wamid.unknown", ProviderStatus.Delivered, clock.UtcNow)]))).Value;
Check("BR-INT-1 delivered then read are recorded, in time order; unknown ids ignored", (applied, waA.Status, waA.DeliveredAtUtc, waA.ReadAtUtc),
    (3, MessageStatus.Read, (DateTime?)clock.UtcNow.AddMinutes(1), (DateTime?)clock.UtcNow.AddMinutes(2)));
Check("a late 'delivered' never steps a read message back", waA.ApplyProviderStatus(ProviderStatus.Delivered, clock.UtcNow.AddMinutes(5)), false);
Check("INT-03 WhatsApp could not deliver after accepting: queued again as SMS, with the reason", (waB.Channel, waB.Status, waB.ProviderMessageId, waB.LastError),
    (MessageChannel.Sms, MessageStatus.Queued, (string?)null, "WhatsApp failed (131026: Message undeliverable); sent by SMS"));
// The queue: a pharmacy with no provider does not hold up the others
db.Messages.RemoveAll(m => m.Status == MessageStatus.Queued);
db.MessageOutcome = MessageOutcome.Sent; db.SentLog.Clear();
db.NoProviderTenants.Add(77); db.SmsOnlyTenants.Add(78);
var stuck = OutboundMessage.QueueAlert(77, MessageChannel.WhatsApp, "01001234567", "a", 0, clock.UtcNow, ["a", "b"]); stuck.AssignId(9901);
var smsOnly = OutboundMessage.QueueAlert(78, MessageChannel.WhatsApp, "01001234567", "plain text", 0, clock.UtcNow, ["a", "b"]); smsOnly.AssignId(9902);
var mine = OutboundMessage.QueueAlert(owner.TenantId, MessageChannel.WhatsApp, "01001234567", "c", 0, clock.UtcNow, ["c", "d"]); mine.AssignId(9903);
db.Messages.AddRange([stuck, smsOnly, mine]);
await Send(new SendQueuedMessagesCommand());
Check("no provider at all: that pharmacy's message waits 30 minutes; the next pharmacy's goes on WhatsApp with its values",
    (stuck.Status, stuck.NextAttemptAtUtc, mine.Status, db.SentLog.Single(x => x.Body == "c").Values.Count), (MessageStatus.Queued, (DateTime?)clock.UtcNow.AddMinutes(30), MessageStatus.Sent, 2));
Check("INT-03 no WhatsApp but SMS connected: it goes by SMS", (smsOnly.Channel, smsOnly.LastError), (MessageChannel.Sms, "WhatsApp failed (WhatsApp is not connected); sent by SMS"));
await Send(new SendQueuedMessagesCommand());
Check("...on the next run, as plain text, and the note stays", (smsOnly.Status, db.SentLog.Any(x => x.Channel == MessageChannel.Sms && x.Body == "plain text"), smsOnly.LastError!.StartsWith("WhatsApp failed")),
    (MessageStatus.Sent, true, true));
db.MessageOutcome = MessageOutcome.NotConfigured; db.NoProviderTenants.Clear(); db.SmsOnlyTenants.Clear(); stuck.Cancel();
// INT-11: connecting WhatsApp
me.Become(owner);
Check("WhatsApp needs its phone number id and token", (await Send(new ConfigureIntegrationCommand(IntegrationType.WhatsApp, "Meta Cloud API",
    new Dictionary<string, string> { ["phoneNumberId"] = "1055" }))).Error.Message, "Meta Cloud API needs: accessToken.");
Check("only providers with an adapter", (await Send(new ConfigureIntegrationCommand(IntegrationType.Sms, "Victory Link",
    new Dictionary<string, string> { ["username"] = "a" }))).Error.Code, "Integration.Provider");
Check("unknown credential fields are refused", (await Send(new ConfigureIntegrationCommand(IntegrationType.WhatsApp, "meta cloud api",
    new Dictionary<string, string> { ["phoneNumberId"] = "1055", ["accessToken"] = "EAA", ["apiKey"] = "x" }))).Error.Message, "Unknown field(s) for Meta Cloud API: apiKey.");
var otherPharmacy = Integration.Track(500, IntegrationType.WhatsApp, clock.UtcNow);
otherPharmacy.Configure("Meta Cloud API", "enc:", ["accessToken", "phoneNumberId"], true, clock.UtcNow, "2000"); db.IntegrationRows.Add(otherPharmacy);
Check("one pharmacy per WhatsApp number", (await Send(new ConfigureIntegrationCommand(IntegrationType.WhatsApp, "Meta Cloud API",
    new Dictionary<string, string> { ["phoneNumberId"] = "2000", ["accessToken"] = "EAA" }))).Error.Code, "Integration.External");
await Send(new ConfigureIntegrationCommand(IntegrationType.WhatsApp, "meta cloud api", new Dictionary<string, string> { ["phoneNumberId"] = "1055", ["accessToken"] = "EAAtoken", ["language"] = "en" }));
var waRow = db.IntegrationRows.Single(i => i.TenantId == owner.TenantId && i.Type == IntegrationType.WhatsApp);
Check("connected: the number id routes Meta's webhooks; the provider name is the catalogue's", (waRow.ExternalId, waRow.Provider, waRow.ProtectedCredentials!.Contains("EAAtoken")),
    ("1055", "Meta Cloud API", false));
// ONL-03: a customer's message reaches its pharmacy
me.IsAuthenticated = false;
db.WhatsAppMedia["media-1"] = new RxSuite.Application.Features.Online.UploadedImage("image/jpeg", [1, 2, 3]);
var incoming = (await Send(new PrepareIncomingWhatsAppQuery("1055", "media-1"))).Value;
Check("ONL-03 the number written to names the pharmacy; the photo is fetched with its access", (incoming.TenantId, incoming.Image!.ContentType), (owner.TenantId, "image/jpeg"));
Check("a number no pharmacy connected is ignored", (await Send(new PrepareIncomingWhatsAppQuery("9999", null))).Error.Code, "WhatsApp.Number");
me.Become(owner);

// The adapters themselves, against a fake Meta and a fake SMS Misr
var msgOptions = new RxSuite.Infrastructure.Messaging.MessagingOptions();
var phone = RxSuite.Infrastructure.Messaging.PhoneNumbers.ToInternational;
Check("numbers in international form (Arabic digits too)", (phone("01001234567"), phone("+20 100 123 4567"), phone("00201001234567"), phone("٠١٠٠١٢٣٤٥٦٧")), ("201001234567", "201001234567", "201001234567", "201001234567"));
var cleaned = RxSuite.Infrastructure.Messaging.WhatsAppCloudClient.Clean(["line one\nline two", "a     b", "", new string('x', 2000)]);
Check("template values: no line breaks or long space runs (Meta refuses them), never empty, under the length limit",
    (cleaned[0], cleaned[1], cleaned[2], cleaned.Sum(v => v.Length) <= 900, cleaned[3].EndsWith("…")), ("line one - line two", "a b", "-", true, true));
var metaHttp = new FakeHttp();
var waClient = new RxSuite.Infrastructure.Messaging.WhatsAppCloudClient(new HttpClient(metaHttp), msgOptions);
var waAccount = new RxSuite.Infrastructure.Messaging.WhatsAppAccount("1055", "EAAtoken", "ar", false);
metaHttp.Answer(System.Net.HttpStatusCode.OK, """{"messaging_product":"whatsapp","contacts":[{"input":"201001234567","wa_id":"201001234567"}],"messages":[{"id":"wamid.HBgM","message_status":"accepted"}]}""");
var waSent = await waClient.SendTemplateAsync(waAccount, "01001234567", WhatsAppTemplates.StaffAlert, ["Low stock", "Main: 3 items\nreorder"], ct);
var waCall = metaHttp.Calls.Single();
using (var sentJson = System.Text.Json.JsonDocument.Parse(waCall.Body))
{
    var t = sentJson.RootElement.GetProperty("template");
    Check("INT-02 one POST to /v26.0/{phone number id}/messages with the pharmacy's token: the template, its language, its values",
        (waCall.Uri.ToString(), waCall.Authorization, sentJson.RootElement.GetProperty("to").GetString(), t.GetProperty("name").GetString(), t.GetProperty("language").GetProperty("code").GetString(),
         t.GetProperty("components")[0].GetProperty("parameters")[1].GetProperty("text").GetString()),
        ("https://graph.facebook.com/v26.0/1055/messages", "Bearer EAAtoken", "201001234567", "rx_staff_alert", "ar", "Main: 3 items - reorder"));
}
Check("accepted: WhatsApp's message id is kept for its status reports", (waSent.Outcome, waSent.ProviderMessageId), (MessageOutcome.Sent, "wamid.HBgM"));
metaHttp.Answer(System.Net.HttpStatusCode.BadRequest, """{"error":{"message":"(#132000) Number of parameters does not match the expected number of params","type":"OAuthException","code":132000,"error_data":{"messaging_product":"whatsapp","details":"body: number of localizable_params (1) does not match the expected number of params (2)"}}}""");
var waRefused = await waClient.SendTemplateAsync(waAccount, "01001234567", WhatsAppTemplates.StaffAlert, ["x", "y"], ct);
Check("refused: Meta's code and reason reach the log (and the SMS fallback starts)", (waRefused.Outcome, waRefused.Error!.StartsWith("WhatsApp 132000: (#132000) Number of parameters")), (MessageOutcome.Failed, true));
// ONL-03: fetching the customer's photo
metaHttp.Calls.Clear();
metaHttp.Answer(System.Net.HttpStatusCode.OK, """{"url":"https://lookaside.fbsbx.com/whatsapp_business/attachments/?mid=1","mime_type":"image/jpeg","file_size":3,"id":"m1"}""")
        .Answer(System.Net.HttpStatusCode.OK, "abc", "image/jpeg");
var photo = await waClient.DownloadMediaAsync(waAccount, "m1", 5_000_000, ct);
Check("the photo: media id -> Meta's short-lived URL -> the bytes, both with the token", (photo?.ContentType, photo?.Content.Length, metaHttp.Calls[1].Uri.Host, metaHttp.Calls.All(c => c.Authorization == "Bearer EAAtoken")),
    ("image/jpeg", (int?)3, "lookaside.fbsbx.com", true));
metaHttp.Answer(System.Net.HttpStatusCode.OK, """{"url":"https://evil.example.com/x","mime_type":"image/jpeg","file_size":3}""");
Check("the token is never sent to a host that is not Meta's", (await waClient.DownloadMediaAsync(waAccount, "m2", 5_000_000, ct)) is null && metaHttp.Calls.Count == 3, true);
metaHttp.Answer(System.Net.HttpStatusCode.OK, """{"url":"https://lookaside.fbsbx.com/a","mime_type":"audio/ogg","file_size":3}""");
Check("only images (a voice note is left on WhatsApp)", await waClient.DownloadMediaAsync(waAccount, "m3", 5_000_000, ct) is null, true);
metaHttp.Answer(System.Net.HttpStatusCode.OK, """{"url":"https://lookaside.fbsbx.com/a","mime_type":"image/png","file_size":9000000}""");
Check("not over the image size limit", await waClient.DownloadMediaAsync(waAccount, "m4", 5_000_000, ct) is null, true);
// INT-03: SMS Misr
var smsHttp = new FakeHttp();
var smsClient = new RxSuite.Infrastructure.Messaging.SmsMisrClient(new HttpClient(smsHttp), msgOptions);
var smsAccount = new RxSuite.Infrastructure.Messaging.SmsAccount("rxuser", "pw", "SENDERTOKEN", "2", false);
smsHttp.Answer(System.Net.HttpStatusCode.OK, """{"code":"1901","SMSID":"7781","Cost":"1"}""");
var smsSent = await smsClient.SendAsync(smsAccount, "01001234567", "طلبك جاهز", ct);
var smsForm = System.Web.HttpUtility.ParseQueryString(smsHttp.Calls.Single().Body);
Check("INT-03 SMS Misr: one form POST with the account, the number, Arabic as Arabic; code 1901 is accepted",
    (smsHttp.Calls[0].Uri.ToString(), smsHttp.Calls[0].ContentType, smsForm["username"], smsForm["sender"], smsForm["mobile"], smsForm["language"], smsForm["environment"], smsForm["message"], smsSent.Outcome, smsSent.ProviderMessageId),
    ("https://smsmisr.com/api/SMS/", "application/x-www-form-urlencoded", "rxuser", "SENDERTOKEN", "201001234567", "2", "2", "طلبك جاهز", MessageOutcome.Sent, "7781"));
smsHttp.Answer(System.Net.HttpStatusCode.OK, """{"code":"1903"}""");
var smsRefused = await smsClient.SendAsync(smsAccount, "01001234567", "Your order is ready", ct);
Check("any other code is a failure, named; English goes as English", (smsRefused.Outcome, smsRefused.Error, System.Web.HttpUtility.ParseQueryString(smsHttp.Calls[1].Body)["language"]),
    (MessageOutcome.Failed, "SMS Misr code 1903", "1"));
// Which account a pharmacy sends from
var sharedOptions = new RxSuite.Infrastructure.Messaging.MessagingOptions { WhatsApp = new() { SharedPhoneNumberId = "SHARED", SharedAccessToken = "EAAshared" } };
var routeHttp = new FakeHttp();
var accounts = new RxSuite.Infrastructure.Messaging.MessagingAccounts(db, db, sharedOptions);
var routed = new RxSuite.Infrastructure.Messaging.ProviderMessageGateway(accounts,
    new RxSuite.Infrastructure.Messaging.WhatsAppCloudClient(new HttpClient(routeHttp), sharedOptions), new RxSuite.Infrastructure.Messaging.SmsMisrClient(new HttpClient(routeHttp), sharedOptions));
routeHttp.Answer(System.Net.HttpStatusCode.OK, """{"messages":[{"id":"wamid.own"}]}""").Answer(System.Net.HttpStatusCode.OK, """{"messages":[{"id":"wamid.shared"}]}""");
await routed.SendAsync(OutboundMessage.QueueAlert(owner.TenantId, MessageChannel.WhatsApp, "01001234567", "t", 0, clock.UtcNow, ["t", "u"]), ct);
await routed.SendAsync(OutboundMessage.QueueAlert(321, MessageChannel.WhatsApp, "01001234567", "t", 0, clock.UtcNow, ["t", "u"]), ct);
Check("a pharmacy's own number and token (decrypted only here), its language; one without its own uses RxSuite's shared number",
    (routeHttp.Calls[0].Uri.AbsolutePath, routeHttp.Calls[0].Authorization, routeHttp.Calls[0].Body.Contains("\"code\":\"en\""), routeHttp.Calls[1].Uri.AbsolutePath, routeHttp.Calls[1].Authorization),
    ("/v26.0/1055/messages", "Bearer EAAtoken", true, "/v26.0/SHARED/messages", "Bearer EAAshared"));
Check("no SMS account and no shared one: not configured", (await routed.SendAsync(OutboundMessage.QueueAlert(321, MessageChannel.Sms, "01001234567", "t", 0, clock.UtcNow), ct)).Outcome, MessageOutcome.NotConfigured);
await Send(new ConfigureIntegrationCommand(IntegrationType.WhatsApp, "Meta Cloud API", new Dictionary<string, string>(), Enabled: false));
var afterOff = new RxSuite.Infrastructure.Messaging.ProviderMessageGateway(new RxSuite.Infrastructure.Messaging.MessagingAccounts(db, db, sharedOptions),
    new RxSuite.Infrastructure.Messaging.WhatsAppCloudClient(new HttpClient(routeHttp), sharedOptions), new RxSuite.Infrastructure.Messaging.SmsMisrClient(new HttpClient(routeHttp), sharedOptions));
Check("a pharmacy that switched WhatsApp off sends none (not even on the shared number)", await afterOff.IsConfiguredAsync(owner.TenantId, MessageChannel.WhatsApp, ct), false);
// Meta's webhook: signature and reading
var hookBody = System.Text.Encoding.UTF8.GetBytes("""
{"object":"whatsapp_business_account","entry":[{"id":"WABA","changes":[{"field":"messages","value":{"messaging_product":"whatsapp",
 "metadata":{"display_phone_number":"201000000000","phone_number_id":"1055"},
 "contacts":[{"profile":{"name":"Mona"},"wa_id":"201011111111"}],
 "messages":[{"from":"201011111111","id":"wamid.in1","timestamp":"1765100000","type":"text","text":{"body":"عايزة بنادول"}},
             {"from":"201011111111","id":"wamid.in2","timestamp":"1765100001","type":"image","image":{"id":"MEDIA9","mime_type":"image/jpeg","caption":"الروشتة"}},
             {"from":"201011111111","id":"wamid.in3","timestamp":"1765100002","type":"audio","audio":{"id":"A1"}}],
 "statuses":[{"id":"wamid.A","status":"delivered","timestamp":"1765100100","recipient_id":"201001234567"},
             {"id":"wamid.B","status":"failed","timestamp":"1765100101","recipient_id":"201001234567","errors":[{"code":131026,"title":"Message undeliverable","message":"Message undeliverable","error_data":{"details":"Receiver is incapable of receiving this message"}}]},
             {"id":"wamid.C","status":"played","timestamp":"1765100102"}]}}]}]}
""");
var appSecret = "app-secret-1";
var goodSig = RxSuite.Infrastructure.Messaging.MetaWebhook.Sign(hookBody, appSecret);
Check("Meta's signature: HMAC-SHA256 of the exact bytes with the app secret; a wrong secret, a changed byte or no header fails",
    (RxSuite.Infrastructure.Messaging.MetaWebhook.IsSignatureValid(hookBody, goodSig, appSecret), RxSuite.Infrastructure.Messaging.MetaWebhook.IsSignatureValid(hookBody, goodSig, "other"),
     RxSuite.Infrastructure.Messaging.MetaWebhook.IsSignatureValid(hookBody.Append((byte)' ').ToArray(), goodSig, appSecret), RxSuite.Infrastructure.Messaging.MetaWebhook.IsSignatureValid(hookBody, null, appSecret),
     RxSuite.Infrastructure.Messaging.MetaWebhook.IsSignatureValid(hookBody, goodSig, "")),
    (true, false, false, false, false));
var parsed = RxSuite.Infrastructure.Messaging.MetaWebhook.Parse(hookBody);
Check("statuses read (an unknown kind skipped), with Meta's reason for a failure",
    (parsed.Statuses.Count, parsed.Statuses[0].Status, parsed.Statuses[0].AtUtc, parsed.Statuses[1].Error),
    (2, ProviderStatus.Delivered, DateTimeOffset.FromUnixTimeSeconds(1765100100).UtcDateTime, "131026: Message undeliverable (Receiver is incapable of receiving this message)"));
Check("customers' messages: text, a photo with its caption, and a voice note flagged for the pharmacist; the sender's WhatsApp name",
    (parsed.Messages.Count, parsed.Messages[0].Text, parsed.Messages[1].MediaId, parsed.Messages[1].Text, parsed.Messages[2].Text!.StartsWith("[audio message"), parsed.Messages[0].Name, parsed.Messages[0].PhoneNumberId),
    (3, "عايزة بنادول", "MEDIA9", "الروشتة", true, "Mona", "1055"));

// ---- ETA lifecycle (Figure 15)
me.Become(owner);
Check("gateway down: nothing answered", (await Send(new SubmitQueuedEtaDocumentsCommand())).Value, 0); Check("attempt counted, still queued", (db.Docs[0].Status, db.Docs[0].Attempts), (EtaDocumentStatus.Queued, 1));
gateway.Next = EtaOutcome.Rejected; var total = db.Docs.Count; Check("all rejected", (await Send(new SubmitQueuedEtaDocumentsCommand())).Value, total);
Check("invalid keeps errors", (db.Docs[0].Status, db.Docs[0].Errors), (EtaDocumentStatus.Invalid, "no tax code"));
Check("resubmit (AC-ACC-1)", (await Send(new ResubmitEtaDocumentCommand(db.Docs[0].Id))).IsSuccess, true);
gateway.Next = EtaOutcome.Accepted; await Send(new SubmitQueuedEtaDocumentsCommand());
Check("valid with UUID", (db.Docs[0].Status, db.Docs[0].Uuid), (EtaDocumentStatus.Valid, "UUID-1"));
Check("valid cannot be requeued (BR-ACC-2)", await Throws(new ResubmitEtaDocumentCommand(db.Docs[0].Id)), "DomainException: An ETA document cannot go from Valid to ");
// ---- subscription life cycle (BR-SUB-3/4, AC-SUB-2)
clock.UtcNow = new DateTime(2026, 11, 27, 3, 0, 0, DateTimeKind.Utc);
await Send(new RefreshSubscriptionStatusesCommand()); Check("trial over -> grace", db.Tenants[0].Status, TenantStatus.Grace);
Check("grace can still sell-side write", (await Send(new AddBranchCommand("W2", "", BranchType.Warehouse, ""))).IsSuccess, true);
clock.UtcNow = new DateTime(2026, 12, 4, 3, 0, 0, DateTimeKind.Utc);
await Send(new RefreshSubscriptionStatusesCommand()); Check("grace over -> read-only", db.Tenants[0].Status, TenantStatus.ReadOnly);
Check("read-only blocks commands", (await Send(new AddBranchCommand("W3", "", BranchType.Warehouse, ""))).Error.Code, "Tenant.ReadOnly");
Check("read-only can still read", (await Send(new GetBranchesQuery())).IsSuccess, true);
Check("wrong amount refused", (await Send(new RecordSubscriptionPaymentCommand(1, "PRO", BillingCycle.Yearly, 2, 1800, "Card", "G1"))).Error.Code, "Subscription.AmountMismatch");
var paid = await Send(new RecordSubscriptionPaymentCommand(1, "PRO", BillingCycle.Yearly, 2, 18000, "Card", "G1"));
Check("yearly = 10 x monthly x 2 branches, renews +1y", paid.Value, new DateOnly(2027, 12, 4)); Check("active again", db.Tenants[0].Status, TenantStatus.Active);
Check("basic plan max 1 branch", await Throws(new RecordSubscriptionPaymentCommand(1, "BASIC", BillingCycle.Monthly, 2, 1000, "Card", "G2")), "DomainException: The Basic plan allows at most 1 branch(e");
// nightly quarantine (AC-INV-1)
clock.UtcNow = new DateTime(2027, 4, 1, 3, 0, 0, DateTimeKind.Utc);
Check("expired batches quarantined", (await Send(new QuarantineExpiredBatchesCommand())).Value, 1);
Check("plans listed publicly", (await Send(new GetPlansQuery())).Value.First(p => p.Code == "PRO").YearlyPricePerBranch, 9000m);
Console.WriteLine(fails == 0 ? $"ALL {n} PASS" : $"{fails} of {n} FAILED"); return fails;

static string Throws2(Action a) { try { a(); return "no throw"; } catch (DomainException e) { return e.Message; } }
