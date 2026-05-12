using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using OneOSAssistant.Agent.Architecture;
using OneOSAssistant.Agent.Modules;
using OneOSAssistant.Agent.Observability;
using OneOSAssistant.Agent.Orchestration;
using OneOSAssistant.Agent.Policy;
using OneOSAssistant.Agent.Security;
using OneOSAssistant.Agent.State;
using OneOSAssistant.Agent.Tools;
using OneOSAssistant.Agent.Workflows;

namespace OneOSAssistant.Endpoints;

public static class OneOSEndpoints
{
    public static IEndpointRouteBuilder MapOneOSEndpoints(this IEndpointRouteBuilder app)
    {
        var grp = app.MapGroup("/api");

        grp.MapGet("/health", () => Results.Ok(new
        {
            status = "ok",
            assistant = "OneOSAssistant",
            time = DateTimeOffset.UtcNow
        }));

        grp.MapGet("/architecture", (OneOSModuleCatalog catalog, OneOSPolicyCatalog policies) =>
        {
            var snap = catalog.Snapshot();
            return Results.Ok(new
            {
                snap.Modules,
                snap.Tools,
                snap.Flows,
                snap.FlowsByModule,
                snap.Nodes,
                snap.Edges,
                Policies = policies.Rules
            });
        });

        grp.MapGet("/conversations", (HttpContext ctx, IConversationStore store, ITenantContextResolver tenancy) =>
        {
            var userId = ResolveUser(ctx, tenancy);
            var tenantId = ResolveTenant(ctx, tenancy);
            return Results.Ok(store.ListForUser(tenantId, userId).Select(c => new
            {
                id = c.Id,
                title = c.Title,
                tenantId = c.TenantId,
                createdAtUtc = c.CreatedAtUtc,
                turns = c.Transcript.Count,
                runs = c.Runs.Count
            }));
        });

        grp.MapPost("/conversations", (HttpContext ctx, [FromBody] CreateConversationRequest req, IConversationStore store, ITenantContextResolver tenancy) =>
        {
            var userId = ResolveUser(ctx, tenancy);
            var tenantId = ResolveTenant(ctx, tenancy);
            var conv = store.Create(userId, tenantId, req.Title);
            return Results.Created($"/api/conversations/{conv.Id}", new
            {
                id = conv.Id,
                title = conv.Title,
                tenantId = conv.TenantId,
                createdAtUtc = conv.CreatedAtUtc
            });
        });

        grp.MapGet("/conversations/{id}", (HttpContext ctx, string id, IConversationStore store, IApprovalStore approvals, ITenantContextResolver tenancy) =>
        {
            var userId = ResolveUser(ctx, tenancy);
            var tenantId = ResolveTenant(ctx, tenancy);
            if (!store.TryGet(id, out var conv) ||
                conv!.UserId != userId ||
                conv.TenantId != tenantId)
                return Results.NotFound();

            return Results.Ok(new
            {
                id = conv.Id,
                title = conv.Title,
                tenantId = conv.TenantId,
                createdAtUtc = conv.CreatedAtUtc,
                transcript = conv.Transcript,
                runs = conv.Runs,
                approvals = approvals.ForConversation(id)
            });
        });

        grp.MapDelete("/conversations/{id}",
            (HttpContext ctx, string id, IConversationStore store, ISessionStore sessions, ITenantContextResolver tenancy) =>
            {
                var userId = ResolveUser(ctx, tenancy);
                var tenantId = ResolveTenant(ctx, tenancy);
                if (!store.Delete(id, tenantId, userId)) return Results.NotFound();
                sessions.EraseForConversations(tenantId, new[] { id });
                return Results.NoContent();
            });

        grp.MapPost("/conversations/{id}/messages", SendMessageAsync)
            .RequireRateLimiting("per-user");

        grp.MapPost("/conversations/{id}/approvals", SubmitApprovalAsync)
            .RequireRateLimiting("per-user");

        grp.MapGet("/users/me/export", (HttpContext ctx, IConversationStore store, IApprovalStore approvals, ITenantContextResolver tenancy) =>
        {
            var userId = ResolveUser(ctx, tenancy);
            var tenantId = ResolveTenant(ctx, tenancy);
            var conversations = store.ListForUser(tenantId, userId).Select(c => new
            {
                c.Id,
                c.TenantId,
                c.Title,
                c.CreatedAtUtc,
                c.Transcript,
                c.Runs,
                Approvals = approvals.ForConversation(c.Id)
            }).ToList();

            return Results.Ok(new
            {
                subjectId = userId,
                tenantId,
                generatedAt = DateTimeOffset.UtcNow,
                conversations
            });
        });

        grp.MapDelete("/users/me", (HttpContext ctx, IConversationStore store, IApprovalStore approvals, ISessionStore sessions, ITenantContextResolver tenancy) =>
        {
            var userId = ResolveUser(ctx, tenancy);
            var tenantId = ResolveTenant(ctx, tenancy);
            var conversations = store.ListForUser(tenantId, userId).Select(c => c.Id).ToList();
            var sessionsErased = sessions.EraseForConversations(tenantId, conversations);
            foreach (var conversationId in conversations)
                store.Delete(conversationId, tenantId, userId);

            return Results.Ok(new
            {
                subjectId = userId,
                tenantId,
                conversationsDeleted = conversations.Count,
                approvalsDeleted = approvals.EraseForUser(tenantId, userId),
                sessionsDeleted = sessionsErased
            });
        });

        return app;
    }

