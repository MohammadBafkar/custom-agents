using OneOSAssistant.Agent.Architecture;

namespace OneOSAssistant.Agent.Modules;

public sealed class OneOSModuleCatalog
{
    public IReadOnlyList<AgentModuleDescriptor> Modules { get; } =
    [
        new(
            Key: "orchestrator",
            DisplayName: "OneOS Orchestrator",
            AgentName: "OneOSOrchestratorAgent",
            Purpose: "Classifies intent, chooses module agents, decides parallel versus workflow execution, and applies policy gates.",
            Owner: "AI Platform",
            Color: "#256f68",
            Capabilities:
            [
                "intent routing",
                "module planning",
                "cross-module read plans",
                "approval-aware workflow selection",
                "resumable conversation coordination"
            ],
            ContextInputs:
            [
                "authenticated user",
                "tenant",
                "role",
                "Angular route context",
                "selected entity ids",
                "locale"
            ],
            DependsOn: []),

        new(
            Key: "support",
            DisplayName: "Support Knowledge",
            AgentName: "SupportKnowledgeAgent",
            Purpose: "Answers user-manual and guide questions from Freshdesk articles or a markdown documentation repository.",
            Owner: "Support / Documentation",
            Color: "#4267a3",
            Capabilities:
            [
                "Freshdesk article search",
                "markdown manual search",
                "German-first keyword expansion",
                "citation generation",
                "customer-safe answer drafting"
            ],
            ContextInputs:
            [
                "locale",
                "module tag",
                "page key",
                "article source metadata"
            ],
            DependsOn: []),

        new(
            Key: "vehicle",
            DisplayName: "Vehicle",
            AgentName: "VehicleModuleAgent",
            Purpose: "Explains fleet state, availability, handover, mileage, damages, inspections, and vehicle master data.",
            Owner: "Fleet / Vehicle Module",
            Color: "#7b5d20",
            Capabilities:
            [
                "availability explanation",
                "mileage event lookup",
                "handover state summary",
                "inspection and document checks"
            ],
            ContextInputs:
            [
                "vehicle id",
                "station id",
                "booking period",
                "tenant permissions"
            ],
            DependsOn: []),

        new(
            Key: "contract",
            DisplayName: "Contract & Subscription",
            AgentName: "ContractModuleAgent",
            Purpose: "Explains active subscriptions, tariffs, cancellation rules, contract status, and booked options.",
            Owner: "Contract Module",
            Color: "#7a4a93",
            Capabilities:
            [
                "subscription snapshot",
                "tariff and option explanation",
                "cancellation path discovery",
                "contract status interpretation"
            ],
            ContextInputs:
            [
                "customer id",
                "subscription id",
                "contract id",
                "role"
            ],
            DependsOn: ["vehicle", "invoice"]),

        new(
            Key: "invoice",
            DisplayName: "Invoice & Accounting",
            AgentName: "InvoiceModuleAgent",
            Purpose: "Explains invoice line items, billing periods, extra charges, credit memo candidates, and payment state.",
            Owner: "Accounting Module",
            Color: "#9a4f2d",
            Capabilities:
            [
                "invoice breakdown",
                "extra mileage charge explanation",
                "open balance lookup",
                "credit memo draft preparation"
            ],
            ContextInputs:
            [
                "invoice id",
                "customer id",
                "billing period",
                "accounting role"
            ],
            DependsOn: ["contract", "vehicle", "payment"]),

        new(
            Key: "payment",
            DisplayName: "Payment",
            AgentName: "PaymentModuleAgent",
            Purpose: "Explains SEPA, Stripe, PayPal, failed payments, mandates, refunds, and payment retries.",
            Owner: "Payment Module",
            Color: "#2f6e9b",
            Capabilities:
            [
                "payment status explanation",
                "mandate status lookup",
                "refund eligibility check",
                "failed payment troubleshooting"
            ],
            ContextInputs:
            [
                "payment id",
                "invoice id",
                "customer id",
                "payment role"
            ],
            DependsOn: ["invoice"]),

        new(
            Key: "policy",
            DisplayName: "Policy & Compliance",
            AgentName: "PolicyGuard",
            Purpose: "Deterministically classifies tools, enforces tenant/role rules, and pauses risky actions for approval.",
            Owner: "Security / Compliance",
            Color: "#8a3d3d",
            Capabilities:
            [
                "tool risk classification",
                "PII boundary decision",
                "approval gate",
                "audit event shaping",
                "GDPR retention hinting"
            ],
            ContextInputs:
            [
                "role",
                "tenant",
                "tool risk",
                "data class",
                "environment"
            ],
            DependsOn: [])
    ];

