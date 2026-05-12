using System.ClientModel;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using OpenAI;
using OpenAI.Chat;

namespace AgentDemo.Scenarios;

// Scenario 02 — Same agent, many LLM providers.
//
// THE BIG IDEA
//   Microsoft Agent Framework targets one core abstraction: AIAgent. Every
//   provider — OpenAI, Azure OpenAI, Microsoft Foundry, Anthropic, Ollama,
//   Google Gemini, Amazon Bedrock, plus any vendor that exposes an OpenAI-
//   compatible endpoint — produces an AIAgent the same way:
//
//     1. Construct a provider client (different per-vendor).
//     2. Call .AsAIAgent(name, instructions, tools, …)  ← uniform across all.
//     3. Use the agent. Tools, sessions, streaming, workflows, evaluation,
//        observability, and middleware are all provider-agnostic.
//
//   That means you can pick the model that fits your task (cost, latency,
//   context window, data residency, model strengths) WITHOUT rewriting your
//   agent code. This scenario shows exactly that.
//
// WHAT WE RUN HERE
//   • OpenAI direct                      — runnable if OPENAI_API_KEY is set
//   • Ollama (local)                     — runnable if Ollama is on :11434
//   • Any OpenAI-compatible endpoint     — Gemini, Together, Groq, DeepSeek,
//                                           OpenRouter, Mistral, etc.
//                                           (set CUSTOM_OPENAI_* env vars)
//
// WHAT WE DOCUMENT BUT DON'T RUN
//   • Azure OpenAI
//   • Microsoft Foundry (Responses + Foundry Local)
//   • Anthropic Claude (direct + via Foundry/Bedrock)
//   • Amazon Bedrock
//
//   Each of these requires an extra NuGet package; the construction code is
//   printed below so you can copy it into your project. The trade-off: a
//   leaner demo here, fully self-contained snippets for the docs you'd
//   actually consult.
//
// PICKING A PROVIDER — quick heuristic
//   • Want one of OpenAI's frontier models, simplest setup? OpenAI direct.
//   • Need EU/enterprise data boundary + Entra ID auth?       Azure OpenAI.
//   • Want versioned, portal-managed agent definitions?       Foundry Agents.
//   • Need Claude's long-context / coding strength?           Anthropic.
//   • Air-gapped or zero-egress development?                  Ollama / Foundry Local.
//   • Multi-cloud (AWS workloads)?                            Bedrock.
//   • Want to A/B between many vendors with one client?       OpenAI-compatible mode.
public sealed class Scenario02_MultipleProviders : IScenario
{
    public string Number => "02";
    public string Title => "Same agent, many LLM providers";
    public string OneLiner => "OpenAI, Azure OpenAI, Foundry, Anthropic, Ollama, Gemini, Bedrock.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        const string prompt = "Write a haiku about Kubernetes. One haiku, no preface.";

        // -------- Part 1: OpenAI direct --------
        Ui.Section("Provider 1/3: OpenAI direct");
        Ui.Note("Package: Microsoft.Agents.AI.OpenAI. Auth: OPENAI_API_KEY.");
        var openai = TryBuildOpenAi(config);
        if (openai is not null) await RunAgainst(openai, prompt, ct);
        else Ui.Note("Skipped — set OPENAI_API_KEY to enable cloud OpenAI alongside the local provider.");

        // -------- Part 2: Ollama via OpenAI-compatible endpoint --------
        Ui.Section("Provider 2/3: Ollama (local, via OpenAI compatibility)");
        Ui.Note("Set OLLAMA_BASE_URL (default http://localhost:11434/v1) and OLLAMA_MODEL (e.g. llama3.1).");
        var ollama = TryBuildOllama();
        if (ollama is not null) await RunAgainst(ollama, prompt, ct);
        else Ui.Note("Skipped — set OLLAMA_BASE_URL to enable. Reuses the OpenAI SDK; no extra package needed.");

        // -------- Part 3: Generic OpenAI-compatible endpoint --------
        Ui.Section("Provider 3/3: Any OpenAI-compatible endpoint (Gemini, Together, Groq, DeepSeek, ...)");
        Ui.Note("Set CUSTOM_OPENAI_ENDPOINT, CUSTOM_OPENAI_API_KEY, CUSTOM_OPENAI_MODEL.");
        var compatible = TryBuildOpenAiCompatible();
        if (compatible is not null) await RunAgainst(compatible, prompt, ct);
        else Ui.Note("Skipped — set CUSTOM_OPENAI_* env vars to enable. Same code path, different host.");

        // -------- Reference snippets for providers that need extra packages --------
        Ui.Section("Reference: providers that need an extra NuGet package");
        PrintReference("Azure OpenAI",
            "dotnet add package Azure.AI.OpenAI\ndotnet add package Azure.Identity",
            AzureOpenAiSnippet);

