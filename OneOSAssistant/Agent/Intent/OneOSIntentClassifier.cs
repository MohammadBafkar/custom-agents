using Microsoft.Agents.AI;
using OneOSAssistant.Agent.Orchestration;
using OneOSAssistant.Agent.State;
using OneOSAssistant.Agent.Tools;

namespace OneOSAssistant.Agent.Intent;

// Three-tier intent classification.
//
// Tier 1 — PageContext (deterministic, primary):
//   The Angular shell sends `module`, `entityType`, `entityId` from the route.
//   When the user is on /backoffice/invoices/inv_4711 the module is "invoice".
//   We trust that signal unless the message phrasing clearly contradicts it
//   (a how-to question on an invoice page is still a support answer).
//
// Tier 2 — LLM with structured output (when configured):
//   Calls IntentClassifierAgent.RunAsync<IntentDecision>(). The framework
//   forces the model to emit JSON matching the IntentDecision schema. The
//   call is gated by Assistant:UseLlmIntentClassifier so offline builds don't
//   pay the cost of a guaranteed failure (the DeterministicChatClient can't
//   produce structured output).
//
// Tier 3 — KeywordIntentRegression (deterministic, last resort):
//   Used when the LLM is disabled or errored. Also serves as a regression
//   corpus the eval harness can pin assertions against.
public sealed class OneOSIntentClassifier
{
    private readonly OneOSAgentRegistry _agents;
    private readonly ILogger<OneOSIntentClassifier> _logger;
    private readonly bool _useLlm;

    public OneOSIntentClassifier(
        OneOSAgentRegistry agents,
        ILogger<OneOSIntentClassifier> logger,
        IConfiguration config)
    {
        _agents = agents;
        _logger = logger;
        _useLlm = config.GetValue("Assistant:UseLlmIntentClassifier", false);
    }

    public async Task<IntentClassification> ClassifyAsync(
        string message,
        OneOSRequestContext context,
        CancellationToken ct,
        AgentSession? classifierSession = null)
    {
        if (TryFromPageContext(message, context, out var fromPage))
            return fromPage;

        if (_useLlm)
        {
            try
            {
                var prompt = BuildClassifierPrompt(message, context);
                var response = classifierSession is null
                    ? await _agents.IntentClassifier.RunAsync<IntentDecision>(prompt, cancellationToken: ct)
                    : await _agents.IntentClassifier.RunAsync<IntentDecision>(prompt, classifierSession, cancellationToken: ct);
                return new IntentClassification(response.Result, IntentSource.Llm);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "LLM intent classifier failed for message '{Message}'. Falling back to keyword corpus.",
                    Snippet(message));
            }
        }

        return new IntentClassification(
            KeywordIntentRegression.Classify(message, context.ModuleKey ?? "auto"),
            IntentSource.Keywords);
    }

    private static bool TryFromPageContext(
        string message,
        OneOSRequestContext context,
        out IntentClassification result)
    {
        result = default!;
        var module = context.ModuleKey;
        if (string.IsNullOrWhiteSpace(module) || string.Equals(module, "auto", StringComparison.OrdinalIgnoreCase))
            return false;

        var lower = message.ToLowerInvariant();

        if (KeywordIntentRegression.LooksLikeHowTo(lower))
        {
            result = new IntentClassification(
                new IntentDecision(
                    IntentKind.SupportAnswer,
                    module,
                    IntentScope.SingleModule,
                    $"Page context = {module}; message phrased as how-to → support answer."),
                IntentSource.PageContext);
            return true;
        }

        if (KeywordIntentRegression.LooksMutating(lower))
        {
            result = new IntentClassification(
                new IntentDecision(
                    IntentKind.ModuleMutate,
                    module,
                    IntentScope.CrossModule,
                    $"Page context = {module}; message contains a mutating verb."),
                IntentSource.PageContext);
            return true;
        }

        var scope = string.Equals(module, "invoice", StringComparison.OrdinalIgnoreCase)
            ? IntentScope.CrossModule
            : IntentScope.SingleModule;

        result = new IntentClassification(
            new IntentDecision(
                IntentKind.ModuleRead,
                module,
                scope,
                $"Page context = {module}; treating as scoped read."),
            IntentSource.PageContext);
        return true;
    }

    private static string BuildClassifierPrompt(string message, OneOSRequestContext context) =>
        $$"""
        Klassifiziere die folgende Backoffice-Frage und gib genau ein JSON-Objekt zurück.
        Schema-Felder: Intent (SupportAnswer | ModuleRead | ModuleMutate),
        TargetModule (vehicle | contract | invoice | payment | support | auto),
        Scope (SingleModule | CrossModule),
        Reasoning (kurz, einsatzbar in einer Audit-Spur).

        Page-Kontext: module={{context.ModuleKey ?? "auto"}}, entity={{context.EntityType ?? "-"}}/{{context.EntityId ?? "-"}}, route={{context.Route ?? "-"}}.
        Sprache des Nutzers: {{context.Locale}}.

        Nutzerfrage:
        {{message}}
        """;

    private static string Snippet(string s) =>
        string.IsNullOrEmpty(s) ? string.Empty : s.Length <= 80 ? s : s[..77] + "...";
}
