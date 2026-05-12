namespace AgentDemo.Support.Pipeline;

// Cost types + the two app-side stores that the cost pipeline mutates.
// Extracted from Scenario17 so the scenario body stays focused on the
// teaching narrative.

public enum ModelTier { Cheap, Capable, Strong }

public sealed record ModelRate(decimal InputPer1K_Usd, decimal OutputPer1K_Usd, ModelTier Tier);

public sealed record CostEntry(
    DateTimeOffset At,
    string Model,
    int InputTokens,
    int OutputTokens,
    decimal UsdCost,
    bool CacheHit,
    bool Escalated);

public sealed class CostLedger
{
    private readonly List<CostEntry> _entries = new();
    public void Add(CostEntry e) => _entries.Add(e);
    public IReadOnlyList<CostEntry> Snapshot() => _entries.ToList();
    public decimal TotalUsd() => _entries.Sum(e => e.UsdCost);
}

public sealed class TenantBudget
{
    private readonly object _gate = new();
    private decimal _remainingUsd;
    public TenantBudget(decimal monthlyUsd) => _remainingUsd = monthlyUsd;

    public bool TryReserve(decimal usd)
    {
        lock (_gate)
        {
            if (_remainingUsd < usd) return false;
            _remainingUsd -= usd;
            return true;
        }
    }

    public decimal RemainingUsd() { lock (_gate) return _remainingUsd; }
}
