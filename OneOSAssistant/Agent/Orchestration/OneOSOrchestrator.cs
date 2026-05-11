using Microsoft.Agents.AI;
using OneOSAssistant.Agent.Architecture;
using OneOSAssistant.Agent.Intent;
using OneOSAssistant.Agent.Knowledge;
using OneOSAssistant.Agent.Modules;
using OneOSAssistant.Agent.Policy;

namespace OneOSAssistant.Agent.Orchestration;

public sealed class OneOSOrchestrator(
    OneOSModuleCatalog modules,
    OneOSPolicyCatalog policies,
    SupportKnowledgeCatalog knowledge,
    OneOSIntentClassifier classifier)
{
    public async Task<AgentRunPlan> PlanAsync(
        string message,
        OneOSRequestContext context,
        CancellationToken ct,
        AgentSession? classifierSession = null)
    {
        var runId = "run_" + Guid.NewGuid().ToString("N")[..10];
        var classification = await classifier.ClassifyAsync(message, context, ct, classifierSession);
        return Build(runId, message, context, classification);
    }

    private AgentRunPlan Build(
        string runId,
        string message,
        OneOSRequestContext context,
        IntentClassification classification)
    {
        var decision = classification.Decision;

        return decision switch
        {
            { Intent: IntentKind.ModuleMutate } =>
                BuildSubscriptionChangePlan(runId, message, context, classification),

            { Intent: IntentKind.ModuleRead, TargetModule: "invoice" } =>
                BuildInvoiceDisputePlan(runId, message, context, classification),

            { Intent: IntentKind.ModuleRead, TargetModule: "vehicle" } =>
                BuildVehiclePlan(runId, message, context, classification),

            { Intent: IntentKind.ModuleRead } =>
                // Generic single-module read: route to support grounding plus the chosen module if
                // we have a tool for it; otherwise stay support-only.
                BuildSupportPlan(runId, message, context, classification),

            _ =>
                BuildSupportPlan(runId, message, context, classification),
        };
    }

    public IReadOnlyList<SupportArticle> SearchSupport(AgentRunPlan plan, string message, OneOSRequestContext context) =>
        knowledge.Search(message, plan.ModuleKeys, context.Locale);

    public IReadOnlyList<ToolPolicyDecision> EvaluatePolicy(AgentRunPlan plan, OneOSRequestContext context) =>
        plan.Steps
            .Where(s => !string.IsNullOrWhiteSpace(s.ToolName))
            .Select(s => modules.Tools.FirstOrDefault(t => t.Name == s.ToolName))
            .Where(t => t is not null)
            .Select(t => policies.Evaluate(t!, context))
            .ToList();

    public RunGraph GraphFor(AgentRunPlan plan)
    {
        var active = new HashSet<string>(plan.ModuleKeys, StringComparer.OrdinalIgnoreCase);
        active.Add("orchestrator");
        active.Add("policy");
        active.Add("gateway");
        active.Add("ui");
        active.Add("state");

        var snapshot = modules.Snapshot();
        var nodes = snapshot.Nodes
            .Select(n => n with { Status = active.Contains(n.Id) ? "active" : "idle" })
            .ToList();
        var edges = snapshot.Edges
            .Where(e => active.Contains(e.From) && active.Contains(e.To))
            .ToList();

        return new RunGraph(nodes, edges);
    }

    public string ComposeAnswer(AgentRunPlan plan, IReadOnlyList<SupportArticle> citations, bool approved = false)
    {
        var citationText = citations.Count > 0
            ? $" I would cite \"{citations[0].Title}\" as the main support source."
            : string.Empty;

        return plan.Intent switch
        {
            "invoice-dispute" =>
                "The extra charge is most likely explained by the subscription tariff, invoice line items, and vehicle mileage events. " +
                "The orchestrator would run Contract, Invoice, Vehicle, and Support reads in parallel, then produce an internal explanation and a customer-safe German reply." +
                citationText,

            "vehicle-availability" =>
                "The vehicle module would check booking calendar, vehicle status, station assignment, open damage, documents, and inspection state. " +
                "The support agent would add the matching vehicle availability guide so the answer can be reused with the customer." +
                citationText,

            "subscription-change" when approved =>
                "Approval was recorded. In a real integration the workflow would now execute only the approved module command, write an audit event, and keep the conversation resumable.",

            "subscription-change" =>
                "This request changes customer, contract, accounting, or payment state. The orchestrator prepared the cross-module workflow but paused before any mutation." +
                " A human approval is required before a credit memo, cancellation, refund, or Freshdesk handoff is created.",

            _ =>
                "This is a support-knowledge request. The support agent would search Freshdesk and the markdown manuals, rank articles by module/page context, and answer with citations." +
                citationText,
        };
    }

    private AgentRunPlan BuildSupportPlan(
        string runId,
        string message,
        OneOSRequestContext context,
        IntentClassification classification) =>
        new(
            RunId: runId,
            Intent: "support-answer",
            ExecutionMode: "single-module RAG",
            ModuleKeys: ["support"],
            Summary: "Answer from Freshdesk or markdown manuals with citations.",
            Classification: classification,
            Steps:
            [
                new("route", "orchestrator", "Classify as support knowledge question", null, null),
                new("search-support", "support", "Search support articles and manuals", "Support.SearchArticles",
                    new Dictionary<string, object?>
                    {
                        ["query"] = message,
                        ["module"] = context.ModuleKey ?? "auto",
                        ["locale"] = context.Locale,
                    }),
                new("fetch-article", "support", "Fetch best article for citation", "Support.GetArticle",
                    new Dictionary<string, object?>
                    {
                        ["articleId"] = string.Empty,
                    }),
                new("synthesize", "orchestrator", "Draft answer with cited source", null, null)
            ],
            RequiresApproval: false);

    private AgentRunPlan BuildVehiclePlan(
        string runId,
        string message,
        OneOSRequestContext context,
        IntentClassification classification) =>
        new(
            RunId: runId,
            Intent: "vehicle-availability",
            ExecutionMode: "module read plus support grounding",
            ModuleKeys: ["vehicle", "support"],
            Summary: "Explain a vehicle state using Vehicle module data and support articles.",
            Classification: classification,
            Steps:
            [
                new("route", "orchestrator", "Route to Vehicle + Support", null, null),
                new("vehicle-read", "vehicle", "Read vehicle availability explanation", "Vehicle.GetAvailabilityExplanation",
                    new Dictionary<string, object?>
                    {
                        ["vehicleId"] = context.EntityId ?? "route-selected",
                        ["route"] = context.Route ?? "/vehicles",
                    }),
                new("support-search", "support", "Search vehicle guide", "Support.SearchArticles",
                    new Dictionary<string, object?>
                    {
                        ["query"] = message,
                        ["module"] = "vehicle",
                        ["locale"] = context.Locale,
                    }),
                new("synthesize", "orchestrator", "Draft internal and customer-safe explanation", null, null)
            ],
            RequiresApproval: false);

    private AgentRunPlan BuildInvoiceDisputePlan(
        string runId,
        string message,
        OneOSRequestContext context,
        IntentClassification classification) =>
        new(
            RunId: runId,
            Intent: "invoice-dispute",
            ExecutionMode: "parallel read, then synthesize",
            ModuleKeys: ["contract", "invoice", "vehicle", "payment", "support"],
            Summary: "Investigate billing by reading subscription, invoice, mileage, payment, and support knowledge.",
            Classification: classification,
            Steps:
            [
                new("route", "orchestrator", "Route to cross-module invoice dispute flow", null, null),
                new("contract-read", "contract", "Read subscription snapshot", "Contract.GetSubscriptionSnapshot",
                    new Dictionary<string, object?>
                    {
                        ["subscriptionId"] = context.EntityId ?? "route-selected",
                        ["tenant"] = context.TenantId,
                    }),
                new("invoice-read", "invoice", "Read invoice breakdown", "Invoice.GetInvoiceBreakdown",
                    new Dictionary<string, object?>
                    {
                        ["invoiceId"] = context.EntityId ?? "route-selected",
                        ["includeTaxes"] = true,
                    }),
                new("vehicle-read", "vehicle", "Read mileage events for billing period", "Vehicle.GetMileageEvents",
                    new Dictionary<string, object?>
                    {
                        ["subscriptionId"] = context.EntityId ?? "route-selected",
                        ["period"] = "current",
                    }),
                new("payment-read", "payment", "Read payment status if money movement is involved", "Payment.GetPaymentStatus",
                    new Dictionary<string, object?>
                    {
                        ["invoiceId"] = context.EntityId ?? "route-selected",
                    }),
                new("support-search", "support", "Search billing support article", "Support.SearchArticles",
                    new Dictionary<string, object?>
                    {
                        ["query"] = message,
                        ["module"] = "invoice",
                        ["locale"] = context.Locale,
                    }),
                new("synthesize", "orchestrator", "Combine module evidence into answer and customer-safe draft", null, null)
            ],
            RequiresApproval: false);

    private AgentRunPlan BuildSubscriptionChangePlan(
        string runId,
        string message,
        OneOSRequestContext context,
        IntentClassification classification) =>
        new(
            RunId: runId,
            Intent: "subscription-change",
            ExecutionMode: "resumable workflow with approval gate",
            ModuleKeys: ["contract", "invoice", "vehicle", "payment", "support"],
            Summary: "Prepare a cross-module mutation but stop before any side effect.",
            Classification: classification,
            Steps:
            [
                new("route", "orchestrator", "Route to state-changing workflow", null, null),
                new("contract-read", "contract", "Read subscription and cancellation constraints", "Contract.GetSubscriptionSnapshot",
                    new Dictionary<string, object?>
                    {
                        ["subscriptionId"] = context.EntityId ?? "route-selected",
                        ["tenant"] = context.TenantId,
                    }),
                new("invoice-read", "invoice", "Read invoice impact", "Invoice.GetInvoiceBreakdown",
                    new Dictionary<string, object?>
                    {
                        ["invoiceId"] = context.EntityId ?? "route-selected",
                        ["includeTaxes"] = true,
                    }),
                new("support-search", "support", "Find customer communication guide", "Support.SearchArticles",
                    new Dictionary<string, object?>
                    {
                        ["query"] = message,
                        ["module"] = "contract",
                        ["locale"] = context.Locale,
                    }),
                new("approval", "policy", "Pause before regulated mutation", "Invoice.CreateCreditMemoDraft",
                    new Dictionary<string, object?>
                    {
                        ["invoiceId"] = context.EntityId ?? "route-selected",
                        ["reason"] = "financial/customer-impacting action",
                    })
            ],
            RequiresApproval: true);

}

public sealed record OneOSRequestContext(
    string UserId,
    string TenantId,
    string Role,
    string Locale,
    string Region,
    string? Route,
    string? ModuleKey,
    string? EntityType,
    string? EntityId);

public sealed record AgentRunPlan(
    string RunId,
    string Intent,
    string ExecutionMode,
    IReadOnlyList<string> ModuleKeys,
    string Summary,
    IntentClassification Classification,
    IReadOnlyList<AgentRunStep> Steps,
    bool RequiresApproval);

public sealed record AgentRunStep(
    string Id,
    string ModuleKey,
    string Label,
    string? ToolName,
    IDictionary<string, object?>? Arguments);

public sealed record RunGraph(
    IReadOnlyList<AgentGraphNode> Nodes,
    IReadOnlyList<AgentGraphEdge> Edges);