    public IReadOnlyList<AgentToolDescriptor> Tools { get; } =
    [
        new(
            Name: "Support.SearchArticles",
            ModuleKey: "support",
            Description: "Search Freshdesk and markdown support manuals by German/English query and module tag.",
            Risk: ToolRiskLevel.PublicRead,
            RequiresApproval: false,
            Reads: ["Freshdesk article index", "markdown guide index"],
            Writes: []),

        new(
            Name: "Support.GetArticle",
            ModuleKey: "support",
            Description: "Fetch a cited support article body and metadata.",
            Risk: ToolRiskLevel.PublicRead,
            RequiresApproval: false,
            Reads: ["article source"],
            Writes: []),

        new(
            Name: "Vehicle.GetAvailabilityExplanation",
            ModuleKey: "vehicle",
            Description: "Explain why a vehicle is bookable or blocked for the current tenant and period.",
            Risk: ToolRiskLevel.TenantRead,
            RequiresApproval: false,
            Reads: ["vehicle state", "booking calendar", "inspection status"],
            Writes: []),

        new(
            Name: "Vehicle.GetMileageEvents",
            ModuleKey: "vehicle",
            Description: "Read mileage events relevant to a subscription billing period.",
            Risk: ToolRiskLevel.SensitiveRead,
            RequiresApproval: false,
            Reads: ["vehicle mileage", "handover records"],
            Writes: []),

        new(
            Name: "Contract.GetSubscriptionSnapshot",
            ModuleKey: "contract",
            Description: "Read active subscription, tariff, booked options, and cancellation metadata.",
            Risk: ToolRiskLevel.SensitiveRead,
            RequiresApproval: false,
            Reads: ["subscription", "contract", "tariff", "options"],
            Writes: []),

        new(
            Name: "Invoice.GetInvoiceBreakdown",
            ModuleKey: "invoice",
            Description: "Read invoice line items, taxes, extra charges, and billing period details.",
            Risk: ToolRiskLevel.SensitiveRead,
            RequiresApproval: false,
            Reads: ["invoice", "accounting ledger"],
            Writes: []),

        new(
            Name: "Payment.GetPaymentStatus",
            ModuleKey: "payment",
            Description: "Read payment provider status, mandate state, and failed-payment reason.",
            Risk: ToolRiskLevel.SensitiveRead,
            RequiresApproval: false,
            Reads: ["payment status", "mandate metadata"],
            Writes: []),

        new(
            Name: "Invoice.CreateCreditMemoDraft",
            ModuleKey: "invoice",
            Description: "Prepare a draft credit memo for human review. Does not post to accounting automatically.",
            Risk: ToolRiskLevel.MutatingRegulated,
            RequiresApproval: true,
            Reads: ["invoice", "contract", "tenant policy"],
            Writes: ["credit memo draft"]),

        new(
            Name: "Support.CreateFreshdeskTicketDraft",
            ModuleKey: "support",
            Description: "Prepare a Freshdesk ticket draft for handoff to support.",
            Risk: ToolRiskLevel.ExternalCommunication,
            RequiresApproval: true,
            Reads: ["conversation summary", "citations"],
            Writes: ["ticket draft"])
    ];

