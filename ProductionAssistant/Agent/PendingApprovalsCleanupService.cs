using Microsoft.Extensions.Hosting;

namespace ProductionAssistant.Agent;

// Background sweeper that drops pending tool-approval requests older than
// `Assistant:PendingApprovalTtl` (default 1 hour).
//
// Why this is needed: approval surfaces are async. A user can be paged via
// Slack, walk away, and never click the button. Without a sweeper the entry
// lives in the in-memory store forever — small per leak, but unbounded over
// time. In a production deployment with durable storage you'd encode the TTL
// in the row itself (Cosmos TimeToLive, Redis EXPIRE) and not need this
// service; the in-memory dev store needs it explicitly.
public sealed class PendingApprovalsCleanupService : BackgroundService
{
    private readonly IPendingApprovalsStore _store;
    private readonly ILogger<PendingApprovalsCleanupService> _log;
    private readonly TimeSpan _ttl;
    private readonly TimeSpan _scanInterval;

    public PendingApprovalsCleanupService(
        IPendingApprovalsStore store,
        IConfiguration config,
        ILogger<PendingApprovalsCleanupService> log)
    {
        _store = store;
        _log = log;
        _ttl = config.GetValue("Assistant:PendingApprovalTtl", TimeSpan.FromHours(1));
        // Scan every minute, or 1/10th of the TTL — whichever is shorter.
        // Keeps the sweep responsive without busy-waking the process.
        var scanFromTtl = TimeSpan.FromTicks(_ttl.Ticks / 10);
        _scanInterval = scanFromTtl < TimeSpan.FromMinutes(1) ? scanFromTtl : TimeSpan.FromMinutes(1);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_store is not PendingApprovalsStore concrete)
        {
            // The sweeper can only walk the in-memory implementation directly.
            // When the store is swapped for Redis/Cosmos, eviction is the
            // backend's responsibility (TTL on the row) and this service is a no-op.
            _log.LogInformation("Pending approvals store is not in-memory; cleanup service idle.");
            return;
        }

        using var timer = new PeriodicTimer(_scanInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                var removed = concrete.SweepOlderThan(_ttl);
                if (removed > 0)
                    _log.LogInformation("Pending approvals sweeper removed {Count} entr(ies) older than {Ttl}.", removed, _ttl);
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
    }
}
