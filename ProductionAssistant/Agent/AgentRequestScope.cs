using ProductionAssistant.Agent.ContextProviders;
using ProductionAssistant.Agent.Middleware;

namespace ProductionAssistant.Agent;

// Holds per-request state that the agent pipeline writes into during a
// single turn. Two channels live here:
//
//   • PrivacyCounters — flowed to SecurityChatClient via
//     ChatOptions.AdditionalProperties[SecurityChatClient.PrivacyCountersKey].
//     The endpoint reads counters back off this object after the run.
//
//   • Citations — flowed to RunbookRagProvider via a static AsyncLocal slot.
//     AIContextProvider's InvokingContext does NOT expose a per-run mutable
//     property bag in the current MAF preview, so there is no clean
//     ChatOptions-style channel here yet. The AsyncLocal is wrapped behind
//     IDisposable so the cleanup is mechanical, not optional.
//
// The scope's IDisposable resets the AsyncLocal on exit. The PrivacyCounters
// reference is naturally garbage-collected when the request scope ends.
public sealed class AgentRequestScope : IDisposable
{
    public SecurityChatClient.PrivacyCounters Privacy { get; } = new();
    public List<RunbookRagProvider.Citation> Citations { get; } = new();

    private bool _disposed;

    public AgentRequestScope()
    {
        // Citations channel still uses the AsyncLocal substrate. See class
        // comment above for why this hasn't migrated to AdditionalProperties.
        RunbookRagProvider.Current = Citations;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RunbookRagProvider.Current = null;
    }
}
