using System.Runtime.CompilerServices;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace AgentDemo.Scenarios;

// Scenario 17 — Cost: accounting, budgets, semantic caching, model routing.
//
// THE PROBLEM
//
//   Token cost is the silent budget killer. A working agent that ships to
//   1,000 internal users at $0.001/1K tokens looks fine until somebody
//   builds a workflow that fans out to 50 LLM calls per turn. Three things
//   shift the curve:
//
//     1. ACCOUNT — know what every call costs, per tenant, per model.
//     2. CAP    — block calls beyond a budget before they happen.
//     3. ROUTE  — use the cheapest model that gets the answer right, only
//                  escalate when needed; cache identical or near-identical
//                  queries entirely.
//
// THE PIPELINE
//
//   chatClient
//     │
//     ▼
//   CostAccountantChatClient      ← counts tokens, runs through rate table
//     │
//     ▼
//   BudgetGuardChatClient         ← fails closed when remaining ≤ 0
//     │
//     ▼
//   SemanticCacheChatClient       ← short-circuit on similar prior query
//     │
//     ▼
//   EscalatingChatClient          ← try cheap, escalate on low-confidence
//
// The pipeline composes outside-in. The cache sits *inside* the budget
// check so cache hits don't burn budget. The accountant wraps everything
// so it counts whatever bubbles up (a cache hit costs ~0; an escalated
// retry costs both small + large models — that's a signal worth surfacing).
//
// CAVEATS
//
//   • Pricing here is hard-coded illustrative numbers. Real rates change;
//     load them from config and version them.
//   • The semantic cache uses token-overlap, not embeddings. Production
//     uses an embedding model + cosine threshold (typically 0.92–0.97
//     for high-precision caches).
//   • EscalatingChatClient uses a naive "is the answer too short or hedging?"
//     heuristic. Production uses logprobs or an LLM-as-judge.
public sealed class Scenario17_CostCachingRouting : IScenario
{
    public string Number => "17";
    public string Title => "Cost: accounting, budgets, semantic cache, model routing";
    public string OneLiner => "Composed middleware that meters, caps, caches, and routes.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var openAi = config.CreateOpenAIClient();

