using AgentDemo.Scenarios;
using AgentDemo.Support;

// AgentDemo — a step-by-step walkthrough of Microsoft Agent Framework
// targeting OpenAI directly. Pick a scenario from the menu or pass its
// number as a CLI argument: `dotnet run -- 1` runs Scenario 01 (Basic agent).

var scenarios = new IScenario[]
{
    // Foundations
    new Scenario00_LibraryOverview(),
    new Scenario01_BasicAgent(),
    new Scenario02_MultipleProviders(),
    new Scenario03_ToolsAndStructuredOutputs(),
    // Extending agents
    new Scenario04_ContextProviders(),
    new Scenario05_SessionPersistence(),
    new Scenario06_AgentMiddleware(),
    new Scenario07_HostedTools(),
    new Scenario08_MCPTools(),
    new Scenario09_AgentSkills(),
    // Composition
    new Scenario10_Workflows(),
    new Scenario11_DynamicAgentTeams(),
    new Scenario12_AgentToAgent(),
    // Quality, safety, observability
    new Scenario13_HumanInTheLoop(),
    new Scenario14_SecurityPrivacy(),
    new Scenario15_Evaluation(),
    new Scenario16_Observability(),
    // Production cross-cutting
    new Scenario17_CostCachingRouting(),
    new Scenario18_EnterpriseAuthTenancy(),
    new Scenario19_AdvancedPII(),
    // Policy and compliance
    new Scenario20_PolicyEngine(),
    new Scenario21_RedTeamSafety(),
    new Scenario22_GDPRUserRights(),
    new Scenario23_EUAICompliance(),
    // Declarative + UI
    new Scenario24_DeclarativeAgents(),
    new Scenario25_DeclarativeWorkflows(),
    new Scenario26_AGUI(),
};

AppConfig config;
try
{
    config = AppConfig.Load();
}
catch (Exception ex)
{
    Ui.Error(ex.Message);
    return 1;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

if (args.Length > 0)
{
    if (!TryFind(args[0], out var picked))
    {
        Ui.Error($"Unknown scenario '{args[0]}'.");
        PrintMenu();
        return 2;
    }
    await Run(picked!);
    return 0;
}

while (!cts.IsCancellationRequested)
{
    PrintMenu();
    Console.Write("\nSelect a scenario (number, or 'q' to quit): ");
    var input = Console.ReadLine()?.Trim();
    if (string.IsNullOrEmpty(input) || input.Equals("q", StringComparison.OrdinalIgnoreCase))
        break;

    if (!TryFind(input, out var picked))
    {
        Ui.Error($"Unknown scenario '{input}'.");
        continue;
    }

    await Run(picked!);

    Console.WriteLine();
    Console.Write("Press Enter to return to menu...");
    Console.ReadLine();
    Console.Clear();
}

return 0;

bool TryFind(string input, out IScenario? scenario)
{
    scenario = scenarios.FirstOrDefault(s =>
        s.Number == input || s.Number == input.PadLeft(2, '0'));
    return scenario is not null;
}

void PrintMenu()
{
    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("Microsoft Agent Framework — Step-by-step demos");
    Console.ResetColor();
    Console.ForegroundColor = ConsoleColor.DarkGray;
    Console.WriteLine($"Active provider: {config.ProviderDisplayName}");
    Console.WriteLine("  Switch with: AGENT_PROVIDER=openai|ollama|foundrylocal  (or 'Agent:Provider' in appsettings.json)");
    Console.ResetColor();
    Console.WriteLine();
    foreach (var s in scenarios)
    {
        Console.Write($"  {s.Number}  ");
        Console.ForegroundColor = ConsoleColor.White;
        Console.Write(s.Title.PadRight(36));
        Console.ResetColor();
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(s.OneLiner);
        Console.ResetColor();
    }
}

async Task Run(IScenario scenario)
{
    try
    {
        await scenario.RunAsync(config, cts.Token);
    }
    catch (OperationCanceledException)
    {
        Ui.Note("Cancelled by user.");
    }
    catch (Exception ex)
    {
        Ui.Error($"\nScenario failed: {ex.GetType().Name}: {ex.Message}");
        if (Environment.GetEnvironmentVariable("AGENTDEMO_VERBOSE") == "1")
            Ui.Error(ex.ToString());
    }
}
