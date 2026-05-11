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
}