    public IReadOnlyList<AgentFlowDescriptor> Flows { get; } =
    [
        new(
            Key: "support-answer",
            DisplayName: "Support answer with citations",
            Trigger: "Manual, guide, how-to, process, or user-facing support question.",
            ExecutionMode: "single-module RAG",
            ModuleKeys: ["support"],
            Steps:
            [
                "classify support intent",
                "search articles by module and locale",
                "fetch best article",
                "answer with citations"
            ],
            ApprovalGates: []),

        new(
            Key: "vehicle-availability",
            DisplayName: "Vehicle availability explanation",
            Trigger: "Backoffice user asks why a vehicle can or cannot be booked.",
            ExecutionMode: "module read plus support grounding",
            ModuleKeys: ["vehicle", "support"],
            Steps:
            [
                "read route-selected vehicle context",
                "call vehicle availability tool",
                "search vehicle guide article",
                "explain internal reason and user-facing wording"
            ],
            ApprovalGates: []),

        new(
            Key: "invoice-dispute",
            DisplayName: "Invoice dispute investigation",
            Trigger: "User asks why a customer was charged, usually for extra mileage or subscription billing.",
            ExecutionMode: "parallel read, then synthesize",
            ModuleKeys: ["contract", "invoice", "vehicle", "payment", "support"],
            Steps:
            [
                "read subscription snapshot",
                "read invoice breakdown",
                "read mileage events",
                "read payment status when needed",
                "search billing guide",
                "produce internal explanation and customer-safe draft"
            ],
            ApprovalGates: ["credit memo", "refund", "external ticket"]),

        new(
            Key: "subscription-change",
            DisplayName: "Subscription change workflow",
            Trigger: "User requests cancellation, replacement vehicle, refund, credit note, or another state-changing operation.",
            ExecutionMode: "resumable workflow with approval gates",
            ModuleKeys: ["contract", "vehicle", "invoice", "payment", "support"],
            Steps:
            [
                "collect target entity",
                "validate permission",
                "simulate impacted modules",
                "pause for approval",
                "execute module commands",
                "write audit event"
            ],
            ApprovalGates: ["contract mutation", "accounting mutation", "payment mutation", "customer communication"])
    ];

    // Per-module flow registry. Each module team owns this slice and adds
    // new flows here without touching the orchestrator. Vehicle is fully
    // documented as the model; other modules carry one or two flows as a
    // sketch — extend them when a real use case is on a roadmap.
    public IReadOnlyDictionary<string, IReadOnlyList<AgentModuleFlow>> FlowsByModule { get; } =
        new Dictionary<string, IReadOnlyList<AgentModuleFlow>>(StringComparer.OrdinalIgnoreCase)
        {
            ["vehicle"] = new AgentModuleFlow[]
            {
                new(
                    Key: "availability-explanation",
                    DisplayName: "Verfügbarkeit erklären",
                    Trigger: "Backoffice fragt, warum ein Fahrzeug nicht buchbar ist.",
                    Tools: new[] { "Vehicle.GetAvailabilityExplanation" },
                    RequiresApproval: false,
                    Notes: "Liest Buchungskalender, Status, Standort, Sperrzeiten, Schaden, Dokumente, Inspektion."),
                new(
                    Key: "mileage-events",
                    DisplayName: "Kilometerstände prüfen",
                    Trigger: "Streit über Zusatzkilometer in einer Rechnung.",
                    Tools: new[] { "Vehicle.GetMileageEvents" },
                    RequiresApproval: false,
                    Notes: "Liefert Übergaben, Differenz zur Tarifgrenze, Anomalien."),
                new(
                    Key: "handover-prep",
                    DisplayName: "Übergabe vorbereiten",
                    Trigger: "Neue Buchung steht an; Status und Dokumente müssen geprüft werden.",
                    Tools: new[] { "Vehicle.GetAvailabilityExplanation", "Vehicle.GetMileageEvents" },
                    RequiresApproval: false,
                    Notes: "Read-only Check vor der Anlage einer Übergabe; Mutation läuft im Vehicle-Modul nach Freigabe."),
                new(
                    Key: "damage-triage",
                    DisplayName: "Schaden klassifizieren",
                    Trigger: "Schadensmeldung aus der App oder vom Standort.",
                    Tools: new[] { "Vehicle.GetAvailabilityExplanation" },
                    RequiresApproval: true,
                    Notes: "Workflow endet mit Freigabe für Sperrung/Werkstattauftrag (mutierender Teil)."),
            },
            ["contract"] = new AgentModuleFlow[]
            {
                new(
                    Key: "subscription-snapshot",
                    DisplayName: "Abo-Schnappschuss",
                    Trigger: "Beliebige Read-Frage zum Abo eines Kunden.",
                    Tools: new[] { "Contract.GetSubscriptionSnapshot" },
                    RequiresApproval: false),
                new(
                    Key: "cancellation-path",
                    DisplayName: "Kündigungspfad ermitteln",
                    Trigger: "Kunde möchte kündigen oder Tarif wechseln.",
                    Tools: new[] { "Contract.GetSubscriptionSnapshot", "Support.SearchArticles" },
                    RequiresApproval: true,
                    Notes: "Mutierender Endschritt benötigt Freigabe (Kündigungsbestätigung)."),
            },
            ["invoice"] = new AgentModuleFlow[]
            {
                new(
                    Key: "breakdown",
                    DisplayName: "Rechnung aufschlüsseln",
                    Trigger: "Read-Frage zu einer Rechnung.",
                    Tools: new[] { "Invoice.GetInvoiceBreakdown" },
                    RequiresApproval: false),
                new(
                    Key: "dispute-investigation",
                    DisplayName: "Rechnungsstreit untersuchen (cross-module)",
                    Trigger: "Kunde reklamiert eine Rechnungsposition.",
                    Tools: new[]
                    {
                        "Contract.GetSubscriptionSnapshot",
                        "Invoice.GetInvoiceBreakdown",
                        "Vehicle.GetMileageEvents",
                        "Payment.GetPaymentStatus",
                        "Support.SearchArticles"
                    },
                    RequiresApproval: false,
                    Notes: "Reine Read-Auswertung über mehrere Module — implementiert als WorkflowBuilder-Graph."),
                new(
                    Key: "credit-memo-draft",
                    DisplayName: "Gutschrift-Entwurf",
                    Trigger: "Backoffice will eine Gutschrift erstellen.",
                    Tools: new[] { "Invoice.CreateCreditMemoDraft" },
                    RequiresApproval: true,
                    Notes: "ApprovalRequiredAIFunction — pausiert vor jeder buchhalterischen Wirkung."),
            },
            ["payment"] = new AgentModuleFlow[]
            {
                new(
                    Key: "status",
                    DisplayName: "Zahlungsstatus prüfen",
                    Trigger: "Rechnung ist offen oder Zahlung fehlgeschlagen.",
                    Tools: new[] { "Payment.GetPaymentStatus" },
                    RequiresApproval: false),
            },
            ["support"] = new AgentModuleFlow[]
            {
                new(
                    Key: "answer-with-citation",
                    DisplayName: "Antwort mit Quellenangabe",
                    Trigger: "How-to oder Erklärungsfrage zu Modulen oder Prozessen.",
                    Tools: new[] { "Support.SearchArticles", "Support.GetArticle" },
                    RequiresApproval: false),
                new(
                    Key: "ticket-draft",
                    DisplayName: "Freshdesk-Ticket-Entwurf",
                    Trigger: "Conversation soll an Support übergeben werden.",
                    Tools: new[] { "Support.CreateFreshdeskTicketDraft" },
                    RequiresApproval: true,
                    Notes: "Externe Kommunikation; Freigabe für jedes Ticket."),
            },
        };

