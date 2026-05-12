using Microsoft.Agents.AI;

namespace AgentDemo.Support;

public static class Ui
{
    public static void Header(string scenarioNumber, string title)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine();
        Console.WriteLine(new string('=', 70));
        Console.WriteLine($"  Scenario {scenarioNumber}: {title}");
        Console.WriteLine(new string('=', 70));
        Console.ResetColor();
    }

    public static void Note(string text)
    {
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine($"# {text}");
        Console.ResetColor();
    }

    public static void Section(string text)
    {
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"--- {text} ---");
        Console.ResetColor();
    }

    public static void User(string text)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.Write("user> ");
        Console.ResetColor();
        Console.WriteLine(text);
    }

    public static void AgentPrefix(string name = "agent")
    {
        Console.ForegroundColor = ConsoleColor.Magenta;
        Console.Write($"{name}> ");
        Console.ResetColor();
    }

    public static void Error(string text)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine(text);
        Console.ResetColor();
    }

    // One turn against the agent: print the user line, run, print the reply.
    // Pass a session to continue an existing conversation; omit it for a
    // stateless one-shot. Used by every scenario that does Q→A dialog.
    public static async Task RunTurnAsync(
        AIAgent agent,
        string text,
        CancellationToken ct,
        AgentSession? session = null)
    {
        User(text);
        var resp = session is null
            ? await agent.RunAsync(text, cancellationToken: ct)
            : await agent.RunAsync(text, session, cancellationToken: ct);
        AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(resp.Text);
    }

    // Same shape but catches and prints exceptions instead of propagating —
    // useful for scenarios that deliberately trigger guardrail/policy errors
    // (PII redaction, prompt-injection block, approval-required tools) and
    // want the demo to keep running after each attempt.
    public static async Task TryRunTurnAsync(
        AIAgent agent,
        string text,
        CancellationToken ct,
        AgentSession? session = null,
        string errorTag = "error")
    {
        User(text);
        try
        {
            var resp = session is null
                ? await agent.RunAsync(text, cancellationToken: ct)
                : await agent.RunAsync(text, session, cancellationToken: ct);
            AgentPrefix(agent.Name ?? "agent");
            Console.WriteLine(resp.Text);
        }
        catch (Exception ex)
        {
            Error($"[{errorTag}] {ex.Message}");
        }
    }
}
