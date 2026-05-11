using AgentDemo.Support;
using Microsoft.Agents.AI;
using OpenAI;
using OpenAI.Chat;

namespace AgentDemo.Scenarios;

// Scenario 01 — The simplest possible agent.
//
// WHAT this shows
//   • Creating an AIAgent from an OpenAI ChatClient via .AsAIAgent()
//   • One-shot RunAsync vs. streaming RunStreamingAsync
//   • Multi-turn conversations using AgentSession (the agent's memory of a chat)
//
// WHEN to use this pattern
//   • You need an LLM-backed conversation with no tools, no extra context,
//     no orchestration — just a system prompt and a model.
//   • This is the foundation. Every other scenario layers on top of it.
//
// WHY AIAgent / AsAIAgent
//   • Decouples your code from the provider. Swap the OpenAIClient for
//     AzureOpenAIClient or AIProjectClient and the rest of the code is identical.
//   • AsAIAgent returns an AIAgent — the contract that workflows, evaluators,
//     and middleware target. Stay on this abstraction; resist the urge to
//     pin to the underlying provider type.
public sealed class Scenario01_BasicAgent : IScenario
{
    public string Number => "01";
    public string Title => "Basic agent: one-shot, streaming, sessions";
    public string OneLiner => "AsAIAgent, RunAsync, RunStreamingAsync, AgentSession.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        // 1) Build the OpenAI ChatClient and turn it into an AIAgent.
        //    The AsAIAgent extension lives in OpenAI.Chat (provided by
        //    Microsoft.Agents.AI.OpenAI), hence the using above.
        var openAi = config.CreateOpenAIClient();
        ChatClient chatClient = openAi.GetChatClient(config.Model);

        AIAgent agent = chatClient.AsAIAgent(
            name: "Concierge",
            instructions:
                "You are a concise software-engineering concierge. " +
                "Answer in <=3 sentences unless the user explicitly asks for detail. " +
                "If a question is ambiguous, ask one clarifying question instead of guessing.");

        // --- Part 1: One-shot, non-streaming ---
        Ui.Section("Part 1: One-shot RunAsync");
        Ui.Note("Best for: backend tasks, batch jobs, anywhere you don't need partial output.");

        Ui.User("In one sentence, when should I prefer SSE over WebSockets?");
        AgentResponse response = await agent.RunAsync(
            "In one sentence, when should I prefer SSE over WebSockets?",
            cancellationToken: ct);

        Ui.AgentPrefix("Concierge");
        Console.WriteLine(response.Text);

        // --- Part 2: Streaming ---
        Ui.Section("Part 2: Streaming RunStreamingAsync");
        Ui.Note("Best for: chat UIs. You yield token-by-token as the model produces them.");

        Ui.User("Give me three bullet points: why use dependency injection?");
        Ui.AgentPrefix("Concierge");
        await foreach (var update in agent.RunStreamingAsync(
            "Give me three bullet points: why use dependency injection?",
            cancellationToken: ct))
        {
            // Each update is an AgentResponseUpdate carrying delta content,
            // tool calls, role transitions, etc. The .ToString() override
            // gives you the text delta — fine for a console UI. For a real
            // app you'd inspect update.Contents to render tool calls, etc.
            Console.Write(update);
        }
        Console.WriteLine();

        // --- Part 3: Multi-turn with AgentSession ---
        Ui.Section("Part 3: Multi-turn with AgentSession");
        Ui.Note("AgentSession holds chat history. Without it, every Run is a clean room.");

        AgentSession session = await agent.CreateSessionAsync(ct);

        await Turn(agent, session, "My name is Mohammad and I'm working on a DevOps assistant.", ct);
        await Turn(agent, session, "What did I just tell you my name was?", ct);
        await Turn(agent, session, "Suggest a single next step for the project I mentioned.", ct);

        Ui.Section("Takeaways");
        Console.WriteLine("  • AIAgent is the abstraction — keep it provider-agnostic.");
        Console.WriteLine("  • Use streaming for UIs; one-shot for backend pipelines.");
        Console.WriteLine("  • Pass an AgentSession to retain history; create one per conversation.");
    }

    private static async Task Turn(AIAgent agent, AgentSession session, string userText, CancellationToken ct)
    {
        Ui.User(userText);
        var resp = await agent.RunAsync(userText, session, cancellationToken: ct);
        Ui.AgentPrefix("Concierge");
        Console.WriteLine(resp.Text);
    }
}