    public AgentArchitectureSnapshot Snapshot()
    {
        var nodes = new List<AgentGraphNode>
        {
            new("ui", "Angular Assistant Shell", "ui", "frontend", "idle"),
            new("gateway", "AgentGateway API", "gateway", "backend", "idle"),
            new("orchestrator", "OneOSOrchestratorAgent", "agent", "orchestrator", "idle"),
            new("policy", "PolicyGuard", "policy", "policy", "idle"),
            new("support", "SupportKnowledgeAgent", "agent", "support", "idle"),
            new("vehicle", "VehicleModuleAgent", "agent", "vehicle", "idle"),
            new("contract", "ContractModuleAgent", "agent", "contract", "idle"),
            new("invoice", "InvoiceModuleAgent", "agent", "invoice", "idle"),
            new("payment", "PaymentModuleAgent", "agent", "payment", "idle"),
            new("state", "Conversation + Run Store", "state", "backend", "idle")
        };

        var edges = new List<AgentGraphEdge>
        {
            new("ui", "gateway", "SSE + context"),
            new("gateway", "orchestrator", "message"),
            new("orchestrator", "policy", "tool risk"),
            new("orchestrator", "support", "RAG"),
            new("orchestrator", "vehicle", "typed tools"),
            new("orchestrator", "contract", "typed tools"),
            new("orchestrator", "invoice", "typed tools"),
            new("orchestrator", "payment", "typed tools"),
            new("gateway", "state", "resume/audit")
        };

        return new AgentArchitectureSnapshot(Modules, Tools, Flows, FlowsByModule, nodes, edges);
    }
}
