using Microsoft.Extensions.Hosting;

namespace OneOSAssistant.Agent.State;

// Background sweeper that drops pending tool-approval requests older than
// `Assistant:PendingApprovalTtl` (default 1 hour).
//
// Production stores (Cosmos / Redis) encode TTL on the row itself and this
// service becomes a no-op when the in-memory store is swapped out.
public sealed class PendingApprovalsCleanupService : BackgroundService
{
    private readonly IApprovalStore _store;
    private readonly ILogger<PendingApprovalsCleanupService> _log;
    private readonly TimeSpan _ttl;
    private readonly TimeSpan _scanInterval;

    public PendingApprovalsCleanupService(
        IApprovalStore store,
        IConfiguration config,
        ILogger<PendingApprovalsCleanupService> log)
    {
        _store = store;
        _log = log;
        _ttl = config.GetValue("Assistant:PendingApprovalTtl", TimeSpan.FromHours(1));
        var scanFromTtl = TimeSpan.FromTicks(_ttl.Ticks / 10);
        _scanInterval = scanFromTtl < TimeSpan.FromMinutes(1) ? scanFromTtl : TimeSpan.FromMinutes(1);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_store is not OneOSApprovalStore concrete)
        {
            _log.LogInformation("Approval store is not in-memory; cleanup service idle.");
            return;
        }

        using var timer = new PeriodicTimer(_scanInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                var removed = concrete.SweepOlderThan(_ttl);
                if (removed > 0)
                    _log.LogInformation("OneOS approvals sweeper removed {Count} entr(ies) older than {Ttl}.", removed, _ttl);
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
    }
}