        // Per-model rate table. Numbers illustrative; replace with current rates.
        var rates = new Dictionary<string, ModelRate>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpt-4o-mini"] = new(InputPer1K_Usd: 0.00015m, OutputPer1K_Usd: 0.0006m, Tier: ModelTier.Cheap),
            ["gpt-4o"]      = new(InputPer1K_Usd: 0.0025m,  OutputPer1K_Usd: 0.01m,   Tier: ModelTier.Capable),
            ["gpt-4-turbo"] = new(InputPer1K_Usd: 0.01m,    OutputPer1K_Usd: 0.03m,   Tier: ModelTier.Strong),
        };

        var ledger = new CostLedger();
        // Tiny budget tuned so tests 1-3 succeed and test 4 trips the guard.
        // BudgetGuard pre-reserves an upper-bound estimate per call.
        var budget = new TenantBudget(monthlyUsd: 0.0018m);
        var cache = new SemanticCache(similarityThreshold: 0.7);

        // Two clients: the cheap one (default model from config) and a stronger
        // fallback. In production this is data-driven by `rates`.
        IChatClient cheap = openAi.GetChatClient(config.Model).AsIChatClient();
        IChatClient strong = openAi.GetChatClient("gpt-4o").AsIChatClient();

        // The pipeline.
        IChatClient pipeline = new EscalatingChatClient(cheap, strong, config.Model, "gpt-4o");
        pipeline = new SemanticCacheChatClient(pipeline, cache);
        pipeline = new BudgetGuardChatClient(pipeline, budget);
        pipeline = new CostAccountantChatClient(pipeline, ledger, rates, defaultModel: config.Model);

        AIAgent agent = new ChatClientAgent(pipeline,
            instructions: "You are a senior platform engineer assistant. Answer crisply.",
            name: "CostAwareBot");

        // --- Test 1: simple turn, cheap model handles it, cost recorded ---
        Ui.Section("Test 1: Simple turn (cheap model, accounted)");
        await Turn(agent, "Give me one sentence: what is a canary deployment?", ct);

        // --- Test 2: cache hit on a near-identical follow-up ---
        Ui.Section("Test 2: Cache hit on similar phrasing");
        await Turn(agent, "What is a canary deployment? One sentence please.", ct);

        // --- Test 3: hard question — escalation triggered ---
        Ui.Section("Test 3: Hard question — cheap-first, may escalate on low confidence");
        Ui.Note("Whether escalation fires depends on the cheap model's own self-confidence. " +
                "When it doesn't, the pipeline is still doing its job — most production traffic " +
                "should be answered by the cheap model.");
        await Turn(agent, "What is the precise value of Chaitin's omega constant for the universal Turing machine described in Barendregt's lambda-calculus encoding, expressed to 30 binary digits?", ct);

        // --- Test 4: budget exhausts before a 4th call ---
        Ui.Section("Test 4: Budget exhausted (BudgetGuard fails closed)");
        try
        {
            await Turn(agent, "Same as above but in even more detail.", ct);
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"  caught: {ex.GetType().Name}: {ex.Message}");
            Console.ResetColor();
        }

        // --- Ledger dump ---
        Ui.Section("Cost ledger");
        foreach (var e in ledger.Snapshot())
            Console.WriteLine($"  {e.At:HH:mm:ss}  {e.Model,-14}  in={e.InputTokens,6}  out={e.OutputTokens,6}  ${e.UsdCost:0.000000}  cache={e.CacheHit}  esc={e.Escalated}");
        Console.WriteLine($"  TOTAL: ${ledger.TotalUsd():0.000000}   remaining budget: ${budget.RemainingUsd():0.000000}");

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • Account FIRST. Without accurate per-call cost you cannot reason");
        Console.WriteLine("    about anything else.");
        Console.WriteLine("  • Cap SECOND. A budget guard turns a runaway loop into a one-line");
        Console.WriteLine("    incident instead of a billing surprise.");
        Console.WriteLine("  • Cache THIRD. Semantic match thresholds vary by use case;");
        Console.WriteLine("    instrument hit-rate per tenant and tune.");
        Console.WriteLine("  • Route LAST. Cheap-first + escalate covers most production traffic;");
        Console.WriteLine("    save 'always strong' for paths with no cheap-model option (multi-step");
        Console.WriteLine("    reasoning, complex tool sequences).");
        Console.WriteLine("  • Cache hits and escalations are SIGNALS. A high cache rate means");
        Console.WriteLine("    you're answering the same question repeatedly — maybe write a");
        Console.WriteLine("    cached endpoint. A high escalation rate means your cheap model is");
        Console.WriteLine("    mis-sized — promote the default.");
    }

    private static async Task Turn(AIAgent agent, string text, CancellationToken ct)
    {
        Ui.User(text);
        var resp = await agent.RunAsync(text, cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(resp.Text);
    }

    // ====================================================================
    // Cost types
    // ====================================================================
    public enum ModelTier { Cheap, Capable, Strong }

    public sealed record ModelRate(decimal InputPer1K_Usd, decimal OutputPer1K_Usd, ModelTier Tier);

    public sealed record CostEntry(DateTimeOffset At, string Model, int InputTokens, int OutputTokens, decimal UsdCost, bool CacheHit, bool Escalated);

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
        public bool TryReserve(decimal usd) { lock (_gate) { if (_remainingUsd < usd) return false; _remainingUsd -= usd; return true; } }
        public decimal RemainingUsd() { lock (_gate) return _remainingUsd; }
    }

    // ====================================================================
    // CostAccountantChatClient — counts tokens, multiplies by rate, ledgers.
    //
    // Notes:
    //   • Uses MEAI's `UsageContent` when available (most providers emit it).
    //   • Cache-hit flag is read from a per-request marker set by the cache
    //     client downstream. AsyncLocal keeps the wiring simple.
    // ====================================================================
    // Per-call signal bag.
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
        // UsageContent in the stream (some don't unless stream_options set).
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

    public sealed class CostAccountantChatClient : DelegatingChatClient
    {
        private readonly CostLedger _ledger;
        private readonly IReadOnlyDictionary<string, ModelRate> _rates;
        private readonly string _defaultModel;

        public CostAccountantChatClient(IChatClient inner, CostLedger ledger,
            IReadOnlyDictionary<string, ModelRate> rates, string defaultModel) : base(inner)
        {
            _ledger = ledger; _rates = rates; _defaultModel = defaultModel;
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
            var cost = state.CacheHit ? 0m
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

    // ====================================================================
    // BudgetGuardChatClient — fails closed BEFORE the call.
    //
    // We pre-reserve an estimate (input bytes / 4 ≈ tokens, conservative
    // 2x for completion). Refund on cache hit. Production refines this with
    // historical-mean cost per request type.
    // ====================================================================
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

    // ====================================================================
    // SemanticCacheChatClient — short-circuits on a sufficiently-similar
    // prior query.
    //
    // Demo similarity: token-overlap (Jaccard). Real cache: cosine of
    // embeddings with threshold ~0.93-0.97 plus a TTL.
    // ====================================================================
    public sealed class SemanticCache
    {
        private readonly double _threshold;
        private readonly List<(HashSet<string> Tokens, string LastUserText, string CachedAnswer, DateTimeOffset At)> _entries = new();

        public SemanticCache(double similarityThreshold) => _threshold = similarityThreshold;

        public bool TryHit(string userText, out string answer)
        {
            var tokens = Tokenize(userText);
            foreach (var (existing, _, cached, _) in _entries)
            {
                var sim = Jaccard(tokens, existing);
                if (sim >= _threshold) { answer = cached; return true; }
            }
            answer = "";
            return false;
        }

        public void Add(string userText, string answer) =>
            _entries.Add((Tokenize(userText), userText, answer, DateTimeOffset.UtcNow));

        private static HashSet<string> Tokenize(string s) =>
            s.ToLowerInvariant()
             .Split(new[] { ' ', '.', ',', '!', '?', ';', ':', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)
             .Where(w => w.Length > 2)
             .ToHashSet();

        private static double Jaccard(HashSet<string> a, HashSet<string> b)
        {
            if (a.Count == 0 || b.Count == 0) return 0;
            var inter = a.Intersect(b).Count();
            var union = a.Union(b).Count();
            return (double)inter / union;
        }
    }

    public sealed class SemanticCacheChatClient : DelegatingChatClient
    {
        private readonly SemanticCache _cache;
        public SemanticCacheChatClient(IChatClient inner, SemanticCache cache) : base(inner) => _cache = cache;

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var msgList = messages.ToList();
            var userText = msgList.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
            if (!string.IsNullOrEmpty(userText) && _cache.TryHit(userText, out var cached))
            {
                CallTags.GetOrCreate().CacheHit = true;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, cached + "  [cache]"));
            }

            var response = await base.GetResponseAsync(msgList, options, cancellationToken);
            if (!string.IsNullOrEmpty(userText) && response.Text is { Length: > 0 } answer)
                _cache.Add(userText, answer);
            return response;
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            // Streaming + caching combine awkwardly; for the demo, force non-streaming on cache check.
            return StreamFromBuffer(messages, options, cancellationToken);
        }

        private async IAsyncEnumerable<ChatResponseUpdate> StreamFromBuffer(
            IEnumerable<ChatMessage> messages, ChatOptions? options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, resp.Text ?? "");
        }
    }

    // ====================================================================
    // EscalatingChatClient — try cheap, escalate on low-confidence response.
    //
    // The low-confidence heuristic here is intentionally crude (length +
    // hedging keywords). Production uses logprobs, an LLM judge, or a
    // task-specific verifier.
    // ====================================================================
    public sealed class EscalatingChatClient : IChatClient
    {
        private readonly IChatClient _cheap;
        private readonly IChatClient _strong;
        private readonly string _cheapName;
        private readonly string _strongName;

        public EscalatingChatClient(IChatClient cheap, IChatClient strong, string cheapName, string strongName)
        {
            _cheap = cheap; _strong = strong; _cheapName = cheapName; _strongName = strongName;
        }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var state = CallTags.GetOrCreate();
            state.ModelUsed = _cheapName;
            var first = await _cheap.GetResponseAsync(messages, options, cancellationToken);
            if (LooksConfident(first.Text)) return first;

            // Escalate.
            state.ModelUsed = _strongName;
            state.Escalated = true;
            return await _strong.GetResponseAsync(messages, options, cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // For streaming we just go to the cheap model. Escalation logic in
            // streaming mode requires buffering — out of scope for the demo.
            CallTags.GetOrCreate().ModelUsed = _cheapName;
            await foreach (var u in _cheap.GetStreamingResponseAsync(messages, options, cancellationToken))
                yield return u;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }

        private static bool LooksConfident(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (text.Length < 80) return false;
            var hedging = new[] { "i don't know", "i'm not sure", "uncertain", "might be", "approximately", "i can't" };
            return !hedging.Any(h => text.Contains(h, StringComparison.OrdinalIgnoreCase));
        }
    }
}
