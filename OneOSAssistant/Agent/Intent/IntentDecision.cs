using System.ComponentModel;

namespace OneOSAssistant.Agent.Intent;

// The classifier's structured output. RunAsync<IntentDecision> on a real
// chat client forces the model to emit a JSON object matching this schema.
// The deterministic stub client (offline mode) cannot produce valid JSON, so
// the classifier falls through to the keyword corpus — see
// OneOSIntentClassifier.ClassifyAsync.
public sealed record IntentDecision(
    [property: Description("The user's primary action: SupportAnswer for how-to/explanation, ModuleRead for data lookup and dispute investigation, ModuleMutate for credit memos, cancellations, refunds, ticket creation.")]
    IntentKind Intent,

    [property: Description("Target module key: vehicle, contract, invoice, payment, support, or 'auto' if the page does not narrow it.")]
    string TargetModule,

    [property: Description("SingleModule when one module's data answers the question; CrossModule for invoice disputes and subscription changes that touch multiple modules.")]
    IntentScope Scope,

    [property: Description("Short rationale shown in the trace timeline so backoffice users can audit the decision.")]
    string Reasoning);

public enum IntentKind
{
    SupportAnswer,
    ModuleRead,
    ModuleMutate,
}

public enum IntentScope
{
    SingleModule,
    CrossModule,
}

public enum IntentSource
{
    PageContext,
    Llm,
    Keywords,
}

public sealed record IntentClassification(IntentDecision Decision, IntentSource Source);
