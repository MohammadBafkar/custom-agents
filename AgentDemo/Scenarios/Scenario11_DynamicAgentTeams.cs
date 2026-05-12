using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using OpenAI.Chat;

namespace AgentDemo.Scenarios;

// Scenario 11 -- Dynamic teams: prompt-selected agent count + topology.
//
// THE PROBLEM
//   Static workflows are excellent when the path is known. But product,
//   architecture, and incident-analysis work often starts with an open-ended
//   request: "Use four reviewers", "split this among specialists", or "decide
//   how many agents we need." In that case the first agent should produce a
//   plan: team size, roles, topology, and output contracts.
//
// WHAT this shows
//   • Prompt-controlled same-type agents: "@reviewer x4" becomes four reviewer
//     workers with the same base instructions and different focuses.
//   • Orchestrator-controlled team sizing: without an explicit count, the
//     planner chooses the number of workers and whether they run in parallel,
//     sequentially, or as a debate.
//   • Dynamic execution in plain C#: Task.WhenAll for parallel fan-out, a baton
//     for sequential hand-off, and one final synthesizer for the answer.
//
// WHEN to use this pattern
//   • Use it for variable-scope work where the user can ask for "3 critics" or
//     the system should scale effort to complexity.
//   • Prefer Scenario 10 workflows when the topology is stable and should be
//     inspected, checkpointed, or resumed.
public sealed class Scenario11_DynamicAgentTeams : IScenario
{
    public string Number => "11";
    public string Title => "Adaptive orchestration: dynamic agent teams";
    public string OneLiner => "Planner agent chooses same-type workers, topology, and parallelism.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var chatClient = config.CreateChatClient();

        AIAgent planner = chatClient.AsAIAgent(
            name: "Orchestrator",
            instructions:
                "You design agent teams for software-engineering tasks. " +
                "Return a practical plan with 1-5 worker agents. " +
                "If the prompt explicitly requests a worker count, honor it. " +
                "Use topology 'parallel' for independent perspectives, 'sequential' for staged work, " +
                "and 'debate' when disagreement is valuable. " +
                "Each worker must have a short role, focus, and output contract.");

        const string explicitRequest =
            "We are deciding whether to release auth-service 1.4.2 tonight. " +
            "Use @reviewer x4 with security, reliability, product-impact, and rollout-risk perspectives. " +
            "Return a concise recommendation.";

        Ui.Section("Part 1: user controls same-type worker count");
        Ui.Note("The '@reviewer x4' mention is parsed and used as a hard constraint on the planner.");
        await RunDynamicTeamAsync(chatClient, planner, explicitRequest, ct);

        const string autonomousRequest =
            "Plan the next two-week improvement sprint for our DevOps assistant. " +
            "Decide how many specialist agents are needed and whether they should run in parallel or sequentially.";

        Ui.Section("Part 2: orchestrator chooses team size and topology");
        Ui.Note("No explicit count here. The planner picks worker count, roles, and execution style.");
        await RunDynamicTeamAsync(chatClient, planner, autonomousRequest, ct);

