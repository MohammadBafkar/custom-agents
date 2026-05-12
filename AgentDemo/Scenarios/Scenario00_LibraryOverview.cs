using System.ComponentModel;
using System.Runtime.CompilerServices;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.ML.Tokenizers;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace AgentDemo.Scenarios;

// Scenario 00 — The library stack: what each package does and how they compose.
//
// Read this scenario first. Every other scenario in the repo relies on the
// types and patterns introduced here; the rest of the deck is "patterns
// applied" and assumes you know which package owns which name.
//
// THE LAYER CAKE (top to bottom — each layer depends on the one below)
//
//   ┌─────────────────────────────────────────────────────────────────┐
//   │                          YOUR CODE                              │
//   │              var agent = chatClient.AsAIAgent(...);             │
//   └─────────────────────────────────────────────────────────────────┘
//                                  │
//   ┌──────────────────────────────▼──────────────────────────────────┐
//   │ Microsoft.Agents.AI                                             │
//   │   • AIAgent / ChatClientAgent — the agent abstraction           │
//   │   • AgentSession              — per-conversation state          │
//   │   • AIContextProvider         — RAG / memory injection          │
//   │   • ApprovalRequiredAIFunction — HITL gating                    │
//   │   • Sibling packages:                                           │
//   │       Microsoft.Agents.AI.Workflows   (Scenario 10)             │
//   │       Microsoft.Agents.AI.A2A         (Scenario 12)             │
//   │       Microsoft.Agents.AI.AGUI        (Scenario 26)             │
//   │       Microsoft.Agents.AI.OpenAI / .Anthropic / .Foundry        │
//   │       Microsoft.Agents.AI.Hosting.A2A.AspNetCore                │
//   │       Microsoft.Agents.AI.Hosting.AGUI.AspNetCore               │
//   └──────────────────────────────┬──────────────────────────────────┘
//                                  │ depends on
//   ┌──────────────────────────────▼──────────────────────────────────┐
//   │ Microsoft.Extensions.AI    (MEAI)                               │
//   │   • IChatClient               — the single LLM interface        │
//   │   • ChatMessage / ChatRole    — provider-agnostic messages      │
//   │   • ChatOptions / ResponseFormat                                │
//   │   • AITool / AIFunction       — tools the model can call        │
//   │   • DelegatingChatClient      — middleware base                 │
//   │   • UsageContent / FunctionCallContent / etc.                   │
//   │   • Sibling packages:                                           │
//   │       Microsoft.Extensions.AI.Evaluation              (Scen 06) │
//   │       Microsoft.Extensions.AI.Evaluation.Quality      (Scen 06) │
//   │       Microsoft.Extensions.AI.Evaluation.NLP / Safety           │
//   │       Microsoft.Extensions.AI.Evaluation.Reporting              │
//   └──────────────────────────────┬──────────────────────────────────┘
//                                  │ depends on
//   ┌──────────────────────────────▼──────────────────────────────────┐
//   │ Microsoft.Extensions.AI.Abstractions   (pure contracts, no impl)│
//   │   The thing every provider implements. If you write a library   │
//   │   that takes "any LLM," you depend on Abstractions and let your │
//   │   caller wire up the concrete client.                           │
//   └─────────────────────────────────────────────────────────────────┘
//
//   ADAPTERS — provider SDKs become IChatClient via one extension call
//
//   ┌─────────────────┐  ┌──────────────────┐  ┌─────────────────┐
//   │  OpenAI         │  │  Anthropic       │  │ Azure.AI.OpenAI │
//   │  (vendor SDK)   │  │  (vendor SDK)    │  │  (vendor SDK)   │
//   └────────┬────────┘  └────────┬─────────┘  └────────┬────────┘
//            │.AsIChatClient()    │.AsIChatClient()     │.AsIChatClient()
//            └────────────┬───────┴─────────┬───────────┘
//                         ▼                 ▼
//                              IChatClient (MEAI)
//
//   USB-C for LLMs. The vendor SDKs do the wire format; MEAI gives you
//   one shape to program against. Add Anthropic to a working OpenAI
//   project by changing ONE line — see Scenario 02.
//
//   COMPLEMENTARY UTILITIES
//
//     Microsoft.ML.Tokenizers
//       BPE / Tiktoken / Llama / Bert / SentencePiece tokenizers.
//       Used for counting tokens before a call (budget guard), for
//       truncating long context, and for offline analysis of prompts.
//
//     ModelContextProtocol (community SDK, Scenario 08)
//       MCP wire protocol — agents discover external tools.
//
// HOW TO READ THIS FILE
//
//   Each of the seven parts below builds the stack one layer at a time:
//
//     Part 1  Print the packages we'll touch.
//     Part 2  Raw vendor SDK call (no MEAI, no Agents AI).
//     Part 3  Adapt the vendor SDK to MEAI's IChatClient.
//     Part 4  Compose middleware on top of IChatClient (the .AsBuilder pattern).
//     Part 5  Lift IChatClient into an AIAgent (Microsoft.Agents.AI).
//     Part 6  Microsoft.ML.Tokenizers — count tokens deterministically.
//     Part 7  A package reference map, printed for the curious.
public sealed class Scenario00_LibraryOverview : IScenario
{
    public string Number => "00";
    public string Title => "The library stack: MEAI, Agents AI, tokenizers, adapters";
    public string OneLiner => "Read this first. Every other scenario stands on these pieces.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        // -------------------------------------------------------------
        // Part 1: name the packages we'll touch.
        // -------------------------------------------------------------
        Ui.Section("Part 1: Which packages are in play");
        Console.WriteLine("  Microsoft.Extensions.AI.Abstractions   contracts only (IChatClient, ChatMessage, AITool)");
        Console.WriteLine("  Microsoft.Extensions.AI                primitives + DelegatingChatClient middleware base");
        Console.WriteLine("  Microsoft.Agents.AI                    AIAgent, AgentSession, AIContextProvider, approvals");
        Console.WriteLine("  Microsoft.Agents.AI.OpenAI             OpenAI ChatClient → AIAgent extension");
        Console.WriteLine("  OpenAI                                 the vendor SDK (talks to api.openai.com)");
        Console.WriteLine("  Microsoft.ML.Tokenizers                tokenizers (Tiktoken / BPE / Llama / Bert)");