    private static async Task SendMessageAsync(
        HttpContext ctx,
        string id,
        [FromBody] SendMessageRequest req,
        IConversationStore store,
        IApprovalStore approvals,
        OneOSOrchestrator orchestrator,
        OneOSAgentRegistry agents,
        ISessionStore sessions,
        IPiiDetector piiDetector,
        ITenantContextResolver tenancy,
        IConfiguration config,
        CancellationToken ct)
    {
        var userId = ResolveUser(ctx, tenancy);
        var tenantId = ResolveTenant(ctx, tenancy);
        if (!store.TryGet(id, out var conv) ||
            conv!.UserId != userId ||
            conv.TenantId != tenantId)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var activity = OneOSTelemetry.Source.StartActivity("OneOSAssistant.SendMessage");
        activity?.SetTag("oneos.conversation_id", conv.Id);
        activity?.SetTag("oneos.tenant_id", conv.TenantId);
        activity?.SetTag("oneos.user_id", userId);

        var requestContext = ResolveContext(ctx, config, tenancy, req.Context, conv.TenantId);
        var hadSession = sessions.HasSession(conv.TenantId, conv.Id);
        var classifierSession = await sessions.LoadOrCreateAsync(agents.IntentClassifier, conv.TenantId, conv.Id, ct);
        var plan = await orchestrator.PlanAsync(req.Message, requestContext, ct, classifierSession);
        var citations = orchestrator.SearchSupport(plan, req.Message, requestContext);

        activity?.SetTag("oneos.run_id", plan.RunId);
        activity?.SetTag("oneos.intent", plan.Intent);
        activity?.SetTag("oneos.classification.source", plan.Classification.Source.ToString());
        activity?.SetTag("oneos.modules", string.Join(",", plan.ModuleKeys));
        var policyDecisions = orchestrator.EvaluatePolicy(plan, requestContext);
        var graph = orchestrator.GraphFor(plan);

        store.AppendUser(conv, req.Message);
        store.RecordRun(conv, plan);

        await StartSseAsync(ctx, ct);
        await WriteSseAsync(ctx, "start", new
        {
            conversationId = conv.Id,
            runId = plan.RunId,
            traceId = Activity.Current?.TraceId.ToString() ?? plan.RunId,
            model = "architecture-simulator",
            tenantId = requestContext.TenantId,
            region = requestContext.Region,
            locale = requestContext.Locale,
            session = new
            {
                resumed = hadSession,
                store = "in-memory (dev only)",
            },
            ts = DateTimeOffset.UtcNow
        }, ct);

        await WriteSseAsync(ctx, "route", new
        {
            plan.Intent,
            plan.ExecutionMode,
            plan.ModuleKeys,
            plan.Summary,
            classification = new
            {
                intent = plan.Classification.Decision.Intent.ToString(),
                targetModule = plan.Classification.Decision.TargetModule,
                scope = plan.Classification.Decision.Scope.ToString(),
                reasoning = plan.Classification.Decision.Reasoning,
                source = plan.Classification.Source.ToString(),
            }
        }, ct);

        await WriteSseAsync(ctx, "graph", graph, ct);
        await WriteSseAsync(ctx, "policy", new
        {
            decisions = policyDecisions.Select(d => new
            {
                d.ToolName,
                outcome = d.Outcome.ToString(),
                d.RuleName,
                d.Reason,
                d.RequiresApproval
            })
        }, ct);

        var approvalStep = plan.RequiresApproval
            ? plan.Steps.LastOrDefault(s => s.ToolName is not null)
            : null;

        string? workflowAnswer = null;
        if (plan.Intent == "invoice-dispute")
        {
            workflowAnswer = await StreamInvoiceDisputeWorkflowAsync(ctx, plan, agents, requestContext, req.Message, ct);
        }
        else
        {
            await StreamStepsAsync(ctx, plan, agents, skipStepId: approvalStep?.Id, ct);
        }

        await WriteSseAsync(ctx, "citations", new
        {
            items = citations.Select(c => new
            {
                c.Id,
                c.Source,
                c.Title,
                c.ModuleKey,
                c.Url,
                c.Snippet,
                c.Score
            })
        }, ct);

        var piiHits = piiDetector.Detect(req.Message);
        await WriteSseAsync(ctx, "privacy", new
        {
            inbound = piiHits.Count,
            labels = piiHits.Select(h => h.Label).Distinct().ToArray(),
            outbound = 0,
            mode = "SecurityChatClient pseudonymizes before model, restores after; tokens-only in logs."
        }, ct);

        if (plan.RequiresApproval && approvalStep is not null)
        {
            approvals.Put(conv.Id, new PendingApproval(
                RunId: plan.RunId,
                ToolName: approvalStep.ToolName!,
                ModuleKey: approvalStep.ModuleKey,
                Reason: "Regulated or customer-impacting action",
                Plan: plan));

            var pausedAnswer = orchestrator.ComposeAnswer(plan, citations);
            await StreamTextAsync(ctx, pausedAnswer, ct);
            store.AppendAssistant(conv, pausedAnswer);

            await WriteSseAsync(ctx, "approval", new
            {
                requests = new[]
                {
                    new
                    {
                        requestId = "approval_" + plan.RunId,
                        tool = approvalStep.ToolName,
                        module = approvalStep.ModuleKey,
                        arguments = approvalStep.Arguments,
                        reason = "This operation would affect accounting, contract, payment, or customer communication state."
                    }
                }
            }, ct);
            await sessions.SaveAsync(agents.IntentClassifier, conv.TenantId, conv.Id, classifierSession, ct);
            await WriteSseAsync(ctx, "done", new { ok = true, paused = true, sessionBytes = sessions.BlobSize(conv.TenantId, conv.Id) }, ct);
            return;
        }

        var answer = workflowAnswer ?? orchestrator.ComposeAnswer(plan, citations);
        await StreamTextAsync(ctx, answer, ct);
        store.AppendAssistant(conv, answer);

        await WriteSseAsync(ctx, "usage", new
        {
            inputTokens = Math.Max(80, req.Message.Length / 3),
            outputTokens = Math.Max(120, answer.Length / 3),
            totalTokens = Math.Max(200, (req.Message.Length + answer.Length) / 3),
            estimatedCostEur = "0.00 demo"
        }, ct);

        await sessions.SaveAsync(agents.IntentClassifier, conv.TenantId, conv.Id, classifierSession, ct);

        await WriteSseAsync(ctx, "done", new { ok = true, paused = false, sessionBytes = sessions.BlobSize(conv.TenantId, conv.Id) }, ct);
    }

