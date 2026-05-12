using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AgentDemo.Support.Pipeline;

// BudgetGuardChatClient — fails closed BEFORE the call.
//
// Pre-reserves an estimate (input bytes / 4 ≈ tokens, with a fixed
// completion headroom). On cache hit downstream the reservation isn't
// refunded in this demo — production should refund via a callback so a
// busy cache hit doesn't shrink the working budget.
public sealed class BudgetGuardChatClient : DelegatingChatClient
{
    private readonly TenantBudget _budget;

    public BudgetGuardChatClient(IChatClient inner, TenantBudget budget) : base(inner) => _budget = budget;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var reserve = EstimateUsd(messages);
        if (!_budget.TryReserve(reserve))
            throw new InvalidOperationException(
                $"Budget exhausted. Estimated cost ${reserve:0.0000} exceeds remaining ${_budget.RemainingUsd():0.0000}.");
        return await base.GetResponseAsync(messages, options, cancellationToken);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var reserve = EstimateUsd(messages);
        if (!_budget.TryReserve(reserve))
            throw new InvalidOperationException(
                $"Budget exhausted. Estimated cost ${reserve:0.0000} exceeds remaining ${_budget.RemainingUsd():0.0000}.");

        await foreach (var u in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            yield return u;
    }

    private static decimal EstimateUsd(IEnumerable<ChatMessage> messages)
    {
        var chars = messages.Sum(m => m.Text?.Length ?? 0);
        var estTokens = chars / 4 + 200; // rough; production: use a tokenizer
        return (estTokens / 1000m) * 0.0025m; // assume gpt-4o cost as upper bound
    }
}
