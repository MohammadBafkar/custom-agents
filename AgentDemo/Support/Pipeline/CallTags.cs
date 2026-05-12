namespace AgentDemo.Support.Pipeline;

// Per-call signal bag for the cost pipeline.
//
// We deliberately store a *mutable wrapper* in a single AsyncLocal rather
// than several AsyncLocal<T> fields. AsyncLocal value assignments made
// inside a nested async method don't propagate back to the calling frame
// (each async frame has its own ExecutionContext copy-on-write). By
// mutating fields on a shared reference object, inner middleware can
// signal the outer accountant.
public sealed class CallState
{
    public bool CacheHit;
    public bool Escalated;
    public string? ModelUsed;

    // Heuristic input-token fallback when the provider doesn't surface
    // UsageContent in the stream (some providers don't unless `stream_options`
    // is explicitly set).
    public int FallbackInputTokens;
}

public static class CallTags
{
    public static readonly AsyncLocal<CallState?> State = new();

    public static CallState GetOrCreate()
    {
        if (State.Value is null) State.Value = new CallState();
        return State.Value;
    }
}