        Ui.Section("Takeaways");
        Console.WriteLine("  • Prompt mentions are useful product controls: '@reviewer x4', '@critic x2', '@tester x3'.");
        Console.WriteLine("  • Let the orchestrator choose team size when scope is unknown, but cap it in code.");
        Console.WriteLine("  • Use parallel fan-out for independent perspectives; sequential hand-off for staged refinement.");
        Console.WriteLine("  • Keep the final synthesis separate from worker output so disagreement is visible.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 10 (graph workflows — explicit topology when you know it),");
        Console.WriteLine("                SC 12 (A2A handoff — same routing idea across a service boundary).");
    }

    private static async Task RunDynamicTeamAsync(
        ChatClient chatClient,
        AIAgent planner,
        string request,
        CancellationToken ct)
    {
        Ui.User(request);

        AgentResponse<TeamPlan> planResponse = await planner.RunAsync<TeamPlan>(request, cancellationToken: ct);
        TeamPlan plan = NormalizePlan(planResponse.Result, request);

        Ui.AgentPrefix("Orchestrator");
        Console.WriteLine(JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true }));

        List<WorkerResult> workerResults = plan.Topology.ToLowerInvariant() switch
        {
            "sequential" => await RunSequentialAsync(chatClient, plan, request, ct),
            "debate" => await RunParallelAsync(chatClient, plan, request, ct),
            _ => await RunParallelAsync(chatClient, plan, request, ct),
        };

        Ui.Section("Worker outputs");
        foreach (var result in workerResults)
        {
            Ui.AgentPrefix(result.AgentName);
            Console.WriteLine(result.Text);
        }

        AIAgent synthesizer = chatClient.AsAIAgent(
            name: "LeadSynthesizer",
            instructions:
                "You synthesize multiple agent outputs into an executive answer. " +
                "Call out disagreements. End with a crisp recommendation and next action.");

        var synthesisPrompt =
            "Original request:\n" + request +
            "\n\nTeam plan:\n" + JsonSerializer.Serialize(plan) +
            "\n\nWorker outputs:\n" + string.Join("\n\n", workerResults.Select(r => $"## {r.AgentName}\n{r.Text}"));

        AgentResponse final = await synthesizer.RunAsync(synthesisPrompt, cancellationToken: ct);
        Ui.Section("Final synthesis");
        Ui.AgentPrefix("LeadSynthesizer");
        Console.WriteLine(final.Text);
    }

    private static async Task<List<WorkerResult>> RunParallelAsync(
        ChatClient chatClient,
        TeamPlan plan,
        string request,
        CancellationToken ct)
    {
        var tasks = plan.Agents
            .Select((slot, index) => RunWorkerAsync(chatClient, slot, index + 1, request, ct))
            .ToArray();

        return (await Task.WhenAll(tasks)).ToList();
    }

    private static async Task<List<WorkerResult>> RunSequentialAsync(
        ChatClient chatClient,
        TeamPlan plan,
        string request,
        CancellationToken ct)
    {
        var results = new List<WorkerResult>();
        var baton = request;

        for (var i = 0; i < plan.Agents.Count; i++)
        {
            var result = await RunWorkerAsync(chatClient, plan.Agents[i], i + 1, baton, ct);
            results.Add(result);
            baton =
                "Original request:\n" + request +
                "\n\nPrevious worker output:\n" + result.Text +
                "\n\nImprove or extend this according to your role.";
        }

        return results;
    }

    private static async Task<WorkerResult> RunWorkerAsync(
        ChatClient chatClient,
        AgentSlot slot,
        int index,
        string request,
        CancellationToken ct)
    {
        var agentName = $"{slot.Role.Replace(' ', '_')}_{index:00}";
        AIAgent worker = chatClient.AsAIAgent(
            name: agentName,
            instructions:
                $"You are a {slot.Role}. Focus: {slot.Focus}. " +
                $"Output contract: {slot.OutputContract}. " +
                "Be concrete, skeptical, and concise.");

        AgentResponse response = await worker.RunAsync(request, cancellationToken: ct);
        return new WorkerResult(agentName, response.Text ?? "");
    }

    private static TeamPlan NormalizePlan(TeamPlan? plan, string request)
    {
        plan ??= new TeamPlan();
        plan.Goal = string.IsNullOrWhiteSpace(plan.Goal) ? request : plan.Goal.Trim();
        plan.Topology = NormalizeTopology(plan.Topology);

        if (plan.Agents.Count == 0)
        {
            plan.Agents.Add(new AgentSlot
            {
                Role = "Reviewer",
                Focus = "overall correctness and risk",
                OutputContract = "3 bullets: strengths, risks, recommendation",
            });
        }

        if (TryReadMentionedCount(request, out var mentionedRole, out var count))
        {
            var focuses = ExtractFocuses(request, count);
            plan.Agents = Enumerable.Range(0, count)
                .Select(i => new AgentSlot
                {
                    Role = mentionedRole,
                    Focus = i < focuses.Count ? focuses[i] : $"perspective {i + 1}",
                    OutputContract = "3 bullets: finding, risk, recommendation",
                })
                .ToList();
            plan.Topology = "parallel";
        }

        plan.Agents = plan.Agents.Take(5).ToList();
        foreach (var slot in plan.Agents)
        {
            slot.Role = Clean(slot.Role, "Reviewer");
            slot.Focus = Clean(slot.Focus, "general quality");
            slot.OutputContract = Clean(slot.OutputContract, "short bullets with a recommendation");
        }

        plan.MaxParallelism = plan.Topology == "sequential"
            ? 1
            : Math.Clamp(plan.MaxParallelism <= 0 ? plan.Agents.Count : plan.MaxParallelism, 1, plan.Agents.Count);
        plan.CommunicationStyle = string.IsNullOrWhiteSpace(plan.CommunicationStyle)
            ? "orchestrator-mediated"
            : plan.CommunicationStyle.Trim();
        plan.WhenToUse = string.IsNullOrWhiteSpace(plan.WhenToUse)
            ? "Use when the scope is variable and independent perspectives improve quality."
            : plan.WhenToUse.Trim();

        return plan;
    }

    private static string NormalizeTopology(string? topology)
    {
        var t = topology?.Trim().ToLowerInvariant();
        return t is "sequential" or "debate" or "parallel" ? t : "parallel";
    }

    private static bool TryReadMentionedCount(string request, out string role, out int count)
    {
        var match = Regex.Match(request, @"@(?<role>[a-zA-Z][a-zA-Z0-9_-]*)\s*x(?<count>[1-9])");
        if (!match.Success)
        {
            role = "Reviewer";
            count = 0;
            return false;
        }

        role = CultureName(match.Groups["role"].Value);
        count = Math.Clamp(int.Parse(match.Groups["count"].Value), 1, 5);
        return true;
    }

    private static List<string> ExtractFocuses(string request, int count)
    {
        var known = new[]
        {
            "security",
            "reliability",
            "product-impact",
            "rollout-risk",
            "cost",
            "operations",
            "developer-experience",
        };
        var hits = known.Where(k => request.Contains(k, StringComparison.OrdinalIgnoreCase)).ToList();
        while (hits.Count < count)
            hits.Add($"perspective {hits.Count + 1}");
        return hits.Take(count).ToList();
    }

    private static string CultureName(string value) =>
        string.Join(' ', value.Replace('-', ' ').Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));

    private static string Clean(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private sealed record WorkerResult(string AgentName, string Text);

    public sealed class TeamPlan
    {
        [Description("The user's goal, restated in one sentence.")]
        public string Goal { get; set; } = "";

        [Description("One of: parallel, sequential, debate.")]
        public string Topology { get; set; } = "parallel";

        [Description("Maximum number of workers that may run concurrently.")]
        public int MaxParallelism { get; set; } = 1;

        [Description("Worker agents to create.")]
        public List<AgentSlot> Agents { get; set; } = new();

        [Description("How workers communicate: orchestrator-mediated, shared-blackboard, handoff, or a2a.")]
        public string CommunicationStyle { get; set; } = "orchestrator-mediated";

        [Description("Short guidance for when this plan shape is appropriate.")]
        public string WhenToUse { get; set; } = "";
    }

    public sealed class AgentSlot
    {
        [Description("Short role name, such as Reviewer, Security Reviewer, Writer, Tester.")]
        public string Role { get; set; } = "Reviewer";

        [Description("The perspective this worker should focus on.")]
        public string Focus { get; set; } = "general quality";

        [Description("The shape of this worker's output.")]
        public string OutputContract { get; set; } = "short bullets with a recommendation";
    }
}
