using AgentDemo.Support;
using AgentDemo.Support.Pipeline;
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

        // The "strong" model used by the escalating tier. With the OpenAI
        // provider this is gpt-4o; with Ollama or Foundry Local, fall back to
        // the active provider's default model so the demo still runs (no
        // escalation benefit, but the pipeline shape is intact).
        var strongModel = config.Provider == LlmProvider.OpenAI ? "gpt-4o" : config.Model;

        // Per-model rate table. Numbers illustrative; replace with current rates.
        // Local-provider models are added at zero cost so the ledger still has rows.
        var rates = new Dictionary<string, ModelRate>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpt-4o-mini"] = new(InputPer1K_Usd: 0.00015m, OutputPer1K_Usd: 0.0006m, Tier: ModelTier.Cheap),
            ["gpt-4o"]      = new(InputPer1K_Usd: 0.0025m,  OutputPer1K_Usd: 0.01m,   Tier: ModelTier.Capable),
            ["gpt-4-turbo"] = new(InputPer1K_Usd: 0.01m,    OutputPer1K_Usd: 0.03m,   Tier: ModelTier.Strong),
        };
        if (!rates.ContainsKey(config.Model)) rates[config.Model] = new(0m, 0m, ModelTier.Cheap);
        if (!rates.ContainsKey(strongModel)) rates[strongModel] = new(0m, 0m, ModelTier.Strong);

        var ledger = new CostLedger();
        // Tiny budget tuned so tests 1-3 succeed and test 4 trips the guard.
        // BudgetGuard pre-reserves an upper-bound estimate per call.
        var budget = new TenantBudget(monthlyUsd: 0.0018m);
        var cache = new SemanticCache(similarityThreshold: 0.7);

        // Two clients: the cheap one (default model from config) and a stronger
        // fallback. In production this is data-driven by `rates`.
        IChatClient cheap = openAi.GetChatClient(config.Model).AsIChatClient();
        IChatClient strong = openAi.GetChatClient(strongModel).AsIChatClient();

        // The pipeline.
        IChatClient pipeline = new EscalatingChatClient(cheap, strong, config.Model, strongModel);
        pipeline = new SemanticCacheChatClient(pipeline, cache);
        pipeline = new BudgetGuardChatClient(pipeline, budget);
        pipeline = new CostAccountantChatClient(pipeline, ledger, rates, defaultModel: config.Model);

        AIAgent agent = new ChatClientAgent(pipeline,
            instructions: "You are a senior platform engineer assistant. Answer crisply.",
            name: "CostAwareBot");

        // --- Test 1: simple turn, cheap model handles it, cost recorded ---
        Ui.Section("Test 1: Simple turn (cheap model, accounted)");
        await Ui.RunTurnAsync(agent, "Give me one sentence: what is a canary deployment?", ct);

        // --- Test 2: cache hit on a near-identical follow-up ---
        Ui.Section("Test 2: Cache hit on similar phrasing");
        await Ui.RunTurnAsync(agent, "What is a canary deployment? One sentence please.", ct);

        // --- Test 3: hard question — escalation triggered ---
        Ui.Section("Test 3: Hard question — cheap-first, may escalate on low confidence");
        Ui.Note("Whether escalation fires depends on the cheap model's own self-confidence. " +
                "When it doesn't, the pipeline is still doing its job — most production traffic " +
                "should be answered by the cheap model.");
        await Ui.RunTurnAsync(agent, "What is the precise value of Chaitin's omega constant for the universal Turing machine described in Barendregt's lambda-calculus encoding, expressed to 30 binary digits?", ct);

        // --- Test 4: budget exhausts before a 4th call ---
        Ui.Section("Test 4: Budget exhausted (BudgetGuard fails closed)");
        try
        {
            await Ui.RunTurnAsync(agent, "Same as above but in even more detail.", ct);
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
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 14 (security middleware — same DelegatingChatClient shape),");
        Console.WriteLine("                SC 15 (evaluation — judges decide when cheap-tier is good enough).");
    }
}
