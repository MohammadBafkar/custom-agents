using System.ClientModel;
using Microsoft.Extensions.Configuration;
using OpenAI;
using OpenAI.Chat;

namespace AgentDemo.Support;

public enum LlmProvider { OpenAI, Ollama, FoundryLocal }

// Shared configuration for every scenario.
//
// Choose a provider by setting AGENT_PROVIDER (env var or "Agent:Provider" in
// appsettings.json) to one of: openai (default), ollama, foundrylocal.
//
// • OpenAI       — needs OPENAI_API_KEY.
// • Ollama       — needs Ollama running locally (default http://localhost:11434/v1)
//                  and a model pulled via `ollama pull <name>`. Override host
//                  with OLLAMA_BASE_URL and model with OLLAMA_MODEL.
// • FoundryLocal — needs Microsoft Foundry Local running with `foundry model run <name>`.
//                  The HTTP port is dynamic; discover it with `foundry service status`
//                  (it prints e.g. `http://127.0.0.1:52774/openai/status`). Set
//                  FOUNDRY_LOCAL_BASE_URL to that host + `/v1` and
//                  FOUNDRY_LOCAL_MODEL to the id from `GET /v1/models`
//                  (e.g. `Phi-4-mini-instruct-generic-gpu:5`).
//
// All three are wired up via the OpenAI .NET SDK — Ollama and Foundry Local
// expose OpenAI-compatible HTTP APIs, so no extra NuGet package is needed.
// Provider-specific advanced features (e.g. the OpenAI Responses API used in
// Scenario 07) only work on real OpenAI.
public sealed class AppConfig
{
    private const string DefaultOtlpEndpoint = "http://localhost:4317";

    public required LlmProvider Provider { get; init; }

    // Cloud OpenAI key. Required when Provider == OpenAI. When a local provider
    // is selected this is populated only if OPENAI_API_KEY is also set, so
    // Scenario 02 can demonstrate cloud OpenAI alongside the local provider;
    // null means "skip the cloud branch".
    public string? OpenAiApiKey { get; init; }

    // Model id to request. Different providers serve different model catalogs:
    //   OpenAI       → gpt-4o-mini, gpt-4o, o3-mini, …
    //   Ollama       → llama3.1, qwen2.5-coder, mistral, …
    //   FoundryLocal → phi-4-mini, phi-4, …
    public required string Model { get; init; }

    public required string EmbeddingModel { get; init; }
    public required string OtlpEndpoint { get; init; }
    public bool EnableSensitiveData { get; init; }

    // null for cloud OpenAI; set when targeting an OpenAI-compatible endpoint
    // such as Ollama or Foundry Local.
    public Uri? EndpointOverride { get; init; }

    public string ProviderDisplayName => Provider switch
    {
        LlmProvider.OpenAI       => $"OpenAI ({Model})",
        LlmProvider.Ollama       => $"Ollama ({Model}) @ {EndpointOverride}",
        LlmProvider.FoundryLocal => $"Foundry Local ({Model}) @ {EndpointOverride}",
        _ => Provider.ToString(),
    };

    // Single factory that every scenario uses. Returns an OpenAIClient pointed
    // at the right host with the right credential — cloud or local.
    public OpenAIClient CreateOpenAIClient()
    {
        if (EndpointOverride is null)
        {
            return new OpenAIClient(OpenAiApiKey ?? throw new InvalidOperationException(
                "OpenAI API key is required when using the OpenAI provider."));
        }

        // Local OpenAI-compatible servers don't authenticate, but the SDK
        // requires a non-null credential — pass a stable placeholder string.
        var placeholder = Provider == LlmProvider.Ollama ? "ollama" : "foundry-local";
        return new OpenAIClient(
            new ApiKeyCredential(placeholder),
            new OpenAIClientOptions { Endpoint = EndpointOverride });
    }

    // Shortcut: most scenarios immediately call .GetChatClient(config.Model) on
    // the OpenAIClient. Bundle the two steps so individual demos can start
    // with `config.CreateChatClient()` and skip the OpenAI-SDK plumbing.
    public ChatClient CreateChatClient() => CreateOpenAIClient().GetChatClient(Model);

    public static AppConfig Load()
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddUserSecrets<AppConfig>(optional: true)
            .AddEnvironmentVariables()
            .Build();

        var providerName =
            Environment.GetEnvironmentVariable("AGENT_PROVIDER")
            ?? config["Agent:Provider"]
            ?? "openai";

        if (!TryParseProvider(providerName, out var provider))
        {
            throw new InvalidOperationException(
                $"Unknown provider '{providerName}'. Use 'openai', 'ollama', or 'foundrylocal'.");
        }