        // -------------------------------------------------------------
        // Part 2: Raw vendor SDK call. Nothing Microsoft-AI is in play.
        //
        // This is what you'd write if you weren't using MEAI at all.
        // The shape is OpenAI-specific (`ChatClient`, `CompleteChat`,
        // `ChatCompletion`). Useful, but not portable: switching to
        // Anthropic means re-writing this.
        // -------------------------------------------------------------
        Ui.Section("Part 2: Raw vendor SDK (the OpenAI .NET SDK)");
        Ui.Note("Provider-specific types. No portability, no middleware, no tools.");

        var rawClient = config.CreateChatClient();

        var rawCompletion = await rawClient.CompleteChatAsync(
            new OpenAI.Chat.ChatMessage[]
            {
                new OpenAI.Chat.SystemChatMessage("You are a terse concierge."),
                new OpenAI.Chat.UserChatMessage("Say hello in one sentence."),
            },
            cancellationToken: ct);

        Console.WriteLine($"  vendor-SDK response: {rawCompletion.Value.Content[0].Text}");

        // -------------------------------------------------------------
        // Part 3: Adapt the vendor SDK to MEAI's IChatClient.
        //
        //   Every adapter in the ecosystem ships an extension method
        //   that returns IChatClient. For OpenAI it's `.AsIChatClient()`
        //   on `OpenAI.Chat.ChatClient`. After this line your code uses
        //   the SAME interface no matter which vendor is underneath.
        // -------------------------------------------------------------
        Ui.Section("Part 3: Lift the vendor client to Microsoft.Extensions.AI.IChatClient");
        Ui.Note("Same wire (OpenAI HTTPS). New shape (MEAI types). Now portable.");

        IChatClient meaiClient = rawClient.AsIChatClient();

        var meaiResponse = await meaiClient.GetResponseAsync(
            new[]
            {
                new ChatMessage(ChatRole.System, "You are a terse concierge."),
                new ChatMessage(ChatRole.User, "Say hello in one sentence."),
            },
            options: new ChatOptions { Temperature = 0f },
            cancellationToken: ct);

        Console.WriteLine($"  MEAI response.text: {meaiResponse.Text}");

        // -------------------------------------------------------------
        // Part 4: Middleware composition (the .AsBuilder pattern).
        //
        //   This is the foundation of Scenarios 08, 13, 14, 19 — every
        //   "wrap the client to add behaviour" trick. You derive from
        //   `DelegatingChatClient`, override the method you care about,
        //   and `.Use(inner => new YourClient(inner))` to slot it in.
        //
        //   Outside-in composition: the OUTERMOST .Use(...) call is
        //   reached first on the way down; on the way back up the order
        //   reverses. Same shape as ASP.NET Core middleware.
        // -------------------------------------------------------------
        Ui.Section("Part 4: Compose middleware on IChatClient via .AsBuilder()");
        Ui.Note("DelegatingChatClient + Use() is the cornerstone of Scenarios 08, 13, 14, 19.");

        var trace = new CallTrace();
        IChatClient pipeline = meaiClient
            .AsBuilder()
            .Use(inner => new TracingChatClient(inner, "outer", trace))
            .Use(inner => new TracingChatClient(inner, "inner", trace))
            .Build();

