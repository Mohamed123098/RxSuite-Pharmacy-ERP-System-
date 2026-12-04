using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Integrations;

namespace RxSuite.Application.Features.Integrations;

// USE CASES (BRD 8.16 INT-09): the public API's read endpoints for a chain's own systems: items, stock,
// sales, customers (contact details only) and online orders, paged. Each needs its scope.

#region Paging

internal static class Paging
{
    public const int MaxPageSize = 500;

    public static Result<(int Skip, int Take)> Of(PageRequest? p)
    {
        var page = p ?? new PageRequest();
        if (page.Page < 1 || page.PageSize is < 1 or > MaxPageSize)
            return Error.Validation("Api.Page", $"page starts at 1; pageSize is 1 to {MaxPageSize}.");
        return ((page.Page - 1) * page.PageSize, page.PageSize + 1);   // one extra row says whether there is a next page
    }

    public static Page<T> Make<T>(PageRequest? p, IReadOnlyList<T> rows)
    {
        var page = p ?? new PageRequest();
        return new Page<T>(page.Page, page.PageSize, rows.Count > page.PageSize, rows.Take(page.PageSize).ToList());
    }

    public static Result<(DateTime From, DateTime To)> Window(DateTime? from, DateTime? to, DateTime nowUtc)
    {
        var end = to ?? nowUtc;
        var start = from ?? end.AddDays(-1);
        return end <= start || end - start > TimeSpan.FromDays(31)
            ? Error.Validation("Api.Window", "from must be before to, at most 31 days apart.")
            : (start, end);
    }
}

#endregion

#region Queries

[ApiClientRequest, RequiresPermission("api." + ApiScopes.Items)]
public sealed record ApiGetItemsQuery(PageRequest? Page = null) : IQuery<Page<ApiItem>>;

internal sealed class ApiGetItemsHandler(IPublicApiRepository api) : IRequestHandler<ApiGetItemsQuery, Page<ApiItem>>
{
    public async Task<Result<Page<ApiItem>>> HandleAsync(ApiGetItemsQuery q, CancellationToken ct)
    {
        var p = Paging.Of(q.Page);
        return p.IsFailure ? p.Error : Paging.Make(q.Page, await api.GetItemsAsync(null, p.Value.Skip, p.Value.Take, ct));
    }
}

[ApiClientRequest, RequiresPermission("api." + ApiScopes.Stock)]
public sealed record ApiGetStockQuery(int? BranchId = null, PageRequest? Page = null) : IQuery<Page<ApiStock>>;

internal sealed class ApiGetStockHandler(IPublicApiRepository api, IClock clock) : IRequestHandler<ApiGetStockQuery, Page<ApiStock>>
{
    public async Task<Result<Page<ApiStock>>> HandleAsync(ApiGetStockQuery q, CancellationToken ct)
    {
        var p = Paging.Of(q.Page);
        return p.IsFailure ? p.Error : Paging.Make(q.Page, await api.GetStockAsync(q.BranchId, CairoTime.DateOf(clock.UtcNow), p.Value.Skip, p.Value.Take, ct));
    }
}

[ApiClientRequest, RequiresPermission("api." + ApiScopes.Sales)]
public sealed record ApiGetSalesQuery(DateTime? FromUtc = null, DateTime? ToUtc = null, int? BranchId = null, PageRequest? Page = null) : IQuery<Page<ApiSale>>;

internal sealed class ApiGetSalesHandler(IPublicApiRepository api, IClock clock) : IRequestHandler<ApiGetSalesQuery, Page<ApiSale>>
{
    public async Task<Result<Page<ApiSale>>> HandleAsync(ApiGetSalesQuery q, CancellationToken ct)
    {
        var p = Paging.Of(q.Page);
        if (p.IsFailure) return p.Error;
        var w = Paging.Window(q.FromUtc, q.ToUtc, clock.UtcNow);
        return w.IsFailure ? w.Error : Paging.Make(q.Page, await api.GetSalesAsync(w.Value.From, w.Value.To, q.BranchId, p.Value.Skip, p.Value.Take, ct));
    }
}

[ApiClientRequest, RequiresPermission("api." + ApiScopes.Customers)]
public sealed record ApiGetCustomersQuery(DateTime? CreatedSinceUtc = null, PageRequest? Page = null) : IQuery<Page<ApiCustomer>>;

internal sealed class ApiGetCustomersHandler(IPublicApiRepository api) : IRequestHandler<ApiGetCustomersQuery, Page<ApiCustomer>>
{
    public async Task<Result<Page<ApiCustomer>>> HandleAsync(ApiGetCustomersQuery q, CancellationToken ct)
    {
        var p = Paging.Of(q.Page);
        return p.IsFailure ? p.Error : Paging.Make(q.Page, await api.GetCustomersAsync(q.CreatedSinceUtc, p.Value.Skip, p.Value.Take, ct));
    }
}

[ApiClientRequest, RequiresPermission("api." + ApiScopes.Orders)]
public sealed record ApiGetOrdersQuery(DateTime? FromUtc = null, DateTime? ToUtc = null, PageRequest? Page = null) : IQuery<Page<ApiOrder>>;

internal sealed class ApiGetOrdersHandler(IPublicApiRepository api, IClock clock) : IRequestHandler<ApiGetOrdersQuery, Page<ApiOrder>>
{
    public async Task<Result<Page<ApiOrder>>> HandleAsync(ApiGetOrdersQuery q, CancellationToken ct)
    {
        var p = Paging.Of(q.Page);
        if (p.IsFailure) return p.Error;
        var w = Paging.Window(q.FromUtc, q.ToUtc, clock.UtcNow);
        return w.IsFailure ? w.Error : Paging.Make(q.Page, await api.GetOrdersAsync(w.Value.From, w.Value.To, p.Value.Skip, p.Value.Take, ct));
    }
}

#endregion
