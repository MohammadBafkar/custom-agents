using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AgentDemo.Support.Pipeline;

// CostAccountantChatClient — counts tokens, multiplies by rate, writes to
// the ledger. Reads `UsageContent` when the provider emits it; falls back
// to a length-based estimate otherwise. Cache-hit and escalation flags are
// read from CallTags (set by the inner pipeline).
public sealed class CostAccountantChatClient : DelegatingChatClient
{
    private readonly CostLedger _ledger;
    private readonly IReadOnlyDictionary<string, ModelRate> _rates;
    private readonly string _defaultModel;

    public CostAccountantChatClient(
        IChatClient inner,
        CostLedger ledger,
        IReadOnlyDictionary<string, ModelRate> rates,
        string defaultModel) : base(inner)
    {
        _ledger = ledger;
        _rates = rates;
        _defaultModel = defaultModel;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var state = new CallState();
        CallTags.State.Value = state;
        state.FallbackInputTokens = EstimateTokens(messages);

        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        var usage = response.Messages?.SelectMany(m => m.Contents).OfType<UsageContent>().FirstOrDefault();
        Account(state, usage, response.Text);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var state = new CallState();
        CallTags.State.Value = state;
        state.FallbackInputTokens = EstimateTokens(messages);

        UsageContent? usage = null;
        var outputText = new System.Text.StringBuilder();
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            if (update.Contents is { Count: > 0 })
            {
                var u = update.Contents.OfType<UsageContent>().FirstOrDefault();
                if (u is not null) usage = u;
            }
            if (update.Text is { Length: > 0 } t) outputText.Append(t);
            yield return update;
        }
        Account(state, usage, outputText.ToString());
    }

    private void Account(CallState state, UsageContent? usage, string? outputText)
    {
        var model = state.ModelUsed ?? _defaultModel;
        int inTok = (int?)usage?.Details.InputTokenCount ?? state.FallbackInputTokens;
        int outTok = (int?)usage?.Details.OutputTokenCount ?? EstimateTokensFromText(outputText);
        var rate = _rates.TryGetValue(model, out var r) ? r : new ModelRate(0, 0, ModelTier.Cheap);
        var cost = state.CacheHit
            ? 0m
            : (inTok / 1000m) * rate.InputPer1K_Usd + (outTok / 1000m) * rate.OutputPer1K_Usd;
        _ledger.Add(new CostEntry(DateTimeOffset.UtcNow, model, inTok, outTok, cost,
            state.CacheHit, state.Escalated));
    }

    private static int EstimateTokens(IEnumerable<ChatMessage> messages)
    {
        // ~4 chars per token for English; conservative for prompts.
        var chars = messages.Sum(m => m.Text?.Length ?? 0);
        return Math.Max(1, chars / 4);
    }

    private static int EstimateTokensFromText(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : Math.Max(1, text.Length / 4);
}
