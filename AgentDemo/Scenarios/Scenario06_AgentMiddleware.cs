using System.ComponentModel;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AgentDemo.Scenarios;

// Scenario 06 — The three middleware types in Microsoft Agent Framework.
//
// THE THREE LAYERS
//
//   Microsoft Agent Framework lets you intercept at exactly three places.
//   Picking the right layer is the entire skill — wrong layer means you
//   either can't see what you need, or you see too much and pay for it.
//
//        ┌────────────────────────────────────────────────────────┐
//        │ 1.  AGENT RUN middleware                               │
//        │     wraps the WHOLE agent.RunAsync(...) call           │
//        │     sees: input messages + final response              │
//        │     can: reject the call, replace the response,        │
//        │          add telemetry around the whole turn           │
//        └─────────────────────┬──────────────────────────────────┘
//                              │
//        ┌─────────────────────▼──────────────────────────────────┐
//        │ 2.  FUNCTION INVOCATION middleware                     │
//        │     wraps each tool call the agent makes               │
//        │     sees: FunctionInvocationContext (Function, args,   │
//        │           Session, Metadata, Result)                   │
//        │     can: rewrite args, skip the call, replace result,  │
//        │          enforce per-tool policy (Scenario 20)         │
//        └─────────────────────┬──────────────────────────────────┘
//                              │
//        ┌─────────────────────▼──────────────────────────────────┐
//        │ 3.  IChatClient middleware                             │
//        │     wraps each call to the underlying chat client      │
//        │     sees: ChatMessage[] in, ChatResponse out           │
//        │     can: redact PII (Scenario 19), inject context,     │
//        │          rate-limit, log raw model traffic             │
//        └────────────────────────────────────────────────────────┘
//
// WHICH ONE DO I REACH FOR?
//
//   • Logging that "agent ran" → Agent Run middleware (Scenario 16's
//     equivalent at the agent layer).
//   • Argument validation / per-tool policy / replacing tool results
//     for a dry-run mode → Function Invocation middleware.
//   • Anything that's about the WIRE to the model (PII redaction,
//     prompt-injection blocking, token counting, retry/backoff) →
//     IChatClient middleware (Scenarios 08, 13, 19).
//
//   The pattern's strength is composition: Agent Run wraps everything
//   below, Function Invocation wraps each tool, IChatClient wraps
//   each model call. Pick the smallest scope that fits your concern
//   — it's faster, cheaper, and easier to reason about.
//
// THE BUILDER API
//
//     var enhanced = baseAgent
//         .AsBuilder()
//             .Use(runFunc: AgentRunMiddleware,
//                  runStreamingFunc: AgentRunStreamingMiddleware)
//             .Use(FunctionInvocationMiddleware)
//         .Build();
//
//   Chat-client middleware is wired EARLIER, on the IChatClient itself,
//   before the chat client is lifted into an agent (Scenario 00 Part 4).
public sealed class Scenario06_AgentMiddleware : IScenario
{
    public string Number => "06";
    public string Title => "The three middleware types: agent run / function / IChatClient";
    public string OneLiner => "Pick the smallest scope that fits — agent, function, or chat-client layer.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var bareChatClient = config.CreateChatClient().AsIChatClient();

        // --- Step 1: IChatClient middleware ---
        //
        //   Lives at the wire layer. Goes on the IChatClient BEFORE you lift
        //   it into an agent. Same pattern as Scenario 14 / 13 / 19.
        // -------------------------------------------------------------
        Ui.Section("Step 1: IChatClient middleware (the wire layer)");
        Ui.Note("Wraps the model call. Used for PII redaction, retry, rate limiting.");

        var chatClient = bareChatClient
            .AsBuilder()
            .Use((messages, options, next, ct) =>
            {
                // Pre-call hook: inspect or modify outgoing messages.
                Log("chat", $"→ outgoing call ({messages.Count()} messages)");
                return next(messages, options, ct);
            })
            .Build();

        // --- Step 2: Build the base agent ---
        AIAgent baseAgent = chatClient.AsAIAgent(
            name: "MiddlewareDemo",
            instructions:
                "You are a logistics assistant. Use the provided tools rather than guessing. " +
                "Answer in one sentence.",
            tools: new List<AITool>
            {
                AIFunctionFactory.Create(GetShippingCost),
                AIFunctionFactory.Create(GetInventory),
            });

        // --- Step 3: Function Invocation middleware ---
        //
        //   Fires once per tool call. `FunctionInvocationContext` gives you
        //   the function, args, session, and the result slot. Returning
        //   without calling `next(...)` SKIPS the actual function call —
        //   a clean way to implement "dry run" mode or per-arg validation.
        // -------------------------------------------------------------
        Ui.Section("Step 2: Function Invocation middleware (per tool call)");
        Ui.Note("FunctionInvocationContext lets you inspect args, rewrite them, " +
                "or short-circuit the call entirely.");

