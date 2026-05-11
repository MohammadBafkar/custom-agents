using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OneOSAssistant.Agent.Security;

namespace OneOSAssistant.Agent.Tools;

// Single place that knows how to assemble the OneOS agent hierarchy.
//
// Shape (mirrors the modular monolith):
//   • One AIAgent per backend module: Vehicle, Contract, Invoice, Payment, Support.
//   • One orchestrator AIAgent whose tools are the module agents (`.AsAIFunction()`).
//   • Mutating tools wrapped in ApprovalRequiredAIFunction — the framework signals
//     "approval needed" so a human can decide before the side effect happens.
//
// The IChatClient is DeterministicChatClient so the project runs offline. Swap it
// for `openAi.GetChatClient(model).AsIChatClient()` when you have a key.
//
// The registry also exposes raw (unwrapped) AIFunction instances by name so the
// SSE endpoint can invoke them directly when streaming a deterministic mock run.
// Once a real LLM drives the orchestrator (next iteration), the endpoint just
// hands the message to `Orchestrator.RunStreamingAsync` and tool invocation
// happens inside the framework.
public sealed class OneOSAgentRegistry
{
    private readonly Dictionary<string, AIFunction> _rawByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _approvalByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AIAgent> _moduleAgents = new(StringComparer.OrdinalIgnoreCase);

    public AIAgent Orchestrator { get; }
    public AIAgent IntentClassifier { get; }
    public IReadOnlyDictionary<string, AIAgent> ModuleAgents => _moduleAgents;

    public OneOSAgentRegistry(
        OneOSToolBodies tools,
        PiiVault vault,
        IPiiDetector detector,
        ILoggerFactory? loggerFactory = null)
    {
        // PII pseudonymization sits between every module agent and the LLM.
        // Inbound German entities (Steuer-ID, IBAN, KFZ, email, phone, …) are
        // replaced with stable tokens. Outbound, tokens the model emits are
        // restored to the original values for the backoffice user.
        var inner = new DeterministicChatClient();
        IChatClient chat = new SecurityChatClient(inner, vault, detector,
            loggerFactory?.CreateLogger<SecurityChatClient>());

        _moduleAgents["support"] = new ChatClientAgent(chat, new ChatClientAgentOptions
        {
            Name = "SupportKnowledgeAgent",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "Antworte auf Fragen zu Bedienungsanleitungen, Prozessen und Kundenkommunikation. " +
                    "Verwende SearchArticles und GetArticle. Zitiere immer die Quell-URL. " +
                    "Wenn eine Anfrage einen Freshdesk-Ticketentwurf erfordert, rufe " +
                    "Support.CreateFreshdeskTicketDraft auf und erkläre, dass eine Freigabe nötig ist.",
                Tools = new List<AITool>
                {
                    Register("Support.SearchArticles", tools.SearchArticles),
                    Register("Support.GetArticle", tools.GetArticle),
                    RegisterMutating("Support.CreateFreshdeskTicketDraft", tools.CreateFreshdeskTicketDraft),
                }
            }
        });

