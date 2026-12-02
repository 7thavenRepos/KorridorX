using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Services.Compliance;
using KorridorX.Services.Webhooks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace KorridorX.BackgroundJobs;

public sealed class SignaReconciliationWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptions<SignaOptions> _options;
    private readonly ILogger<SignaReconciliationWorker> _logger;

    public SignaReconciliationWorker(IServiceScopeFactory scopes, IOptions<SignaOptions> options,
        ILogger<SignaReconciliationWorker> logger)
    { _scopes = scopes; _options = options; _logger = logger; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var options = _options.Value;
            if (options.IsEnabled && options.ReconciliationEnabled)
            {
                try
                {
                    using (var scope = _scopes.CreateScope())
                        await scope.ServiceProvider.GetRequiredService<ISignaWebhookService>()
                            .ProcessPendingAsync(Math.Clamp(options.ReconciliationBatchSize, 1, 100), stoppingToken);
                    List<Guid> ids;
                    using (var scope = _scopes.CreateScope())
                    {
                        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                        var now = DateTime.UtcNow;
                        ids = await db.SignaVerificationAttempts.AsNoTracking()
                            .Where(x => !x.IsDeleted && x.IsCurrent && x.NextReconcileAtUtc != null &&
                                x.NextReconcileAtUtc <= now &&
                                (x.OperationLeaseUntilUtc == null || x.OperationLeaseUntilUtc <= now))
                            .OrderBy(x => x.NextReconcileAtUtc).Take(Math.Clamp(options.ReconciliationBatchSize, 1, 100))
                            .Select(x => x.Id).ToListAsync(stoppingToken);
                    }
                    List<Guid> ownerIds = [];
                    using (var scope = _scopes.CreateScope())
                    {
                        if (scope.ServiceProvider.GetRequiredService<IOptions<BusinessOwnerSignaOptions>>().Value.IsEnabled)
                        {
                            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                            var now = DateTime.UtcNow;
                            ownerIds = await db.BusinessOwnerSignaAttempts.AsNoTracking()
                                .Where(x => !x.IsDeleted && x.IsCurrent && x.ProviderSessionId != null &&
                                    x.NextReconcileAtUtc != null && x.NextReconcileAtUtc <= now &&
                                    (x.OperationLeaseUntilUtc == null || x.OperationLeaseUntilUtc <= now))
                                .OrderBy(x => x.NextReconcileAtUtc).ThenBy(x => x.Id)
                                .Take(Math.Clamp(options.ReconciliationBatchSize, 1, 100))
                                .Select(x => x.Id).ToListAsync(stoppingToken);
                        }
                    }
                    // Independent scopes keep tracked/audited state from one provider operation
                    // out of the next operation's SaveChanges call.
                    foreach (var id in ids)
                    {
                        try
                        {
                            using var scope = _scopes.CreateScope();
                            await scope.ServiceProvider.GetRequiredService<ISignaKycService>()
                                .ReconcileAttemptAsync(id, stoppingToken);
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                        catch { _logger.LogWarning("A Signa attempt requires another reconciliation cycle."); }
                    }
                    foreach (var id in ownerIds)
                    {
                        try
                        {
                            using var scope = _scopes.CreateScope();
                            await scope.ServiceProvider.GetRequiredService<IBusinessOwnerSignaService>()
                                .ReconcileAttemptAsync(id, stoppingToken);
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                        catch { _logger.LogWarning("An owner verification requires another reconciliation cycle."); }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch { _logger.LogWarning("The Signa reconciliation cycle could not complete."); }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(options.ReconciliationIntervalSeconds, 5, 3600)), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
