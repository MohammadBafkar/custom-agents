using System.ComponentModel;
using OneOSAssistant.Agent.Knowledge;

namespace OneOSAssistant.Agent.Tools;

// Tool implementations exposed to the agent runtime.
//
// CLAUDE.md doctrine: small, deterministic fakes. Each method maps 1:1 to an
// AgentToolDescriptor in OneOSModuleCatalog. [Description] strings are
// model-facing prompts — they should read like a careful intern's tool
// glossary, not internal field names.
//
// In production these methods would call module application services
// (Vehicle, Contract, Invoice, Payment) over DI. They are kept side-effect-free
// here so the blueprint runs without secrets or a database.
public sealed class OneOSToolBodies
{
    private readonly SupportKnowledgeCatalog _knowledge;

    public OneOSToolBodies(SupportKnowledgeCatalog knowledge) => _knowledge = knowledge;

    [Description(
        "Search Freshdesk articles and markdown user manuals for the OneOS car-rental platform. " +
        "Use this for how-to, process, billing-explanation, and customer-communication questions. " +
        "Pass the user's question verbatim as 'query', a module key when known ('vehicle', 'contract', " +
        "'invoice', 'payment', 'support') or 'auto', and a BCP-47 locale such as 'de-DE'.")]
    public SupportSearchResult SearchArticles(
        [Description("User question in German or English.")] string query,
        [Description("Module key or 'auto' to let ranking decide.")] string module,
        [Description("BCP-47 locale, e.g. 'de-DE'.")] string locale)
    {
        var modules = string.Equals(module, "auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(module)
            ? Array.Empty<string>()
            : new[] { module };
        var hits = _knowledge.Search(query, modules, locale);
        return new SupportSearchResult(
            Hits: hits.Count,
            ModuleHint: module,
            Locale: locale,
            TopArticleId: hits.FirstOrDefault()?.Id ?? string.Empty,
            Note: $"Mock support index returned {hits.Count} candidate(s); top-ranked by module and locale.");
    }

    [Description(
        "Fetch the body of a previously discovered support article by id, including source URL and " +
        "last-updated metadata. Use after SearchArticles to ground a citation.")]
    public SupportArticleBody GetArticle(
        [Description("Article id returned by SearchArticles (e.g. 'fd-1024' or 'md-vehicle-availability').")] string articleId) =>
        new(
            ArticleId: string.IsNullOrWhiteSpace(articleId) ? "fd-1024" : articleId,
            Title: "Zusatzkilometer in der Monatsrechnung erklären",
            BodyPreview: "Zusatzkilometer entstehen, wenn die gefahrenen Kilometer den im Tarif enthaltenen Monatswert überschreiten...",
            Source: "Freshdesk",
            LastUpdated: DateTimeOffset.UtcNow.AddDays(-12));

    [Description(
        "Explain why a specific vehicle is currently bookable or blocked for the given period and tenant. " +
        "Returns the contributing factors (status, station, hold, damage, document, inspection) the operator can act on.")]
    public VehicleAvailabilityExplanation GetVehicleAvailabilityExplanation(
        [Description("Vehicle id, e.g. 'veh_4711'. Use 'route-selected' if the entity comes from the current page.")] string vehicleId,
        [Description("Application route the user is on, used to disambiguate context.")] string route) =>
        new(
            VehicleId: vehicleId,
            Status: "blocked",
            Reasons: new[]
            {
                "inspection due (TÜV expires in 4 days)",
                "overlapping station hold for booking sub_4711"
            },
            SuggestedAction: "schedule inspection, then re-check availability");

    [Description(
        "Read mileage events captured for a subscription's current billing period. Use this to verify " +
        "extra-mileage line items on an invoice or to spot disputed handover readings.")]
    public VehicleMileageReport GetVehicleMileageEvents(
        [Description("Subscription id, e.g. 'sub_4711'.")] string subscriptionId,
        [Description("'current' for the open billing period, or an ISO yyyy-MM month string.")] string period) =>
        new(
            SubscriptionId: subscriptionId,
            Period: period,
            IncludedKm: 1500,
            ActualKm: 1842,
            ExcessKm: 342,
            HasDispute: false);

    [Description(
        "Read the active subscription snapshot for a customer: tariff, booked options, cancellation rules, " +
        "and contract status. The snapshot is read-only — mutations always go through approval.")]
    public ContractSnapshot GetContractSubscriptionSnapshot(
        [Description("Subscription id, e.g. 'sub_4711'.")] string subscriptionId,
        [Description("Tenant id from the calling context.")] string tenant) =>
        new(
            SubscriptionId: subscriptionId,
            Tenant: tenant,
            Tariff: "FlexFahrer 1500 km/Monat",
            Status: "active",
            BookedOptions: new[] { "Vollkasko", "Zusatzfahrer" },
            CancellationNoticeDays: 30);

    [Description(
        "Read invoice line items, taxes, extra charges, and billing period for a single invoice. " +
        "Use this to investigate disputes or to draft customer-safe explanations.")]
    public InvoiceBreakdown GetInvoiceBreakdown(
        [Description("Invoice id, e.g. 'inv_2026_04_4711'.")] string invoiceId,
        [Description("Whether to include tax breakdown in the response.")] bool includeTaxes) =>
        new(
            InvoiceId: invoiceId,
            BillingPeriod: "2026-04",
            BaseSubscriptionEur: 499.00m,
            ExtraMileageEur: 51.30m,
            OtherChargesEur: 0,
            TaxIncluded: includeTaxes,
            TotalEur: includeTaxes ? 654.90m : 550.30m);

    [Description(
        "Read payment provider status, SEPA mandate state, and any failed-payment reason for an invoice. " +
        "Use this when an invoice is contested and money movement may be involved.")]
    public PaymentStatusReport GetPaymentStatus(
        [Description("Invoice id this payment is linked to.")] string invoiceId) =>
        new(
            InvoiceId: invoiceId,
            Provider: "SEPA",
            State: "captured",
            MandateValid: true,
            FailureReason: null);

    [Description(
        "Prepare a draft credit memo for human review. This is a MUTATING REGULATED action: it never " +
        "posts to accounting on its own; the wrapping ApprovalRequiredAIFunction holds the call until " +
        "a backoffice user approves in the UI.")]
    public CreditMemoDraft CreateInvoiceCreditMemoDraft(
        [Description("Invoice id the credit memo applies to.")] string invoiceId,
        [Description("Short reason shown in the approval dialog and saved to the audit trail.")] string reason) =>
        new(
            DraftId: "draft_" + Guid.NewGuid().ToString("N")[..8],
            InvoiceId: invoiceId,
            Reason: reason,
            AmountEur: 51.30m,
            Status: "draft-pending-approval");

    [Description(
        "Prepare a Freshdesk ticket draft summarising the current conversation for handoff to support. " +
        "External communication: never sent without explicit human approval.")]
    public FreshdeskTicketDraft CreateFreshdeskTicketDraft(
        [Description("Short subject line in customer language.")] string subject,
        [Description("Concise problem summary including citations the model relied on.")] string summary) =>
        new(
            DraftId: "fd_draft_" + Guid.NewGuid().ToString("N")[..8],
            Subject: subject,
            Summary: summary,
            Status: "draft-pending-approval");
}

public sealed record SupportSearchResult(int Hits, string ModuleHint, string Locale, string TopArticleId, string Note);
public sealed record SupportArticleBody(string ArticleId, string Title, string BodyPreview, string Source, DateTimeOffset LastUpdated);
public sealed record VehicleAvailabilityExplanation(string VehicleId, string Status, IReadOnlyList<string> Reasons, string SuggestedAction);
public sealed record VehicleMileageReport(string SubscriptionId, string Period, int IncludedKm, int ActualKm, int ExcessKm, bool HasDispute);
public sealed record ContractSnapshot(string SubscriptionId, string Tenant, string Tariff, string Status, IReadOnlyList<string> BookedOptions, int CancellationNoticeDays);
public sealed record InvoiceBreakdown(string InvoiceId, string BillingPeriod, decimal BaseSubscriptionEur, decimal ExtraMileageEur, decimal OtherChargesEur, bool TaxIncluded, decimal TotalEur);
public sealed record PaymentStatusReport(string InvoiceId, string Provider, string State, bool MandateValid, string? FailureReason);
public sealed record CreditMemoDraft(string DraftId, string InvoiceId, string Reason, decimal AmountEur, string Status);
public sealed record FreshdeskTicketDraft(string DraftId, string Subject, string Summary, string Status);