    private static async Task SubmitApprovalAsync(
        HttpContext ctx,
        string id,
        [FromBody] ApprovalDecisionRequest req,
        IConversationStore store,
        IApprovalStore approvals,
        OneOSOrchestrator orchestrator,
        OneOSAgentRegistry agents,
        ISessionStore sessions,
        ITenantContextResolver tenancy,
        CancellationToken ct)
    {
        var userId = ResolveUser(ctx, tenancy);
        var tenantId = ResolveTenant(ctx, tenancy);
        if (!store.TryGet(id, out var conv) ||
            conv!.UserId != userId ||
            conv.TenantId != tenantId)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!approvals.TryTake(id, out var pending) || pending is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status409Conflict;
            await ctx.Response.WriteAsync("No pending approval for this conversation.", ct);
            return;
        }

        approvals.Record(id, new ApprovalDecisionRecord(
            At: DateTimeOffset.UtcNow,
            TenantId: tenantId,
            UserId: userId,
            RunId: pending.RunId,
            ToolName: pending.ToolName,
            Approved: req.Approved,
            Reason: req.Reason));

        store.AppendSystem(conv, req.Approved
            ? $"Approved {pending.ToolName}."
            : $"Rejected {pending.ToolName}.");

        // Real resume: hydrate the AgentSession we serialized when we paused.
        // The session captures the classifier's prior decisions and (when a
        // real LLM is wired) the full transcript leading up to the gate.
        var resumedSession = await sessions.LoadOrCreateAsync(agents.IntentClassifier, conv.TenantId, conv.Id, ct);

