using System.ComponentModel;
using System.Text.Json;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace AgentDemo.Scenarios;

// Scenario 13 — Human-in-the-loop and approvals.
//
// THE PROBLEM
//   Some tools have consequences: pushing a deployment, refunding money,
//   deleting records, sending emails. You don't want a hallucinating model
//   to "just do it". You want a person to approve.
//
// THE PATTERN (single agent)
//   • Wrap sensitive AIFunctions in ApprovalRequiredAIFunction.
//   • When the model decides to call one, it does NOT execute. Instead the
//     run returns with a ToolApprovalRequestContent in the response.
//   • Your app shows it to a human, gets a yes/no, then sends back a
//     ToolApprovalResponseContent in a new User message on the SAME session.
//   • The framework continues the run, executes the function (or rejects), and
//     gives you the final answer.
//
// THE PATTERN (in a workflow)
//   • Same wrapping. The workflow surfaces a RequestInfoEvent carrying a
//     ToolApprovalRequestContent. You inspect, decide, then call SendResponseAsync.
//
// REAL-WORLD considerations
//   • Persist the pending request out of process (DB, queue) so approval can
//     come hours later from a different request.
//   • Approval surfaces are products: Slack message, email link, web modal.
//     None of that lives in the agent layer — the agent yields decision points.
public sealed class Scenario13_HumanInTheLoop : IScenario
{
    public string Number => "13";
    public string Title => "Human-in-the-loop and tool approvals";
    public string OneLiner => "ApprovalRequiredAIFunction → ToolApprovalRequestContent.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var openAi = config.CreateOpenAIClient();
        ChatClient chatClient = openAi.GetChatClient(config.Model);

        // Build the toolset.
        //   • GetWeather: cheap, safe → executes automatically.
        //   • TriggerDeployment: dangerous → requires approval.
        AIFunction safeWeather = AIFunctionFactory.Create(GetWeather);
        AIFunction risky = AIFunctionFactory.Create(TriggerDeployment);
        AIFunction approvalRequiredDeploy = new ApprovalRequiredAIFunction(risky);

        AIAgent agent = chatClient.AsAIAgent(
            name: "DeployBot",
            instructions:
                "You help with deployments. Use tools when needed. " +
                "If a tool requires approval, propose it; the user will decide.",
            tools: new List<AITool> { safeWeather, approvalRequiredDeploy });

        AgentSession session = await agent.CreateSessionAsync(ct);

        // Step 1: a normal turn — model uses the safe tool.
        Ui.Section("Step 1: a non-sensitive call (no approval needed)");
        await Turn(agent, session, "What's the weather in Munich? Use the tool.", ct);

        // Step 2: a sensitive turn — model will ask to deploy.
        Ui.Section("Step 2: a sensitive call (approval required)");
        Ui.User("Deploy version 1.4.2 to production.");
        var response = await agent.RunAsync("Deploy version 1.4.2 to production.", session, cancellationToken: ct);

        // The framework returns approval requests in the response contents.
        var approvalRequests = response.Messages
            .SelectMany(m => m.Contents)
            .OfType<ToolApprovalRequestContent>()
            .ToList();

        if (approvalRequests.Count == 0)
        {
            Ui.AgentPrefix("DeployBot");
            Console.WriteLine(response.Text);
            Ui.Note("Model did not request a sensitive tool. (Models vary — try again.)");
            return;
        }

        // Step 3: show the request to the user and collect a decision.
        // The ToolCall property is the base ToolCallContent — for function
        // tools it's a FunctionCallContent which carries Name and Arguments.
        Ui.Section("Step 3: present the request, ask the human");
        foreach (var req in approvalRequests)
        {
            var fn = req.ToolCall as FunctionCallContent;
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[approval needed] tool={fn?.Name ?? "(unknown)"}  args={JsonSerializer.Serialize(fn?.Arguments)}");
            Console.ResetColor();
        }

        // In a real app this would be a Slack button, a web UI, an email link.
        // Here we just ask in the console.
        Console.Write("Approve? [y/N]: ");
        var verdict = Console.ReadLine();
        var approved = string.Equals(verdict?.Trim(), "y", StringComparison.OrdinalIgnoreCase);
        Ui.Note(approved ? "Approving..." : "Rejecting...");

        // Step 4: send the decision back as a User message on the same session.
        var approvalContents = approvalRequests
            .Select(req => (AIContent)req.CreateResponse(approved))
            .ToList();
        var followUp = new ChatMessage(ChatRole.User, approvalContents);

        Ui.Section("Step 4: continue the run with the decision");
        var final = await agent.RunAsync(followUp, session, cancellationToken: ct);
        Ui.AgentPrefix("DeployBot");
        Console.WriteLine(final.Text);

        Ui.Section("Takeaways");
        Console.WriteLine("  • One wrap: new ApprovalRequiredAIFunction(fn). The framework handles the rest.");
        Console.WriteLine("  • The agent yields decision points; your app owns the approval UI.");
        Console.WriteLine("  • For long-lived approvals, persist the session (Cosmos chat-history provider or your own).");
        Console.WriteLine("  • In workflows, the equivalent is RequestInfoEvent + ToolApprovalRequestContent.");
    }

    private static async Task Turn(AIAgent agent, AgentSession session, string text, CancellationToken ct)
    {
        Ui.User(text);
        var resp = await agent.RunAsync(text, session, cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(resp.Text);
    }

    // --- Tools ---

    [Description("Returns weather for a city.")]
    private static string GetWeather(string city) =>
        $"{{\"city\":\"{city}\",\"tempC\":14,\"conditions\":\"overcast\"}}";

    [Description("Triggers a production deployment for the given service version. Has real side effects.")]
    private static string TriggerDeployment(
        [Description("Semver, e.g. '1.4.2'.")] string version,
        [Description("Target environment, e.g. 'production'.")] string environment) =>
        $"{{\"status\":\"started\",\"version\":\"{version}\",\"environment\":\"{environment}\"}}";
}