        return provider switch
        {
            LlmProvider.OpenAI       => LoadOpenAI(config),
            LlmProvider.Ollama       => LoadOllama(config),
            LlmProvider.FoundryLocal => LoadFoundryLocal(config),
            _ => throw new InvalidOperationException("unreachable"),
        };
    }

    private static AppConfig LoadOpenAI(IConfiguration config)
    {
        var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY")
                     ?? config["OpenAI:ApiKey"]
                     ?? throw new InvalidOperationException(
                         "OPENAI_API_KEY is not set. Export it as an environment variable, " +
                         "set OpenAI:ApiKey in appsettings.json, or run: " +
                         "dotnet user-secrets set \"OpenAI:ApiKey\" \"<key>\".");

        return new AppConfig
        {
            Provider = LlmProvider.OpenAI,
            OpenAiApiKey = apiKey,
            Model = GetSetting(config, "OPENAI_MODEL", "OpenAI:Model", "gpt-4o-mini"),
            EmbeddingModel = config["OpenAI:EmbeddingModel"] ?? "text-embedding-3-small",
            OtlpEndpoint = GetOtlpEndpoint(config),
            EnableSensitiveData = IsSensitiveTelemetryEnabled(config),
            EndpointOverride = null,
        };
    }

    private static AppConfig LoadOllama(IConfiguration config)
    {
        var baseUrl = GetSetting(config, "OLLAMA_BASE_URL", "Ollama:BaseUrl", "http://localhost:11434/v1");
        var model = GetSetting(config, "OLLAMA_MODEL", "Ollama:Model", "llama3.1");

        // Surface OPENAI_API_KEY when present so Scenario 02 can also exercise the
        // cloud OpenAI branch alongside Ollama. Null means "skip cloud OpenAI".
        var openAiKey = GetOptionalOpenAiApiKey(config);

        return new AppConfig
        {
            Provider = LlmProvider.Ollama,
            OpenAiApiKey = openAiKey,
            Model = model,
            EmbeddingModel = config["Ollama:EmbeddingModel"] ?? "nomic-embed-text",
            OtlpEndpoint = GetOtlpEndpoint(config),
            EnableSensitiveData = IsSensitiveTelemetryEnabled(config),
            EndpointOverride = new Uri(baseUrl),
        };
    }

    private static AppConfig LoadFoundryLocal(IConfiguration config)
    {
        var baseUrl = Environment.GetEnvironmentVariable("FOUNDRY_LOCAL_BASE_URL")
                      ?? config["FoundryLocal:BaseUrl"]
                      ?? throw new InvalidOperationException(
                          "FOUNDRY_LOCAL_BASE_URL is not set. Start a model with " +
                          "`foundry model run <name>`, then run `foundry service status` " +
                          "to discover the host:port — set FOUNDRY_LOCAL_BASE_URL to that " +
                          "host with `/v1` appended (e.g. http://127.0.0.1:52774/v1).");

        var model = GetSetting(config, "FOUNDRY_LOCAL_MODEL", "FoundryLocal:Model", "phi-4-mini");

        var openAiKey = GetOptionalOpenAiApiKey(config);

        return new AppConfig
        {
            Provider = LlmProvider.FoundryLocal,
            OpenAiApiKey = openAiKey,
            Model = model,
            EmbeddingModel = "text-embedding-3-small",
            OtlpEndpoint = GetOtlpEndpoint(config),
            EnableSensitiveData = IsSensitiveTelemetryEnabled(config),
            EndpointOverride = new Uri(baseUrl),
        };
    }

    private static string? GetOptionalOpenAiApiKey(IConfiguration config) =>
        Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? config["OpenAI:ApiKey"];

    private static string GetSetting(
        IConfiguration config,
        string environmentVariable,
        string configurationKey,
        string fallback) =>
        Environment.GetEnvironmentVariable(environmentVariable) ?? config[configurationKey] ?? fallback;

    private static string GetOtlpEndpoint(IConfiguration config) =>
        config["Telemetry:OtlpEndpoint"] ?? DefaultOtlpEndpoint;

    private static bool IsSensitiveTelemetryEnabled(IConfiguration config) =>
        bool.TryParse(config["Telemetry:EnableSensitiveData"], out var enabled) && enabled;

    private static bool TryParseProvider(string name, out LlmProvider provider)
    {
        switch (name.Trim().ToLowerInvariant())
        {
            case "openai":            provider = LlmProvider.OpenAI;       return true;
            case "ollama":            provider = LlmProvider.Ollama;       return true;
            case "foundry":
            case "foundry-local":
            case "foundrylocal":      provider = LlmProvider.FoundryLocal; return true;
            default:                  provider = LlmProvider.OpenAI;       return false;
        }
    }
}