        await StartSseAsync(ctx, ct);
        await WriteSseAsync(ctx, "start", new
        {
            conversationId = conv.Id,
            runId = pending.RunId + "_resume",
            traceId = Activity.Current?.TraceId.ToString() ?? pending.RunId,
            model = "architecture-simulator",
            session = new { resumed = sessions.HasSession(conv.TenantId, conv.Id), bytes = sessions.BlobSize(conv.TenantId, conv.Id) },
            ts = DateTimeOffset.UtcNow
        }, ct);

        await WriteSseAsync(ctx, "approval-decision", new
        {
            pending.ToolName,
            req.Approved,
            req.Reason
        }, ct);

        var answer = req.Approved
            ? orchestrator.ComposeAnswer(pending.Plan, [], approved: true)
            : "The approval was rejected. No module command was executed, and the workflow remains auditable in the run history.";

        if (req.Approved)
        {
            await WriteSseAsync(ctx, "tool-call", new
            {
                callId = "approved_" + pending.RunId,
                name = pending.ToolName,
                module = pending.ModuleKey,
                arguments = new { mode = "draft-only", approvedBy = userId }
            }, ct);
            await Task.Delay(180, ct);
            await WriteSseAsync(ctx, "tool-result", new
            {
                callId = "approved_" + pending.RunId,
                status = "ok",
                result = "Demo only: credit memo draft would be created through the Invoice module application service."
            }, ct);
        }

