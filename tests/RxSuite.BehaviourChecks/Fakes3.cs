using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Transfers;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Inventory;
using RxSuite.Domain.Transfers;

// In-memory stand-ins for the BRD 8.8 repositories.
partial class Db : ITransferRepository, IBranchItemSettingRepository, IBranchReportRepository
{
    public List<Transfer> Transfers = new(); public List<BranchItemSetting> BranchSettings = new();
    public Task<int> AddAsync(Transfer t, CancellationToken ct) { t.AssignId(Transfers.Count + 1); Transfers.Add(t); return Task.FromResult(t.Id); }
    Task<Transfer?> ITransferRepository.GetByIdAsync(int id, CancellationToken ct) => Task.FromResult(Transfers.FirstOrDefault(t => t.Id == id && t.TenantId == Me.TenantId));
    public Task UpdateAsync(Transfer t, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<TransferSummaryDto>> GetListAsync(int? b, TransferStatus? s, CancellationToken ct) => Task.FromResult<IReadOnlyList<TransferSummaryDto>>(
        Transfers.Where(t => (b is null || t.FromBranchId == b || t.ToBranchId == b) && (s is null || t.Status == s))
            .Select(t => new TransferSummaryDto { Id = t.Id, FromBranchId = t.FromBranchId, ToBranchId = t.ToBranchId, Status = t.Status, TotalShortage = t.Batches.Where(x => x.QuantityReceived is not null).Sum(x => x.Shortage) }).ToList());
    public Task<int> ReceiveTransferBatchAsync(int br, int item, string no, DateOnly exp, int qty, decimal cost, int transferId, CancellationToken ct) {
        var id = ReceiveBatchAsync(br, item, no, exp, qty, cost, 0, ct).Result; Moves.Add(new StockMovement(id, qty, MovementType.TransferIn, "Transfer", transferId)); return Task.FromResult(id); }
    public Task SaveAsync(BranchItemSetting s, CancellationToken ct) { BranchSettings.RemoveAll(x => x.BranchId == s.BranchId && x.ItemId == s.ItemId); BranchSettings.Add(s); return Task.CompletedTask; }
    Task<IReadOnlyList<BranchItemSetting>> IBranchItemSettingRepository.GetAsync(int b, IEnumerable<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<BranchItemSetting>>(BranchSettings.Where(s => s.BranchId == b && ids.Contains(s.ItemId)).ToList());
    public Task<(IReadOnlyList<StockMatrixRow> Batches, IReadOnlyList<InTransitRow> InTransit)> GetStockMatrixAsync(string term, CancellationToken ct) {
        var items = Items.Where(i => i.TenantId == Me.TenantId && (i.Code.StartsWith(term) || i.NameEn.Contains(term))).Select(i => i.Id).ToHashSet();
        IReadOnlyList<StockMatrixRow> rows = Batches.Where(b => items.Contains(b.ItemId) && b.Quantity > 0).Select(b => new StockMatrixRow { ItemId = b.ItemId, ItemName = Items.First(i => i.Id == b.ItemId).DisplayName, BranchId = b.BranchId, BranchName = "B" + b.BranchId, BatchNumber = b.BatchNumber, ExpiryDate = b.ExpiryDate, Quantity = b.Quantity, Status = b.Status }).ToList();
        IReadOnlyList<InTransitRow> transit = Transfers.Where(t => t.Status == TransferStatus.InTransit).SelectMany(t => t.Batches.Select(x => new InTransitRow { ItemId = t.Lines.First(l => l.LineNumber == x.LineNumber).ItemId, ToBranchId = t.ToBranchId, Quantity = x.QuantitySent })).Where(r => items.Contains(r.ItemId)).ToList();
        return Task.FromResult((rows, transit)); }
    public Task<IReadOnlyList<RebalancingSuggestionDto>> GetRebalancingSuggestionsAsync(DateOnly t, DateOnly u, int w, CancellationToken ct) => Task.FromResult<IReadOnlyList<RebalancingSuggestionDto>>(new List<RebalancingSuggestionDto>());
    public Task<IReadOnlyList<BranchPerformanceDto>> GetBranchPerformanceAsync(DateOnly f, DateOnly t, CancellationToken ct) => Task.FromResult<IReadOnlyList<BranchPerformanceDto>>(new List<BranchPerformanceDto> { new() { BranchId = 1, SalesTotal = 1140, VatTotal = 140, CostOfSales = 500, StockValue = 3000, Days = 30 } });
}