        PrintReference("Microsoft Foundry (Responses — code-first)",
            "dotnet add package Microsoft.Agents.AI.Foundry --prerelease\ndotnet add package Azure.Identity",
            FoundryResponsesSnippet);

        PrintReference("Microsoft Foundry (versioned, portal-managed agent)",
            "(same packages as above)",
            FoundryVersionedSnippet);

        PrintReference("Foundry Local (zero-cloud)",
            "dotnet add package Microsoft.Agents.AI.FoundryLocal --prerelease",
            FoundryLocalSnippet);

        PrintReference("Anthropic Claude (direct)",
            "dotnet add package Microsoft.Agents.AI.Anthropic --prerelease",
            AnthropicSnippet);

        PrintReference("Anthropic Claude on Azure Foundry",
            "dotnet add package Microsoft.Agents.AI.Anthropic --prerelease\ndotnet add package Anthropic.Foundry --prerelease\ndotnet add package Azure.Identity",
            AnthropicFoundrySnippet);

        PrintReference("Amazon Bedrock (via AWS SDK + IChatClient bridge)",
            "dotnet add package Microsoft.Extensions.AI.AmazonBedrock --prerelease",
            BedrockSnippet);

        Ui.Section("Takeaways");
        Console.WriteLine("  • Three lines change between providers; the rest of your agent code is identical.");
        Console.WriteLine("  • If a vendor publishes an OpenAI-compatible endpoint, you don't need its SDK —");
        Console.WriteLine("    point the OpenAI client at their base URL and pick a model name.");
        Console.WriteLine("  • Match the model to the task. Don't pay frontier prices for a JSON extractor.");
        Console.WriteLine("  • Production tip: keep provider construction in ONE place (a factory). Swap by");
        Console.WriteLine("    config so you can A/B in staging without redeploying.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 00 (library map — where IChatClient sits),");
        Console.WriteLine("                SC 17 (cost/cache/route — multi-tier routing across providers).");
    }

    // -------- Live builders --------

    private static AIAgent? TryBuildOpenAi(AppConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.OpenAiApiKey)) return null;

        var client = new OpenAIClient(config.OpenAiApiKey);
        return client.GetChatClient(config.Model).AsAIAgent(
            name: "OpenAI-Bot",
            instructions: "You are a poet.");
    }

    private static AIAgent? TryBuildOllama()
    {
        var baseUrl = Environment.GetEnvironmentVariable("OLLAMA_BASE_URL");
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;

        // Ollama serves an OpenAI-compatible API at /v1. The OpenAI .NET SDK
        // accepts any endpoint — we reuse it verbatim. The "API key" is
        // ignored by Ollama but must be non-null.
        var model = Environment.GetEnvironmentVariable("OLLAMA_MODEL") ?? "llama3.1";
        var client = new OpenAIClient(
            new ApiKeyCredential("ollama"),
            new OpenAIClientOptions { Endpoint = new Uri(baseUrl) });

        return client.GetChatClient(model).AsAIAgent(
            name: "Ollama-Bot",
            instructions: "You are a poet.");
    }

    private static AIAgent? TryBuildOpenAiCompatible()
    {
        // Works for Gemini (OpenAI-compatible mode), Together, Groq, DeepSeek,
        // OpenRouter, Mistral's OpenAI-compatible endpoint, etc.
        //
        // Examples:
        //   CUSTOM_OPENAI_ENDPOINT=https://generativelanguage.googleapis.com/v1beta/openai/
        //   CUSTOM_OPENAI_MODEL=gemini-2.5-flash
        //   CUSTOM_OPENAI_API_KEY=AIza...
        //
        //   CUSTOM_OPENAI_ENDPOINT=https://api.groq.com/openai/v1
        //   CUSTOM_OPENAI_MODEL=llama-3.3-70b-versatile
        //
        //   CUSTOM_OPENAI_ENDPOINT=https://openrouter.ai/api/v1
        //   CUSTOM_OPENAI_MODEL=anthropic/claude-haiku-4-5
        var endpoint = Environment.GetEnvironmentVariable("CUSTOM_OPENAI_ENDPOINT");
        var apiKey   = Environment.GetEnvironmentVariable("CUSTOM_OPENAI_API_KEY");
        var model    = Environment.GetEnvironmentVariable("CUSTOM_OPENAI_MODEL");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(model))
            return null;

        var client = new OpenAIClient(
            new ApiKeyCredential(apiKey),
            new OpenAIClientOptions { Endpoint = new Uri(endpoint) });

        return client.GetChatClient(model).AsAIAgent(
            name: "Compatible-Bot",
            instructions: "You are a poet.");
    }

    // -------- Helpers --------

    private static async Task RunAgainst(AIAgent agent, string prompt, CancellationToken ct)
    {
        Ui.User(prompt);
        try
        {
            var resp = await agent.RunAsync(prompt, cancellationToken: ct);
            Ui.AgentPrefix(agent.Name ?? "agent");
            Console.WriteLine(resp.Text);
        }
        catch (Exception ex)
        {
            Ui.Error($"[{agent.Name}] {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void PrintReference(string title, string packages, string code)
    {
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"-- {title} --");
        Console.ResetColor();
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine("# Install:");
        foreach (var line in packages.Split('\n')) Console.WriteLine($"  {line}");
        Console.ResetColor();
        Console.WriteLine(code.TrimEnd());
    }

    // -------- Reference snippets (copy/paste ready) --------

    private const string AzureOpenAiSnippet = """
        // Auth: prefer DefaultAzureCredential (Entra ID). For dev only, AzureKeyCredential.
        using Azure.AI.OpenAI;
        using Azure.Identity;
        using Microsoft.Agents.AI;

        var client = new AzureOpenAIClient(
            new Uri("https://<resource>.openai.azure.com"),
            new DefaultAzureCredential());

        AIAgent agent = client.GetChatClient("<deployment>").AsAIAgent(
            name: "AzureBot",
            instructions: "You are a poet.");

        // For full-featured tools (code interpreter, file search, hosted MCP):
        //   client.GetResponseClient("<deployment>").AsAIAgent(...)
        """;

    private const string FoundryResponsesSnippet = """
        // Code-first inference: your app owns instructions and tools.
        // Endpoint is the Foundry project URL.
        using Azure.AI.Projects;
        using Azure.Identity;
        using Microsoft.Agents.AI;

        AIAgent agent = new AIProjectClient(
                new Uri("https://<project>.services.ai.azure.com"),
                new DefaultAzureCredential())
            .AsAIAgent(
                model: "gpt-4o-mini",
                name: "FoundryBot",
                instructions: "You are a poet.");
        """;

    private const string FoundryVersionedSnippet = """
        // Portal-managed agent. Instructions and tools come from the Foundry portal.
        using Azure.AI.Projects;
        using Azure.AI.Projects.Agents;
        using Azure.Identity;
        using Microsoft.Agents.AI;
        using Microsoft.Agents.AI.Foundry;

        var project = new AIProjectClient(
            new Uri("https://<project>.services.ai.azure.com"),
            new DefaultAzureCredential());

        ProjectsAgentRecord rec = await project.AgentAdministrationClient.GetAgentAsync("MyAgent");
        FoundryAgent agent = project.AsAIAgent(rec);
        // NOTE: instructions/tools are sealed to the version in the portal.
        """;

    private const string FoundryLocalSnippet = """
        // Foundry Local: runs Microsoft Foundry models on your machine. Same API surface.
        using Microsoft.Agents.AI;
        using Microsoft.Agents.AI.FoundryLocal;

        AIAgent agent = new FoundryLocalClient()  // discovers the local Foundry runtime
            .AsAIAgent(
                model: "phi-4-mini",
                name: "LocalBot",
                instructions: "You are a poet.");
        // Great for zero-cloud development, air-gapped scenarios, and CI.
        """;

    private const string AnthropicSnippet = """
        // Direct Anthropic API. Auth: ANTHROPIC_API_KEY.
        using Microsoft.Agents.AI;
        using Microsoft.Agents.AI.Anthropic;

        AnthropicClient client = new() { APIKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") };

        AIAgent agent = client.AsAIAgent(
            model: "claude-haiku-4-5",
            name: "ClaudeBot",
            instructions: "You are a poet.");
        """;

    private const string AnthropicFoundrySnippet = """
        // Anthropic models hosted on Azure Foundry. Entra ID friendly.
        using Microsoft.Agents.AI;
        using Microsoft.Agents.AI.Anthropic;
        using Anthropic.Foundry;
        using Azure.Identity;

        AnthropicClient client = new AnthropicFoundryClient(
            new AnthropicFoundryApiKeyCredentials(
                apiKey: Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")!,
                resource: Environment.GetEnvironmentVariable("ANTHROPIC_RESOURCE")!));

        AIAgent agent = client.AsAIAgent(
            model: "claude-haiku-4-5",
            name: "ClaudeOnFoundry",
            instructions: "You are a poet.");
        """;

    private const string BedrockSnippet = """
        // Amazon Bedrock via the MEAI bridge. Auth: standard AWS credential chain
        // (env vars, AWS_PROFILE, IMDS for EC2/EKS, etc.).
        using Amazon.BedrockRuntime;
        using Microsoft.Agents.AI;
        using Microsoft.Extensions.AI;

        IChatClient chat = new AmazonBedrockRuntimeClient()
            .AsIChatClient(modelId: "anthropic.claude-haiku-4-5-v1:0");

        AIAgent agent = chat.AsAIAgent(
            name: "BedrockBot",
            instructions: "You are a poet.");
        """;
}