        await StreamTextAsync(ctx, answer, ct);
        store.AppendAssistant(conv, answer);
        await sessions.SaveAsync(agents.IntentClassifier, conv.TenantId, conv.Id, resumedSession, ct);
        await WriteSseAsync(ctx, "done", new { ok = true, resumed = true, sessionBytes = sessions.BlobSize(conv.TenantId, conv.Id) }, ct);
    }

    private static async Task StreamStepsAsync(
        HttpContext ctx,
        AgentRunPlan plan,
        OneOSAgentRegistry agents,
        string? skipStepId,
        CancellationToken ct)
    {
        foreach (var step in plan.Steps)
        {
            if (step.ToolName is null) continue;
            if (skipStepId is not null && step.Id == skipStepId) continue;

            var callId = "call_" + step.Id;
            await WriteSseAsync(ctx, "tool-call", new
            {
                callId,
                name = step.ToolName,
                module = step.ModuleKey,
                arguments = step.Arguments
            }, ct);

            var (status, result) = await InvokeStepAsync(agents, step, ct);
            await WriteSseAsync(ctx, "tool-result", new
            {
                callId,
                status,
                result
            }, ct);
        }
    }

    private static async Task<string> StreamInvoiceDisputeWorkflowAsync(
        HttpContext ctx,
        AgentRunPlan plan,
        OneOSAgentRegistry agents,
        OneOSRequestContext context,
        string message,
        CancellationToken ct)
    {
        await WriteSseAsync(ctx, "workflow", new
        {
            name = "OneOSInvoiceDisputeWorkflow",
            graph = new[] { "ParallelReadsExecutor", "SynthesisExecutor" },
            note = "Microsoft.Agents.AI.Workflows graph; module reads execute concurrently via Task.WhenAll inside ParallelReadsExecutor.",
        }, ct);

        var entityId = context.EntityId ?? "route-selected";
        var workflow = OneOSInvoiceDisputeWorkflow.Build(agents);
        var input = new InvoiceDisputeInput(
            SubscriptionId: entityId,
            InvoiceId: entityId,
            Tenant: context.TenantId,
            Locale: context.Locale,
            Message: message);

        DisputeOutcome? outcome = null;
        var run = await InProcessExecution.RunAsync(workflow, input, cancellationToken: ct);
        foreach (var evt in run.NewEvents)
        {
            // Prefer WorkflowOutputEvent; fall back to the terminal executor's
            // completion event in case the runner doesn't surface a workflow
            // output for typed Executor<TIn,TOut> graphs.
            if (evt is WorkflowOutputEvent output && output.Data is DisputeOutcome wo)
                outcome = wo;
            else if (evt is ExecutorCompletedEvent done
                && done.ExecutorId == "invoice-dispute-synthesis"
                && done.Data is DisputeOutcome eo)
                outcome = eo;
        }

        if (outcome is null)
            throw new InvalidOperationException(
                "Invoice-dispute workflow produced no DisputeOutcome.");

        foreach (var read in outcome.Reads.Reads)
        {
            var callId = "call_wf_" + read.Tool.Replace('.', '_');
            await WriteSseAsync(ctx, "tool-call", new
            {
                callId,
                name = read.Tool,
                module = read.Module,
                arguments = read.Arguments
            }, ct);
            await WriteSseAsync(ctx, "tool-result", new
            {
                callId,
                status = "ok",
                result = read.Result
            }, ct);
        }

        await WriteSseAsync(ctx, "workflow-output", new
        {
            verdict = outcome.Verdict,
            customerSafeDraftDe = outcome.CustomerSafeDraftDe,
        }, ct);

        return outcome.Verdict + "\n\n" + outcome.CustomerSafeDraftDe;
    }

    private static async Task<(string Status, object? Result)> InvokeStepAsync(
        OneOSAgentRegistry agents,
        AgentRunStep step,
        CancellationToken ct)
    {
        var fn = agents.GetFunctionForDirectInvocation(step.ToolName!);
        if (fn is null)
            return ("ok", $"Tool '{step.ToolName}' is not registered in OneOSAgentRegistry.");

        try
        {
            var args = new AIFunctionArguments(step.Arguments ?? new Dictionary<string, object?>());
            var output = await fn.InvokeAsync(args, ct);
            return ("ok", output);
        }
        catch (Exception ex)
        {
            return ("error", ex.Message);
        }
    }

    private static async Task StreamTextAsync(HttpContext ctx, string text, CancellationToken ct)
    {
        var chunks = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var chunk in chunks)
        {
            await WriteSseAsync(ctx, "delta", new { text = chunk + " " }, ct);
            await Task.Delay(18, ct);
        }
    }

    private static Task StartSseAsync(HttpContext ctx, CancellationToken ct)
    {
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        return ctx.Response.Body.FlushAsync(ct);
    }

    private static async Task WriteSseAsync(HttpContext ctx, string eventName, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, SerializerOptions);
        await ctx.Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    private static OneOSRequestContext ResolveContext(
        HttpContext ctx,
        IConfiguration config,
        ITenantContextResolver tenancy,
        ClientContext? client,
        string tenantId)
    {
        var who = tenancy.Resolve(ctx);
        return new OneOSRequestContext(
            UserId: who.UserId,
            TenantId: tenantId,
            Role: client?.Role ?? who.Role,
            Locale: client?.Locale ?? "de-DE",
            Region: config["Assistant:DefaultRegion"] ?? "germanywestcentral",
            Route: client?.Route,
            ModuleKey: client?.Module,
            EntityType: client?.EntityType,
            EntityId: client?.EntityId);
    }

    private static string ResolveUser(HttpContext ctx, ITenantContextResolver tenancy) =>
        tenancy.Resolve(ctx).UserId;

    private static string ResolveTenant(HttpContext ctx, ITenantContextResolver tenancy) =>
        tenancy.Resolve(ctx).TenantId;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public sealed record CreateConversationRequest(string? Title);

    public sealed record SendMessageRequest(string Message, ClientContext? Context);

    public sealed record ClientContext(
        string? Route,
        string? Module,
        string? EntityType,
        string? EntityId,
        string? Locale,
        string? Role);

    public sealed record ApprovalDecisionRequest(bool Approved, string? Reason);
}
