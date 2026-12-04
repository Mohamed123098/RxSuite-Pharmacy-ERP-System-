using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Customers;
using RxSuite.Application.Features.Inventory;
using RxSuite.Application.Features.Forecasting;
using RxSuite.Application.Features.Integrations;
using RxSuite.Application.Features.Platform;
using RxSuite.Application.Features.Reports;
using RxSuite.Application.Features.Tax;

namespace RxSuite.Api.BackgroundJobs;

// Work that no user triggers. Each run opens its own dependency-injection scope (its own
// database session) and sends an ordinary command through the dispatcher, so the rules live
// in the Application layer like everything else. Turn the jobs off with "Jobs:Enabled": false.

#region Base class (design pattern: Template Method)

/// <summary>
/// TEMPLATE METHOD. Owns the loop, the scope and the error handling; a job only says how often
/// it runs and what it does. One failed run is logged and the next run goes ahead.
/// </summary>
internal abstract class PeriodicJob(IServiceScopeFactory scopes, ILogger logger, TimeSpan interval) : BackgroundService
{
    protected abstract Task RunAsync(IDispatcher dispatcher, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await RunAsync(scope.ServiceProvider.GetRequiredService<IDispatcher>(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Background job {Job} failed", GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

#endregion

#region Nightly jobs

/// <summary>
/// Once a day (checked hourly, so a restart never skips a day):
/// - subscriptions: trial or paid period over -> Grace, grace over -> ReadOnly (BR-SUB-4);
/// - stock: expired batches go to quarantine (INV-08, AC-INV-1);
/// - loyalty: points past their expiry date are written off (CRM-04);
/// - forecasting: each branch's demand forecast and reorder suggestions are refreshed (AI-01, AI-03);
/// - alerts: low stock and near expiry per branch, on the channels each user chose (INT-01).
/// </summary>
internal sealed class NightlyJobsService(IServiceScopeFactory scopes, ILogger<NightlyJobsService> logger, IClock clock)
    : PeriodicJob(scopes, logger, TimeSpan.FromHours(1))
{
    private DateOnly? _lastRun;

    protected override async Task RunAsync(IDispatcher dispatcher, CancellationToken ct)
    {
        if (_lastRun == clock.Today) return;

        var tenants = await dispatcher.SendAsync(new RefreshSubscriptionStatusesCommand(), ct);
        var batches = await dispatcher.SendAsync(new QuarantineExpiredBatchesCommand(), ct);
        var points = await dispatcher.SendAsync(new ExpireLoyaltyPointsCommand(), ct);
        var forecasts = await dispatcher.SendAsync(new RunDueForecastsCommand(), ct);   // BRD 8.15: forecasts and reorder suggestions
        await dispatcher.SendAsync(new RaiseStockAlertsCommand(), ct);   // INT-01: the morning low-stock and near-expiry alerts

        logger.LogInformation("Nightly jobs: {Tenants} tenant status change(s), {Batches} batch(es) quarantined, {Points} point(s) expired, {Branches} branch forecast(s)",
            tenants.IsSuccess ? tenants.Value : 0, batches.IsSuccess ? batches.Value : 0, points.IsSuccess ? points.Value : 0,
            forecasts.IsSuccess ? forecasts.Value : 0);
        _lastRun = clock.Today;
    }
}

#endregion

#region ETA submission

/// <summary>Every 30 seconds: send the queued tax documents to ETA (ACC-03, ACC-07).</summary>
internal sealed class EtaSubmissionService(IServiceScopeFactory scopes, ILogger<EtaSubmissionService> logger)
    : PeriodicJob(scopes, logger, TimeSpan.FromSeconds(30))
{
    protected override Task RunAsync(IDispatcher dispatcher, CancellationToken ct) =>
        dispatcher.SendAsync(new SubmitQueuedEtaDocumentsCommand(), ct);
}

#endregion

#region Customer messages

/// <summary>
/// Every minute: due refill reminders become messages (CRM-05, AC-CRM-1), due report schedules become
/// messages to staff (REP-08, AC-REP-1), then the queue is sent: customer messages within the allowed
/// Cairo hours, reports and alerts at any hour, WhatsApp failures again by SMS (INT-03). Without a provider
/// the messages wait in the queue. Then the due webhook deliveries go out (INT-09).
/// </summary>
internal sealed class CustomerMessagingService(IServiceScopeFactory scopes, ILogger<CustomerMessagingService> logger)
    : PeriodicJob(scopes, logger, TimeSpan.FromMinutes(1))
{
    protected override async Task RunAsync(IDispatcher dispatcher, CancellationToken ct)
    {
        await dispatcher.SendAsync(new QueueDueRefillRemindersCommand(), ct);
        await dispatcher.SendAsync(new RunDueReportSchedulesCommand(), ct);
        await dispatcher.SendAsync(new SendQueuedMessagesCommand(), ct);
        await dispatcher.SendAsync(new SendDueWebhooksCommand(), ct);   // INT-09: signed deliveries, retried with growing waits
    }
}

#endregion
