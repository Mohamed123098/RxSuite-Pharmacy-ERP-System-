using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Purchasing;
using RxSuite.Domain.Common;
using RxSuite.Domain.Forecasting;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Purchasing;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Forecasting;

// USE CASES (BRD 8.15 AI-03, AI-06, BR-AI-2, AC-AI-1): the clerk opens the suggestions, accepts, edits or
// rejects each, and turns the accepted ones into purchase orders (one per supplier), which then follow
// the normal approval (PUR-04). Nothing is ordered without a user.

#region Query: the suggestions (AC-AI-1)

[RequiresPermission(Permissions.AiSuggestions)]
public sealed record GetReorderSuggestionsQuery(int BranchId, bool OpenOnly = true, bool Arabic = true) : IQuery<SuggestionListDto>;

internal sealed class GetReorderSuggestionsHandler(IForecastRepository repo, ICurrentUser currentUser)
    : IRequestHandler<GetReorderSuggestionsQuery, SuggestionListDto>
{
    public async Task<Result<SuggestionListDto>> HandleAsync(GetReorderSuggestionsQuery q, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(q.BranchId)) return Errors.BranchNotAllowed;
        var list = (await repo.GetSuggestionsAsync(q.BranchId, q.OpenOnly, ct)).Select(s => SuggestionDto.From(s, q.Arabic))
            .OrderByDescending(s => s.Value).ToList();
        return new SuggestionListDto(q.BranchId, await repo.GetLastRunAsync(q.BranchId, ct), list,
            list.Where(s => s.Status == SuggestionStatus.Pending).Sum(s => s.Value));
    }
}

#endregion

#region Command: decide (AI-06)

public enum SuggestionAction : byte { Accept = 1, Edit = 2, Reject = 3 }

/// <param name="Boxes">For Edit: the boxes to order.</param>
/// <param name="SupplierId">Optional: order from another supplier than suggested.</param>
public sealed record SuggestionDecision(int SuggestionId, SuggestionAction Action, int? Boxes = null, string? Note = null, int? SupplierId = null);

[RequiresPermission(Permissions.AiSuggestions)]
public sealed record DecideSuggestionsCommand(IReadOnlyList<SuggestionDecision> Decisions) : ICommand<int>;

internal sealed class DecideSuggestionsHandler(IForecastRepository repo, ISupplierRepository suppliers, ICurrentUser currentUser, IClock clock)
    : IRequestHandler<DecideSuggestionsCommand, int>
{
    public async Task<Result<int>> HandleAsync(DecideSuggestionsCommand c, CancellationToken ct)
    {
        var decisions = c.Decisions ?? [];
        if (decisions.Count == 0) return Error.Validation("Suggestion.None", "Decide at least one suggestion.");
        if (decisions.Select(d => d.SuggestionId).Distinct().Count() != decisions.Count)
            return Error.Validation("Suggestion.Twice", "Each suggestion is decided once.");

        var found = (await repo.GetSuggestionsByIdsAsync(decisions.Select(d => d.SuggestionId), ct)).ToDictionary(s => s.Id);
        foreach (var d in decisions)
        {
            if (!found.TryGetValue(d.SuggestionId, out var s) || !currentUser.CanAccessBranch(s.BranchId))
                return Errors.NotFound("ReorderSuggestion", d.SuggestionId);
            if (d.SupplierId is { } supplierId)
            {
                if ((await suppliers.GetByIdAsync(supplierId, ct)) is not { IsActive: true }) return Errors.NotFound("Supplier", supplierId);
                s.ChangeSupplier(supplierId, 0);
            }
            switch (d.Action)
            {
                case SuggestionAction.Accept: s.Accept(currentUser.UserId, clock.UtcNow); break;
                case SuggestionAction.Edit:
                    if (d.Boxes is null) return Error.Validation("Suggestion.Boxes", "Give the number of boxes to order.");
                    s.Edit(d.Boxes.Value, currentUser.UserId, d.Note, clock.UtcNow);
                    break;
                default: s.Reject(currentUser.UserId, d.Note, clock.UtcNow); break;
            }
        }

        await repo.UpdateSuggestionsAsync(found.Values, ct);
        return found.Count;
    }
}

#endregion

#region Command: order the accepted suggestions (BR-AI-2)