        _moduleAgents["vehicle"] = new ChatClientAgent(chat, new ChatClientAgentOptions
        {
            Name = "VehicleModuleAgent",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "Erkläre Verfügbarkeit, Übergaben, Schäden, Dokumente, Inspektionen und Kilometerstände. " +
                    "Niemals Fahrzeugdaten ändern.",
                Tools = new List<AITool>
                {
                    Register("Vehicle.GetAvailabilityExplanation", tools.GetVehicleAvailabilityExplanation),
                    Register("Vehicle.GetMileageEvents", tools.GetVehicleMileageEvents),
                }
            }
        });

        _moduleAgents["contract"] = new ChatClientAgent(chat, new ChatClientAgentOptions
        {
            Name = "ContractModuleAgent",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "Erkläre aktive Abos, Tarife, gebuchte Optionen und Kündigungsregeln. " +
                    "Niemals Verträge ändern — Mutationen laufen durch Freigabe.",
                Tools = new List<AITool>
                {
                    Register("Contract.GetSubscriptionSnapshot", tools.GetContractSubscriptionSnapshot),
                }
            }
        });

        _moduleAgents["invoice"] = new ChatClientAgent(chat, new ChatClientAgentOptions
        {
            Name = "InvoiceModuleAgent",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "Erkläre Rechnungspositionen, Zusatzkilometer und Steuern. " +
                    "Gutschrift-Entwürfe nur über CreateCreditMemoDraft und ausschließlich nach Freigabe.",
                Tools = new List<AITool>
                {
                    Register("Invoice.GetInvoiceBreakdown", tools.GetInvoiceBreakdown),
                    RegisterMutating("Invoice.CreateCreditMemoDraft", tools.CreateInvoiceCreditMemoDraft),
                }
            }
        });

        _moduleAgents["payment"] = new ChatClientAgent(chat, new ChatClientAgentOptions
        {
            Name = "PaymentModuleAgent",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "Erkläre SEPA-, Stripe- und PayPal-Status, Mandate, Rücklastschriften und Wiederholungen. " +
                    "Niemals Zahlungen auslösen.",
                Tools = new List<AITool>
                {
                    Register("Payment.GetPaymentStatus", tools.GetPaymentStatus),
                }
            }
        });

        var moduleAgentTools = _moduleAgents.Values
            .Select(a => (AITool)a.AsAIFunction())
            .ToList();

        Orchestrator = new ChatClientAgent(chat, new ChatClientAgentOptions
        {
            Name = "OneOSOrchestratorAgent",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "Du bist der OneOS-Backoffice-Assistent für eine deutsche Carsharing- und Abo-Plattform. " +
                    "Jedes Backend-Modul ist ein eigenständiger Agent, registriert als Tool. " +
                    "Leite die Frage an die kleinste sinnvolle Menge von Modul-Agenten weiter. " +
                    "Niemals Freigabe-Gates für mutierende Tools umgehen. " +
                    "Antworte auf Deutsch, sofern der Nutzer nicht eine andere Sprache verwendet.",
                Tools = moduleAgentTools
            }
        });

        // Classifier agent: no tools — only structured output. Called with
        // RunAsync<IntentDecision>(...), which sets ResponseFormat from the
        // record's JSON schema and forces the model to emit valid JSON.
        IntentClassifier = new ChatClientAgent(chat, new ChatClientAgentOptions
        {
            Name = "OneOSIntentClassifier",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "Klassifiziere Backoffice-Anfragen für eine deutsche Carsharing-Plattform. " +
                    "Gib ein JSON-Objekt nach IntentDecision-Schema zurück. " +
                    "ModuleMutate für Gutschrift/Kündigung/Stornierung/Ticket-Erstellung. " +
                    "ModuleRead für Datenabfragen und Rechnungsstreitigkeiten. " +
                    "SupportAnswer für Anleitungen und Erklärungen ohne Datenzugriff. " +
                    "TargetModule = vehicle/contract/invoice/payment/support/auto."
            }
        });
    }

    public AIFunction? GetFunctionForDirectInvocation(string toolName) =>
        _rawByName.TryGetValue(toolName, out var f) ? f : null;

    public bool RequiresApproval(string toolName) =>
        _approvalByName.TryGetValue(toolName, out var v) && v;

    private AIFunction Register(string name, Delegate body)
    {
        var fn = AIFunctionFactory.Create(body, new AIFunctionFactoryOptions { Name = name });
        _rawByName[name] = fn;
        _approvalByName[name] = false;
        return fn;
    }

    private AIFunction RegisterMutating(string name, Delegate body)
    {
        var raw = AIFunctionFactory.Create(body, new AIFunctionFactoryOptions { Name = name });
        _rawByName[name] = raw;
        _approvalByName[name] = true;
        return new ApprovalRequiredAIFunction(raw);
    }
}
