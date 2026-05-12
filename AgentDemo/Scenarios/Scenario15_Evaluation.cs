using System.ComponentModel;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.AI.Evaluation.NLP;
using Microsoft.Extensions.AI.Evaluation.Quality;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace AgentDemo.Scenarios;

// Scenario 15 — Evaluation: measure agent quality, not just "does it compile".
//
// THE PROBLEM
//   LLMs are non-deterministic. "It worked on my prompt" is not a guarantee.
//   You need automated checks that catch regressions when you swap models,
//   reword instructions, or change tools.
//
// THE LAYERS
//   1. Fast LOCAL checks (pure C#): no LLM call. Run on every PR.
//        - "Did the answer contain keyword X?"
//        - "Did the agent call tool Y?"
//   2. LLM-as-judge QUALITY evaluators: relevance, completeness, fluency,
//        coherence, groundedness, tool-call-accuracy. Slower, costs money,
//        run on a fixed dataset nightly or pre-release.
//   3. NLP evaluators (BLEU/F1/GLEU): no LLM. Compare to reference answers.
//        Useful for translation/extraction tasks with ground truth.
//   4. SAFETY evaluators (Foundry-backed): hate, violence, self-harm, etc.
//        Hosted; requires a Foundry endpoint. Pattern is identical — just
//        different evaluator types. Out of scope for this OpenAI-direct demo.
//
// HOW THIS DEMO WORKS
//   We run the agent on a small dataset, score each response with a mix of
//   local + LLM-as-judge evaluators, and print a pass/fail summary. In
//   production you'd plug this into MSTest/xUnit and fail the build on
//   regressions.
public sealed class Scenario15_Evaluation : IScenario
{
    public string Number => "15";
    public string Title => "Evaluation: local checks + LLM-as-judge";
    public string OneLiner => "Microsoft.Extensions.AI.Evaluation — quality, NLP, custom.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var chatClient = config.CreateChatClient();
        IChatClient meaiChatClient = chatClient.AsIChatClient();

        // The agent under test.
        AIAgent agent = chatClient.AsAIAgent(
            name: "FactBot",
            instructions:
                "You answer factual questions concisely. " +
                "If you used a tool, the answer must reference its result.",
            tools: new List<AITool> { AIFunctionFactory.Create(GetCapital) });

        // A tiny evaluation dataset. Real datasets live in JSON / a database.
        var dataset = new (string Prompt, string ExpectedSubstring, string? ExpectedToolCall)[]
        {
            ("What is the capital of France?",   "Paris",   "GetCapital"),
            ("What is the capital of Japan?",    "Tokyo",   "GetCapital"),
            ("Is water wet?",                    "yes",     null),
        };

        // --- 1) Run the agent and collect (prompt, response) pairs ---
        Ui.Section("Step 1: collect responses on the eval dataset");
        var runs = new List<EvalRun>();
        foreach (var (prompt, _, _) in dataset)
        {
            var resp = await agent.RunAsync(prompt, cancellationToken: ct);
            Ui.User(prompt);
            Ui.AgentPrefix("FactBot"); Console.WriteLine(resp.Text);
            runs.Add(new EvalRun(prompt, resp));
        }

        // --- 2) Local checks ---
        Ui.Section("Step 2: fast local checks (no LLM cost)");
        foreach (var (run, expected) in runs.Zip(dataset, (r, d) => (r, d)))
        {
            // 2a — keyword presence.
            var contains = run.Response.Text?.Contains(expected.ExpectedSubstring, StringComparison.OrdinalIgnoreCase) == true;
            Report("keyword", run.Prompt, contains ? "PASS" : "FAIL",
                $"expected '{expected.ExpectedSubstring}'");

            // 2b — tool-call accuracy (did we call the expected tool, if any?).
            var toolCalls = run.Response.Messages
                .SelectMany(m => m.Contents)
                .OfType<FunctionCallContent>()
                .Select(f => f.Name)
                .ToHashSet();
            var toolOk =
                expected.ExpectedToolCall is null ? toolCalls.Count == 0 :
                toolCalls.Contains(expected.ExpectedToolCall);
            Report("tool-call", run.Prompt, toolOk ? "PASS" : "FAIL",
                expected.ExpectedToolCall is null ? "(no tool expected)" : $"expected {expected.ExpectedToolCall}");
        }

        // --- 3) LLM-as-judge quality checks ---
        Ui.Section("Step 3: LLM-as-judge quality (Relevance, Completeness)");
        Ui.Note("Each evaluator costs a model call. Run nightly or pre-release, not per PR.");

        var relevance = new RelevanceEvaluator();
        var completeness = new CompletenessEvaluator();
        var nlp = new F1Evaluator();

        var chatConfig = new ChatConfiguration(meaiChatClient);

        foreach (var (run, expected) in runs.Zip(dataset, (r, d) => (r, d)))
        {
            var messages = new[] { new ChatMessage(ChatRole.User, run.Prompt) };
            var modelResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, run.Response.Text ?? ""));

            var rel = await relevance.EvaluateAsync(messages, modelResponse, chatConfig, additionalContext: null, ct);
            var comp = await completeness.EvaluateAsync(messages, modelResponse, chatConfig, additionalContext: null, ct);
            var f1 = await nlp.EvaluateAsync(messages, modelResponse, chatConfiguration: null,
                additionalContext: new[] { (EvaluationContext)new F1EvaluatorContext(expected.ExpectedSubstring) }, ct);

            PrintScore(run.Prompt, rel);
            PrintScore(run.Prompt, comp);
            PrintScore(run.Prompt, f1);
        }

        Ui.Section("Takeaways");
        Console.WriteLine("  • Push local checks into your CI; they're free and deterministic.");
        Console.WriteLine("  • LLM-as-judge for nuance (relevance, groundedness, tool-call accuracy).");
        Console.WriteLine("  • NLP evaluators (BLEU/GLEU/F1) when you have reference answers.");
        Console.WriteLine("  • Safety evaluators (hate, violence, etc.) live in .Evaluation.Safety;");
        Console.WriteLine("    they're Foundry-backed so they need an Azure AI Foundry endpoint.");
        Console.WriteLine("  • Add Microsoft.Extensions.AI.Evaluation.Reporting to persist results");
        Console.WriteLine("    and produce HTML diffs across runs.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 06 (middleware — where audit hooks intercept turns),");
        Console.WriteLine("                SC 21 (red-team safety eval — the pass/fail regression report).");
    }

    private static void PrintScore(string prompt, EvaluationResult r)
    {
        foreach (var metric in r.Metrics.Values)
        {
            Console.ForegroundColor = metric.Interpretation?.Failed == true ? ConsoleColor.Red : ConsoleColor.Gray;
            Console.WriteLine($"  [{metric.Name,-13}] {metric.Interpretation?.Rating,-7} on: \"{Truncate(prompt, 60)}\"");
            Console.ResetColor();
        }
    }

    private static void Report(string check, string prompt, string status, string detail)
    {
        Console.ForegroundColor = status == "PASS" ? ConsoleColor.Green : ConsoleColor.Red;
        Console.Write($"  [{check,-10}] {status,-4} ");
        Console.ResetColor();
        Console.WriteLine($" {detail}  on: \"{Truncate(prompt, 60)}\"");
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    private sealed record EvalRun(string Prompt, AgentResponse Response);

    [Description("Returns the capital city of a country.")]
    private static string GetCapital(string country) => country.ToLowerInvariant() switch
    {
        "france" => "Paris",
        "japan" => "Tokyo",
        "germany" => "Berlin",
        _ => "unknown",
    };
}
