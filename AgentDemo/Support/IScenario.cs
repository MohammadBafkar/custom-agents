namespace AgentDemo.Support;

public interface IScenario
{
    string Number { get; }
    string Title { get; }
    string OneLiner { get; }
    Task RunAsync(AppConfig config, CancellationToken ct);
}