public sealed record SuggestedOrder(int PurchaseOrderId, int SupplierId, int Lines, decimal Total, PurchaseOrderStatus Status);

/// <summary>Turns the branch's accepted suggestions into purchase orders, one per supplier; they then need the usual approval.</summary>
[RequiresPermission(Permissions.PurchasingCreate)]
public sealed record OrderAcceptedSuggestionsCommand(int BranchId) : ICommand<IReadOnlyList<SuggestedOrder>>;

internal sealed class OrderAcceptedSuggestionsHandler(IForecastRepository repo, IPurchaseOrderRepository orders, ISupplierRepository suppliers,
    ICurrentUser currentUser, IAuditTrail audit, BusinessRules rules) : IRequestHandler<OrderAcceptedSuggestionsCommand, IReadOnlyList<SuggestedOrder>>
{
    public async Task<Result<IReadOnlyList<SuggestedOrder>>> HandleAsync(OrderAcceptedSuggestionsCommand c, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(c.BranchId)) return Errors.BranchNotAllowed;
        var accepted = (await repo.GetSuggestionsAsync(c.BranchId, true, ct)).Where(s => s.IsApproved).ToList();
        if (accepted.Count == 0) return Error.Validation("Suggestion.NoneAccepted", "Accept or edit at least one suggestion first.");
        if (accepted.FirstOrDefault(s => s.SupplierId is null) is { } noSupplier)
            return Error.Validation("Suggestion.Supplier", $"Choose the supplier of {noSupplier.ItemName} before ordering.");

        var created = new List<SuggestedOrder>();
        foreach (var group in accepted.GroupBy(s => s.SupplierId!.Value))
        {
            if ((await suppliers.GetByIdAsync(group.Key, ct)) is not { IsActive: true }) return Errors.NotFound("Supplier", group.Key);
            var order = PurchaseOrder.Create(currentUser.TenantId, group.Key, c.BranchId, currentUser.UserId, null,
                $"From reorder suggestions ({DemandForecaster.ModelVersion})",
                group.Select(s => PurchaseOrderLine.Create(s.ItemId, s.FinalBoxes!.Value, 0, s.UnitCost, 0)));
            order.Submit(rules.Purchasing.OrderApprovalLimit);
            var id = await orders.AddAsync(order, ct);
            foreach (var s in group) s.MarkOrdered(id);
            created.Add(new SuggestedOrder(id, group.Key, order.Lines.Count, order.Total, order.Status));
        }

        await repo.UpdateSuggestionsAsync(accepted, ct);
        await audit.RecordAsync("Forecasting", "SuggestionsOrdered", c.BranchId,
            newValue: string.Join(", ", created.Select(o => $"PO {o.PurchaseOrderId} ({o.Lines} line(s))")), branchId: c.BranchId, ct: ct);
        return created;
    }
}

#endregion

#region Command: a supplier's terms for an item (AI-03)

[RequiresPermission(Permissions.PurchasingCreate)]
public sealed record SetSupplierItemTermsCommand(int SupplierId, int ItemId, int LeadTimeDays, int MinOrderBoxes = 1, bool IsPreferred = true)
    : ICommand<Unit>;

internal sealed class SetSupplierItemTermsHandler(IForecastRepository repo, ISupplierRepository suppliers, IItemRepository items)
    : IRequestHandler<SetSupplierItemTermsCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(SetSupplierItemTermsCommand c, CancellationToken ct)
    {
        if (c.LeadTimeDays is < 0 or > 90) return Error.Validation("Terms.LeadTime", "Lead time is 0 to 90 days.");
        if (c.MinOrderBoxes is < 1 or > 10_000) return Error.Validation("Terms.Minimum", "The minimum order is 1 to 10,000 boxes.");
        if ((await suppliers.GetByIdAsync(c.SupplierId, ct)) is null) return Errors.NotFound("Supplier", c.SupplierId);
        if ((await items.GetByIdsAsync([c.ItemId], ct)).Count == 0) return Errors.NotFound("Item", c.ItemId);

        await repo.SetSupplierTermsAsync(c.SupplierId, c.ItemId, c.LeadTimeDays, c.MinOrderBoxes, c.IsPreferred, ct);
        return Unit.Value;
    }
}

#endregion
