using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using ProductionAssistant.Agent.ContextProviders;
using ProductionAssistant.Agent.Middleware;
using ProductionAssistant.Agent.Tools;

namespace ProductionAssistant.Agent;

// Single place that knows how to assemble the assistant. Returned as an
// AIAgent so endpoints stay decoupled from the framework specifics.
public sealed class DevOpsAssistantFactory
{
    public const string OtelSourceName = "ProductionAssistant.Agent";

    private readonly OpenAIClient _openAi;
    private readonly string _model;
    private readonly bool _enableSensitiveData;

    public DevOpsAssistantFactory(IConfiguration config)
    {
        var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY")
                     ?? config["OpenAI:ApiKey"]
                     ?? throw new InvalidOperationException(
                         "OPENAI_API_KEY is not set. Export it or set OpenAI:ApiKey in user-secrets.");
        _openAi = new OpenAIClient(apiKey);
        _model = config["OpenAI:Model"] ?? "gpt-4o-mini";
        _enableSensitiveData = bool.TryParse(config["Telemetry:EnableSensitiveData"], out var b) && b;
    }

    public AIAgent Create()
    {
        ChatClient chatClient = _openAi.GetChatClient(_model);

        // Tool registry.
        //   Safe tools execute automatically. Mutating tools are wrapped in
        //   ApprovalRequiredAIFunction so a human must approve each call.
        var tools = new List<AITool>
        {
            // Read-only
            AIFunctionFactory.Create(DevOpsTools.ListPullRequests),
            AIFunctionFactory.Create(DevOpsTools.GetBuildStatus),
            AIFunctionFactory.Create(DevOpsTools.ListIncidents),
            AIFunctionFactory.Create(DevOpsTools.GetServiceMetrics),

            // Mutating — must be approved by a human.
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create(DevOpsTools.TriggerDeployment)),
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create(DevOpsTools.PageOnCall)),
        };

        // Build the agent with:
        //   • RAG runbook provider for grounding
        //   • Security guard on the chat client (PII redaction + jailbreak refusal)
        //   • OpenTelemetry on both layers
        return chatClient.AsAIAgent(new ChatClientAgentOptions
        {
            Name = "DevOpsAssistant",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "You are a senior DevOps engineer assistant for an internal platform team. " +
                    "Always prefer using the provided tools over guessing. " +
                    "Cite the runbook section when you rely on one. " +
                    "Be concise; assume the user is technical. " +
                    "For mutating actions (deployments, paging), explain *what* you will do and *why* " +
                    "before the user is asked to approve.",
                Tools = tools,
            },
            AIContextProviders = new List<AIContextProvider> { new RunbookRagProvider() },
        },
        clientFactory: cc => cc.AsBuilder()
            .Use(inner => new SecurityChatClient(inner))
            .UseOpenTelemetry(sourceName: OtelSourceName,
                configure: c => c.EnableSensitiveData = _enableSensitiveData)
            .Build())
        .AsBuilder()
        .UseOpenTelemetry(sourceName: OtelSourceName,
            configure: c => c.EnableSensitiveData = _enableSensitiveData)
        .Build();
    }
}