        var midResponse = await pipeline.GetResponseAsync(
            new[] { new ChatMessage(ChatRole.User, "Say 'hello, world' and nothing else.") },
            cancellationToken: ct);

        Console.WriteLine($"  pipeline response: {midResponse.Text}");
        Console.WriteLine($"  trace order: {string.Join(" -> ", trace.Events)}");
        Console.WriteLine("    (outer wraps inner; both fire on the way down and up)");

        // -------------------------------------------------------------
        // Part 5: Lift IChatClient into an AIAgent (Microsoft.Agents.AI).
        //
        //   `AIAgent` adds five things that bare IChatClient does not:
        //     1) a NAME (for logs, telemetry, A2A, AG-UI)
        //     2) INSTRUCTIONS (system message baked in)
        //     3) TOOLS via `AIFunction` (AIFunctionFactory.Create or MCP)
        //     4) SESSIONS via `AgentSession` for multi-turn state
        //     5) CONTEXT PROVIDERS (RAG, memory) injected on every turn
        //
        //   The IChatClient inside is unchanged — your middleware from
        //   Part 4 still runs. The agent is sugar around it.
        // -------------------------------------------------------------
        Ui.Section("Part 5: From IChatClient to AIAgent");
        Ui.Note("Same client underneath. New surface: instructions, tools, sessions, context providers.");

        AIAgent agent = rawClient.AsAIAgent(
            name: "Concierge",
            instructions: "You are a terse concierge. One sentence per answer.",
            tools: new List<AITool> { AIFunctionFactory.Create(GetGreeting) });

        var session = await agent.CreateSessionAsync(ct);
        var turn1 = await agent.RunAsync(
            "Greet me using the tool. My name is Mohammad.", session, cancellationToken: ct);
        Console.WriteLine($"  agent turn 1: {turn1.Text}");

        var turn2 = await agent.RunAsync(
            "What name did I just give you?", session, cancellationToken: ct);
        Console.WriteLine($"  agent turn 2: {turn2.Text}  (← only works because AgentSession carries history)");

        // -------------------------------------------------------------
        // Part 6: Microsoft.ML.Tokenizers
        //
        //   When you need to KNOW how many tokens a string will cost
        //   (before sending it, while truncating, for a budget cap)
        //   you reach for a tokenizer. `TiktokenTokenizer.CreateForModel`
        //   resolves the right BPE table for the model name. Encoding
        //   data ships in `Microsoft.ML.Tokenizers.Data.Cl100kBase` (for
        //   the GPT-3.5/4 family).
        // -------------------------------------------------------------
        Ui.Section("Part 6: Token counting with Microsoft.ML.Tokenizers");
        Ui.Note("Used by Scenario 17 (cost) when the provider doesn't return UsageContent in the stream.");

