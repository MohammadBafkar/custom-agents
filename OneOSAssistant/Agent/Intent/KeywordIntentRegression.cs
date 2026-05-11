namespace OneOSAssistant.Agent.Intent;

// Deterministic keyword classifier used for TWO things:
//   1. Last-resort fallback when the LLM classifier is unavailable (offline mode).
//   2. A regression corpus an evaluation harness can pin assertions against:
//      "Erstelle eine Gutschrift" → ModuleMutate
//      "Wie erkläre ich Zusatzkilometer?" → SupportAnswer (even though "kilometer" is an invoice keyword)
//
// Order matters: how-to phrasing wins over mutating-verb spotting, because a
// question about HOW to cancel is still a support answer.
public static class KeywordIntentRegression
{
    public static IntentDecision Classify(string message, string moduleKey)
    {
        var lower = message.ToLowerInvariant();
        var target = string.IsNullOrWhiteSpace(moduleKey) ? "auto" : moduleKey;

        if (LooksLikeHowTo(lower))
        {
            return new IntentDecision(
                IntentKind.SupportAnswer,
                target,
                IntentScope.SingleModule,
                "Keyword fallback: how-to phrasing (wie/how/anleitung/...)");
        }

        if (LooksMutating(lower))
        {
            return new IntentDecision(
                IntentKind.ModuleMutate,
                target,
                IntentScope.CrossModule,
                "Keyword fallback: mutating verb (gutschrift/refund/kündig/cancel/ticket)");
        }

        if (LooksLikeInvoiceDispute(lower))
        {
            return new IntentDecision(
                IntentKind.ModuleRead,
                "invoice",
                IntentScope.CrossModule,
                "Keyword fallback: invoice/billing keywords");
        }

        if (LooksLikeVehicleQuestion(lower))
        {
            return new IntentDecision(
                IntentKind.ModuleRead,
                "vehicle",
                IntentScope.SingleModule,
                "Keyword fallback: vehicle keywords");
        }

        return new IntentDecision(
            IntentKind.SupportAnswer,
            target,
            IntentScope.SingleModule,
            "Keyword fallback: default to support answer");
    }

    public static bool LooksLikeHowTo(string lower) =>
        ContainsAny(lower,
            "wie erkl", "wie macht", "wie kann", "wie funktioniert",
            "wo finde", "wo kann",
            "how do i", "how to", "how can i",
            "anleitung", "handbuch", "guide", "leitfaden",
            "erkläre mir", "erklaere mir");

    public static bool LooksMutating(string lower) =>
        ContainsAny(lower,
            "erstelle", "lege an", "lege ein",
            "gutschrift", "credit memo", "credit note",
            "refund", "erstattung",
            "kuendig", "kündig", "stornier", "cancel",
            "create ticket", "freshdesk ticket", "ticket erstellen");

    public static bool LooksLikeInvoiceDispute(string lower) =>
        ContainsAny(lower,
            "rechnung", "invoice",
            "gebuehr", "gebühr", "zusatz",
            "kilometer", "km",
            "charge", "billing", "abrechnung");

    public static bool LooksLikeVehicleQuestion(string lower) =>
        ContainsAny(lower,
            "fahrzeug", "auto", "vehicle",
            "buchbar", "availability",
            "uebergabe", "übergabe", "handover",
            "schaden", "damage",
            "inspektion", "inspection", "tuev", "tüv");

    private static bool ContainsAny(string text, params string[] terms) =>
        terms.Any(text.Contains);
}
