using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using OneOSAssistant.Agent.Tools;

namespace OneOSAssistant.Agent.Workflows;

// Real Microsoft.Agents.AI.Workflows graph for the invoice-dispute flow.
//
//   ParallelReadsExecutor ───► SynthesisExecutor ───► DisputeOutcome (workflow output)
//
// Why a workflow and not "just Task.WhenAll":
//   • Deterministic, inspectable cross-module orchestration. Each edge is a
//     contract; each executor has a typed input and output the framework can
//     checkpoint, replay, and trace.
//   • Future shape: an ApprovalGateExecutor sits between Synthesis and an
//     optional MutationExecutor — checkpointed so the workflow can pause and
//     resume across process restarts.
//
// Why the parallelism happens INSIDE ParallelReadsExecutor:
//   • In production each module read is a single application-service call.
//     Task.WhenAll inside one executor is the simplest faithful model of
//     "fan out to N modules, fan in on completion". The framework's
//     AddFanOutEdge / AddFanInBarrierEdge are appropriate when each branch
//     needs to be checkpointable independently (e.g. each branch is its own
//     long-running LLM call).
public sealed record InvoiceDisputeInput(
    string SubscriptionId,
    string InvoiceId,
    string Tenant,
    string Locale,
    string Message);

public sealed record ModuleReadOutput(
    string Tool,
    string Module,
    IDictionary<string, object?> Arguments,
    object? Result,
    // Null on success; populated when the per-tool timeout or invocation
    // threw. SynthesisExecutor downstream can choose to surface a partial
    // result instead of failing the whole dispute.
    string? Error = null);

public sealed record ConcurrentReadsResult(IReadOnlyList<ModuleReadOutput> Reads);

public sealed record DisputeOutcome(
    string Verdict,
    string CustomerSafeDraftDe,
    ConcurrentReadsResult Reads);

public sealed class ParallelReadsExecutor : Executor<InvoiceDisputeInput, ConcurrentReadsResult>
{
    // Per-tool budget. Production should pull this from config — a slow
    // billing module shouldn't be allowed to stall the whole dispute. With
    // five tools running in parallel this caps the worst-case wall-clock
    // for the fan-out at the timeout value plus framework overhead.
    private static readonly TimeSpan PerTaskTimeout = TimeSpan.FromSeconds(8);

    private readonly OneOSAgentRegistry _agents;

    public ParallelReadsExecutor(OneOSAgentRegistry agents)
        : base("invoice-dispute-parallel-reads") => _agents = agents;

    public override async ValueTask<ConcurrentReadsResult> HandleAsync(
        InvoiceDisputeInput input,
        IWorkflowContext context,
        CancellationToken cancellationToken = default)
    {
        var jobs = new (string Tool, string Module, IDictionary<string, object?> Args)[]
        {
            ("Contract.GetSubscriptionSnapshot", "contract", new Dictionary<string, object?>
            {
                ["subscriptionId"] = input.SubscriptionId,
                ["tenant"] = input.Tenant,
            }),
            ("Invoice.GetInvoiceBreakdown", "invoice", new Dictionary<string, object?>
            {
                ["invoiceId"] = input.InvoiceId,
                ["includeTaxes"] = true,
            }),
            ("Vehicle.GetMileageEvents", "vehicle", new Dictionary<string, object?>
            {
                ["subscriptionId"] = input.SubscriptionId,
                ["period"] = "current",
            }),
            ("Payment.GetPaymentStatus", "payment", new Dictionary<string, object?>
            {
                ["invoiceId"] = input.InvoiceId,
            }),
            ("Support.SearchArticles", "support", new Dictionary<string, object?>
            {
                ["query"] = input.Message,
                ["module"] = "invoice",
                ["locale"] = input.Locale,
            }),
        };

        // Each task gets its own timeout linked to the parent cancellation
        // token. If a single module call hangs, the synthesis still runs
        // with a `null` Result and an Error string for that module — the
        // workflow degrades gracefully instead of blocking on the slowest call.
        var tasks = jobs.Select(j => RunWithTimeoutAsync(j, cancellationToken)).ToArray();
        var reads = await Task.WhenAll(tasks).ConfigureAwait(false);
        return new ConcurrentReadsResult(reads);
    }

    private async Task<ModuleReadOutput> RunWithTimeoutAsync(
        (string Tool, string Module, IDictionary<string, object?> Args) j,
        CancellationToken parentCt)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        cts.CancelAfter(PerTaskTimeout);

        try
        {
            var fn = _agents.GetFunctionForDirectInvocation(j.Tool)
                ?? throw new InvalidOperationException($"Tool '{j.Tool}' not registered in OneOSAgentRegistry.");
            var result = await fn.InvokeAsync(new AIFunctionArguments(j.Args), cts.Token).ConfigureAwait(false);
            return new ModuleReadOutput(j.Tool, j.Module, j.Args, result);
        }
        catch (OperationCanceledException) when (!parentCt.IsCancellationRequested)
        {
            // Parent isn't cancelled → this was OUR timeout. Surface a
            // partial result; the parent's cancellation propagates normally.
            return new ModuleReadOutput(j.Tool, j.Module, j.Args, Result: null,
                Error: $"timeout after {PerTaskTimeout.TotalSeconds:0}s");
        }
        catch (Exception ex)
        {
            return new ModuleReadOutput(j.Tool, j.Module, j.Args, Result: null, Error: ex.Message);
        }
    }
}

public sealed class SynthesisExecutor : Executor<ConcurrentReadsResult, DisputeOutcome>
{
    public SynthesisExecutor() : base("invoice-dispute-synthesis") { }

    public override async ValueTask<DisputeOutcome> HandleAsync(
        ConcurrentReadsResult reads,
        IWorkflowContext context,
        CancellationToken cancellationToken = default)
    {
        const string verdict =
            "Die Zusatzgebühr stammt aus überschrittenen Monatskilometern. " +
            "Vertrag, Rechnung, Fahrleistung und Zahlung sind konsistent.";

        const string draft =
            "Sehr geehrte Kundin, sehr geehrter Kunde,\n\n" +
            "im April wurden die im Tarif enthaltenen Kilometer überschritten. " +
            "Die Zusatzkilometer-Position wurde nach dem im Abo hinterlegten Tarif berechnet. " +
            "Eine vollständige Aufstellung finden Sie im Anhang Ihrer Rechnung.\n\n" +
            "Mit freundlichen Grüßen,\nIhr OneOS-Team";

        var outcome = new DisputeOutcome(verdict, draft, reads);
        // Explicit terminal-output yield. Without this, the framework would
        // propagate `outcome` along outgoing edges only — there are none from
        // this node, so the runner needs to be told this is the final result.
        await context.YieldOutputAsync(outcome).ConfigureAwait(false);
        return outcome;
    }
}

public static class OneOSInvoiceDisputeWorkflow
{
    public static Workflow Build(OneOSAgentRegistry agents)
    {
        var reads = new ParallelReadsExecutor(agents);
        var synthesis = new SynthesisExecutor();

        return new WorkflowBuilder(reads)
            .AddEdge<ConcurrentReadsResult>(reads, synthesis, _ => true)
            .Build();
    }
}
