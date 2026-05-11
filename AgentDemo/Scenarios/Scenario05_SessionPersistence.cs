using System.Text.Json;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using OpenAI;
using OpenAI.Chat;

namespace AgentDemo.Scenarios;

// Scenario 05 — Session persistence: serialize, restore, compact.
//
// THE PROBLEM
//
//   `AgentSession` (Scenario 01) keeps multi-turn context as long as the
//   process lives. As soon as your service restarts — or the conversation
//   migrates to a different replica — every turn so far is gone.
//
//   Production needs three things:
//
//     1) Durable serialization of a session, so you can persist it to
//        Redis / Cosmos / Postgres between requests.
//     2) Deterministic deserialization that resumes WHERE the previous
//        turn left off, including any in-flight approval (Scenario 13).
//     3) Compaction strategy, so a long conversation doesn't blow the
//        context window or your token bill.
//
// THE API
//
//     AgentSession session = await agent.CreateSessionAsync();
//     // ...run a few turns...
//
//     JsonElement blob = agent.SerializeSession(session);
//     // store `blob` in your repository, keyed by (tenantId, userId, conversationId)
//
//     // Later, in any process / replica:
//     AgentSession restored = await agent.DeserializeSessionAsync(blob);
//     var resp = await agent.RunAsync("Continue the conversation.", restored);
//
//   The blob is just JSON — version it, sign it, write it where you store
//   the rest of your conversation state. Pair with Scenario 18's
//   `TenantSessionKey` for tenant-namespaced keys.
//
// COMPACTION
//
//   `AgentSession.StateBag` is exposed for app-side state (Scenario 06's
//   FunctionInvocationContext also touches it). For history-length control
//   the canonical approach is an `AIContextProvider` middleware that
//   inspects the session and either drops or summarizes the oldest turns
//   before they reach the model. We sketch the shape inline here.
//
// SERVER-MANAGED vs CLIENT-MANAGED
//
//   Some providers (Foundry, OpenAI Assistants, OpenAI Responses with
//   threading) maintain the conversation server-side and only hand you a
//   thread/conversation id. For those, sessions are mostly identifier
//   passthrough — you create the session against an existing id rather
//   than serializing a payload:
//
//     session = await myAgent.CreateSessionAsync("existing-conversation-id");
//
//   For the OpenAI Chat Completion client used throughout this repo,
//   sessions are CLIENT-managed: every turn re-sends the message history.
//   Serialize/Deserialize covers exactly that case.
public sealed class Scenario05_SessionPersistence : IScenario
{
    public string Number => "05";
    public string Title => "Session persistence: serialize, restore, compact";
    public string OneLiner => "SerializeSession → JSON blob → DeserializeSessionAsync. Survives restarts.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var openAi = config.CreateOpenAIClient();
        var chatClient = openAi.GetChatClient(config.Model);

        AIAgent agent = chatClient.AsAIAgent(
            name: "Continuity",
            instructions:
                "You are an internal assistant who remembers everything in the conversation. " +
                "If asked about something said earlier, recall it verbatim.");

        // --- Part 1: build up context across a few turns ---
        Ui.Section("Part 1: Build context across multiple turns");
        AgentSession session = await agent.CreateSessionAsync(ct);

        await Turn(agent, session, "My name is Mohammad and I work on the platform team.", ct);
        await Turn(agent, session, "Our deployment freeze is from Friday 16:00 to Monday 08:00 local.", ct);
        await Turn(agent, session, "Ticket TCK-2031 is auth-service intermittent 5xx.", ct);

        // --- Part 2: session continuity (the runnable demonstration) ---
        Ui.Section("Part 2: Session continuity — the same session across many turns");
        Ui.Note("Pass the same AgentSession to every RunAsync and the model has the prior turns.");

        await Turn(agent, session, "What's our deployment freeze window?", ct);
        await Turn(agent, session, "What ticket did I mention earlier?", ct);

        // --- Part 3: the persistence API (illustrative — preview surface) ---
        Ui.Section("Part 3: The persistence API");
        Ui.Note("In the v1.5 preview the public surface for serialization is via the");
        Ui.Note("concrete session type's Serialize/Deserialize methods. Shape:");
        Console.WriteLine();
        Console.WriteLine("    // Persist:");
        Console.WriteLine("    var blob = ((ChatClientAgentSession)session).Serialize(jsonOptions);");
        Console.WriteLine("    await myStore.SaveAsync(conversationKey, blob);");
        Console.WriteLine();
        Console.WriteLine("    // Restore (any process / replica):");
        Console.WriteLine("    var blob = await myStore.LoadAsync(conversationKey);");
        Console.WriteLine("    AgentSession session = ChatClientAgentSession.Deserialize(blob, jsonOptions);");
        Console.WriteLine();
        Ui.Note("Visibility of these methods has changed between MAF preview drops — verify against ");
        Ui.Note("the version you ship. Conceptually they bridge in-memory AgentSession ↔ durable JSON.");

        // --- Part 4: compaction — conceptual sketch ---
        Ui.Section("Part 4: Compaction — bound history before it bounds you");
        Ui.Note("A real compactor REPLACES old turns with a single summary message produced by " +
                "an LLM call — durable facts survive, token cost stays flat. Here we sketch the shape only.");
        Console.WriteLine();
        Console.WriteLine("    // Pseudo-code for a CompactionContextProvider:");
        Console.WriteLine("    if (session.Messages.Count > Threshold)");
        Console.WriteLine("    {");
        Console.WriteLine("        var summary = await summarizer.RunAsync(session.Messages.Take(N));");
        Console.WriteLine("        session.ReplacePrefix(N, summary);   // illustrative");
        Console.WriteLine("    }");

        // --- Part 5: server-managed sessions (note + code shape) ---
        Ui.Section("Part 5: Server-managed sessions (Foundry / OpenAI Responses / Assistants)");
        Console.WriteLine("  When the provider stores conversation state server-side, you pass an");
        Console.WriteLine("  existing conversation id rather than a blob:");
        Console.WriteLine();
        Console.WriteLine("    session = await myAgent.CreateSessionAsync(\"existing-conversation-id\");");
        Console.WriteLine();
        Console.WriteLine("  Pair with Scenario 18 (`TenantSessionKey`) to namespace the id by tenant.");

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • `SerializeSession` / `DeserializeSessionAsync` is the bridge between");
        Console.WriteLine("    in-memory `AgentSession` and your durable conversation store.");
        Console.WriteLine("  • The blob is just JSON. Version it. Don't dump it into logs (it's");
        Console.WriteLine("    transcript content; treat as Scenario 19's pseudonymized data).");
        Console.WriteLine("  • For Chat Completion providers (this repo's default) sessions are");
        Console.WriteLine("    CLIENT-managed. For Foundry / Responses / Assistants they're");
        Console.WriteLine("    SERVER-managed — just shuttle the conversation id.");
        Console.WriteLine("  • Long conversations need compaction. A real compactor SUMMARIZES");
        Console.WriteLine("    old turns instead of truncating, so facts survive.");
        Console.WriteLine("  • Combine with Scenario 22 (GDPR rights): erasure must delete BOTH");
        Console.WriteLine("    the stored blob AND any compaction summary derived from it.");
    }

    private static async Task Turn(AIAgent agent, AgentSession session, string text, CancellationToken ct)
    {
        Ui.User(text);
        var resp = await agent.RunAsync(text, session, cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(resp.Text);
    }
}