        // --- Step 4: Agent Run middleware ---
        //
        //   Fires once per `agent.RunAsync(...)`. Wraps the entire turn.
        //   Use for end-to-end metrics, per-turn auth gating, or to attach
        //   a correlation id you want visible across every nested call.
        // -------------------------------------------------------------
        Ui.Section("Step 3: Agent Run middleware (the whole turn)");
        Ui.Note("Best for turn-level cross-cutting concerns: trace id, audit, " +
                "soft caps (e.g., reject empty input before billing a model call).");

        // Compose all three on top of the base agent.
        AIAgent agent = baseAgent
            .AsBuilder()
                // (1) Function Invocation middleware
                .Use(async (currentAgent, context, next, c) =>
                {
                    Log("fn ", $"→ {context.Function.Name}(args)");
                    var result = await next(context, c);
                    Log("fn ", $"← {context.Function.Name} returned");
                    return result;
                })
                // (2) Agent Run middleware — "shared" overload: same delegate
                //     handles both streaming and non-streaming. Cannot replace
                //     the response (use the two-function overload for that),
                //     but perfect for telemetry around the whole turn.
                .Use(async (messages, session, runOptions, next, c) =>
                {
                    var turnId = Guid.NewGuid().ToString("N")[..6];
                    Log("run", $"↓ turn {turnId} begin");
                    await next(messages, session, runOptions, c);
                    Log("run", $"↑ turn {turnId} end");
                })
            .Build();

        // --- Step 5: trigger a run that touches all three layers ---
        Ui.Section("Step 4: One run, all three layers fire");

        Ui.User("How much to ship a 3kg parcel from Berlin to Munich, and do we have stock of SKU-7?");
        var resp = await agent.RunAsync(
            "How much to ship a 3kg parcel from Berlin to Munich, and do we have stock of SKU-7?",
            cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(resp.Text);

        // --- Step 6: a "dry-run" trick — short-circuit mutating tools ---
        Ui.Section("Step 5: Dry-run mode via function-invocation short-circuit");
        Ui.Note("Function middleware can skip the real call and return a canned value. " +
                "Same shape used to enforce per-tool policy (Scenario 20) at runtime.");

        AIAgent dryRunAgent = baseAgent
            .AsBuilder()
                .Use(async (currentAgent, context, next, c) =>
                {
                    // If a mutating tool is being called, skip and return a fake "would do X" result.
                    if (context.Function.Name == "GetShippingCost") // pretend it's mutating
                    {
                        Log("dry", $"× {context.Function.Name} suppressed (dry-run)");
                        return $$"""{"dryRun":true,"would":"call {{context.Function.Name}}"}""";
                    }
                    return await next(context, c);
                })
            .Build();

        Ui.User("Quote me shipping for SKU-7 from Berlin to Munich.");
        var dryResp = await dryRunAgent.RunAsync(
            "Quote me shipping for SKU-7 from Berlin to Munich.",
            cancellationToken: ct);
        Ui.AgentPrefix("DryRunMode");
        Console.WriteLine(dryResp.Text);

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • Three layers, three scopes. Always pick the smallest one that fits.");
        Console.WriteLine("  • Agent Run middleware → per-turn metrics, audit, gating.");
        Console.WriteLine("  • Function Invocation middleware → per-tool policy, dry-run, arg rewrite.");
        Console.WriteLine("  • IChatClient middleware → wire-level (PII, retry, prompt injection).");
        Console.WriteLine("  • Streaming overload exists for run middleware. Provide both unless");
        Console.WriteLine("    you accept that streaming will degrade to non-streaming when only");
        Console.WriteLine("    the non-streaming overload is set.");
        Console.WriteLine("  • Function Invocation middleware needs FunctionInvokingChatClient");
        Console.WriteLine("    under the hood (ChatClientAgent provides it automatically).");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 14 (security middleware — redact/guard/rate-limit),");
        Console.WriteLine("                SC 17 (cost middleware — accountant/budget/cache/route),");
        Console.WriteLine("                SC 24 (declarative agents — middleware still wires around them).");
    }

    // -----------------------------------------------------------------
    // Tools — deterministic stubs so the demo is reproducible.
    // -----------------------------------------------------------------

    [Description("Returns shipping cost in EUR for a parcel between two cities.")]
    private static string GetShippingCost(
        [Description("Weight in kilograms.")] double weightKg,
        [Description("Origin city.")] string origin,
        [Description("Destination city.")] string destination) =>
        $$"""{"weightKg":{{weightKg}},"origin":"{{origin}}","destination":"{{destination}}","priceEur":{{(8.50 + weightKg * 1.20):0.00}}}""";

    [Description("Returns stock level for a given SKU.")]
    private static string GetInventory(
        [Description("Stock-keeping unit, e.g. 'SKU-7'.")] string sku) =>
        $$"""{"sku":"{{sku}}","onHand":42,"reserved":3,"available":39}""";

    private static void Log(string layer, string text)
    {
        Console.ForegroundColor = layer switch
        {
            "run" => ConsoleColor.Cyan,
            "fn " => ConsoleColor.Yellow,
            "chat" => ConsoleColor.DarkGray,
            "dry" => ConsoleColor.Magenta,
            _ => ConsoleColor.Gray,
        };
        Console.WriteLine($"    [{layer}] {text}");
        Console.ResetColor();
    }
}