        // TiktokenTokenizer.CreateForModel only knows OpenAI model names
        // (gpt-4o, gpt-4o-mini, o200k/cl100k families). Local-provider models
        // — llama, qwen, gemma, phi — aren't in that table. When that happens,
        // fall back to the o200k_base encoding so we can still demonstrate
        // the API. Production cost estimation should use a model-correct
        // tokenizer (e.g. Microsoft.ML.Tokenizers' SentencePiece or BPE
        // tokenizers wired against the model's own vocab file).
        Tokenizer tokenizer;
        try
        {
            tokenizer = TiktokenTokenizer.CreateForModel(config.Model);
        }
        catch (NotSupportedException)
        {
            Ui.Note($"Tokenizer for '{config.Model}' isn't shipped with Microsoft.ML.Tokenizers; falling back to o200k_base.");
            tokenizer = TiktokenTokenizer.CreateForModel("gpt-4o-mini");
        }
        var sample = "Microsoft Agent Framework on .NET makes provider switching a one-line change.";
        var tokens = tokenizer.EncodeToTokens(sample, out var _);
        Console.WriteLine($"  text:   \"{sample}\"");
        Console.WriteLine($"  tokens: {tokens.Count}  (first 6: {string.Join(", ", tokens.Take(6).Select(t => "\"" + t.Value + "\""))})");
        Console.WriteLine($"  use case: pre-flight cost estimation, context-window budgeting, truncation.");

        // -------------------------------------------------------------
        // Part 7: Package reference map.
        // -------------------------------------------------------------
        Ui.Section("Part 7: Package map (when do you reach for which)");
        PrintPackageMap();

        Ui.Section("Takeaways");
        Console.WriteLine("  • Vendor SDK → IChatClient → AIAgent. Read those three transitions");
        Console.WriteLine("    and the rest of the framework falls into place.");
        Console.WriteLine("  • IChatClient is the contract every middleware speaks. Scenarios 08,");
        Console.WriteLine("    13, 14, 19 are all variations of the .AsBuilder().Use(...).Build() shape.");
        Console.WriteLine("  • AIAgent doesn't replace IChatClient — it composes on top of it,");
        Console.WriteLine("    adding name + instructions + tools + sessions + context providers.");
        Console.WriteLine("  • Tokenizers are utilitarian. You'll reach for them once per project");
        Console.WriteLine("    (budgets, truncation). Don't pretend they're optional.");
        Console.WriteLine("  • Adapters are how the ecosystem stays plural. Same code over OpenAI,");
        Console.WriteLine("    Anthropic, Azure, Foundry, Bedrock, Ollama — see Scenario 02.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 01 (basic agent — your first AIAgent),");
        Console.WriteLine("                SC 06 (middleware — the AsBuilder/Use shape in practice),");
        Console.WriteLine("                SC 09 (skills — portable capability packages).");
    }

    // -----------------------------------------------------------------
    // Tools / helpers for the parts above.
    // -----------------------------------------------------------------

    [Description("Returns a friendly greeting for a given name.")]
    private static string GetGreeting([Description("Person's name.")] string name) =>
        $"Hallo {name}, willkommen!";

    private static void PrintPackageMap()
    {
        (string Package, string For)[] rows =
        {
            ("Microsoft.Extensions.AI.Abstractions", "pure contracts — depend on this in libraries"),
            ("Microsoft.Extensions.AI",              "IChatClient impls, DelegatingChatClient, primitives"),
            ("Microsoft.Extensions.AI.Evaluation",   "evaluation framework core"),
            ("Microsoft.Extensions.AI.Evaluation.Quality", "answer-quality scorers"),
            ("Microsoft.Extensions.AI.Evaluation.NLP",     "BLEU / ROUGE / GLEU classics"),
            ("Microsoft.Extensions.AI.Evaluation.Safety",  "Azure AI content-safety hookup"),
            ("Microsoft.Extensions.AI.Evaluation.Reporting", "HTML / JSON report generation"),
            ("Microsoft.Agents.AI",                  "AIAgent, AgentSession, AIContextProvider"),
            ("Microsoft.Agents.AI.OpenAI",           "OpenAI ChatClient → AIAgent shortcut"),
            ("Microsoft.Agents.AI.Anthropic",        "Anthropic Claude SDK → AIAgent shortcut"),
            ("Microsoft.Agents.AI.Foundry",          "Microsoft Foundry → AIAgent shortcut"),
            ("Microsoft.Agents.AI.Workflows",        "typed multi-agent orchestration (Scenario 10)"),
            ("Microsoft.Agents.AI.A2A",              "Agent-to-Agent client/protocol (Scenario 12)"),
            ("Microsoft.Agents.AI.AGUI",             "AG-UI client for web/mobile UIs (Scenario 26)"),
            ("Microsoft.Agents.AI.Hosting.A2A.AspNetCore", "ASP.NET host for A2A endpoints"),
            ("Microsoft.Agents.AI.Hosting.AGUI.AspNetCore", "ASP.NET host for AG-UI endpoints"),
            ("Microsoft.ML.Tokenizers",              "Tiktoken / BPE / Llama / Bert tokenizers"),
            ("Microsoft.ML.Tokenizers.Data.Cl100kBase", "encoding data for GPT-3.5 / GPT-4 family"),
            ("Microsoft.ML.Tokenizers.Data.O200kBase",  "encoding data for GPT-4o / GPT-4o-mini family"),
            ("ModelContextProtocol",                 "MCP C# SDK (community, Scenario 08)"),
            ("OpenAI",                               "OpenAI vendor SDK (HTTP)"),
            ("Azure.AI.OpenAI",                      "Azure OpenAI vendor SDK"),
            ("Azure.AI.Inference",                   "Azure AI Inference vendor SDK"),
        };

        foreach (var (pkg, purpose) in rows)
            Console.WriteLine($"  {pkg,-50}  {purpose}");
    }

    // -----------------------------------------------------------------
    // Tiny tracing middleware for Part 4.
    //
    // DelegatingChatClient is provided by Microsoft.Extensions.AI. Inherit
    // from it, override GetResponseAsync (and/or GetStreamingResponseAsync),
    // do work before and after `await base.X(...)`. That's the whole pattern.
    // -----------------------------------------------------------------
    private sealed class TracingChatClient : DelegatingChatClient
    {
        private readonly string _label;
        private readonly CallTrace _trace;

        public TracingChatClient(IChatClient inner, string label, CallTrace trace) : base(inner)
        {
            _label = label;
            _trace = trace;
        }

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _trace.Events.Add($"{_label}↓");
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            _trace.Events.Add($"{_label}↑");
            return response;
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _trace.Events.Add($"{_label}↓");
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
                yield return update;
            _trace.Events.Add($"{_label}↑");
        }
    }

    private sealed class CallTrace
    {
        public readonly List<string> Events = new();
    }
}
