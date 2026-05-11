using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using ProductionAssistant.Agent;
using ProductionAssistant.Agent.ContextProviders;
using ProductionAssistant.Agent.Middleware;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace ProductionAssistant.Endpoints;

// Endpoints used by the frontend:
//   GET    /api/health                    → liveness
//   GET    /api/conversations             → list conversations for the user
//   POST   /api/conversations             → create a new conversation
//   DELETE /api/conversations/{id}        → delete a conversation
//   GET    /api/conversations/{id}        → fetch transcript
//   POST   /api/conversations/{id}/messages
//                                          → send a user message; SSE-streams
//                                            assistant deltas and tool-approval events
//   POST   /api/conversations/{id}/approvals
//                                          → submit an approval decision; SSE-streams
//                                            the continuation
//
// AUTH: trivial — the X-User-Id header identifies the user. Replace with
// Entra ID / OAuth in production.
public static class ChatEndpoints
{
    public static IEndpointRouteBuilder MapChatEndpoints(this IEndpointRouteBuilder app)
    {
        var grp = app.MapGroup("/api");

        grp.MapGet("/health", () => Results.Ok(new { status = "ok", time = DateTimeOffset.UtcNow }));

        grp.MapGet("/conversations", (HttpContext ctx, ConversationStore store) =>
        {
            var userId = ResolveUser(ctx);
            return Results.Ok(store.ListForUser(userId).Select(c => new
            {
                id = c.Id,
                title = c.Title,
                createdAtUtc = c.CreatedAtUtc,
                turns = c.Transcript.Count,
            }));
        });

        grp.MapPost("/conversations",
            async (HttpContext ctx, CreateRequest req, AIAgent agent, ConversationStore store, CancellationToken ct) =>
            {
                var userId = ResolveUser(ctx);
                var conv = await store.CreateAsync(userId, agent, req.Title, ct);
                return Results.Created($"/api/conversations/{conv.Id}",
                    new { id = conv.Id, title = conv.Title, createdAtUtc = conv.CreatedAtUtc });
            });

        grp.MapDelete("/conversations/{id}", (HttpContext ctx, string id, ConversationStore store) =>
        {
            var userId = ResolveUser(ctx);
            return store.Delete(id, userId) ? Results.NoContent() : Results.NotFound();
        });

        grp.MapGet("/conversations/{id}", (HttpContext ctx, string id, ConversationStore store) =>
        {
            var userId = ResolveUser(ctx);
            if (!store.TryGet(id, out var c) || c!.UserId != userId)
                return Results.NotFound();
            return Results.Ok(new
            {
                id = c.Id,
                title = c.Title,
                createdAtUtc = c.CreatedAtUtc,
                transcript = c.Transcript,
            });
        });

        grp.MapPost("/conversations/{id}/messages", SendMessageAsync)
           .RequireRateLimiting("per-user");

        grp.MapPost("/conversations/{id}/approvals", SubmitApprovalAsync);

        // Phase D — approval history (read-only listing of past decisions).
        grp.MapGet("/conversations/{id}/approvals/history",
            (HttpContext ctx, string id, ConversationStore store, ApprovalHistoryStore history) =>
            {
                var userId = ResolveUser(ctx);
                if (!store.TryGet(id, out var conv) || conv!.UserId != userId)
                    return Results.NotFound();
                return Results.Ok(history.For(id).Select(e => new
                {
                    at = e.At,
                    tools = e.Tools,
                    approved = e.Approved,
                    reason = e.Reason,
                }));
            });

        // Phase E — GDPR rights endpoints.
        //
        // /api/users/me/export  → Art. 15/20 access + portability (JSON)
        // /api/users/me         → Art. 17 erasure (DELETE)
        //
        // In-memory choreography: fan out to ConversationStore, PendingApprovalsStore,
        // ApprovalHistoryStore. Production version is the GdprRightsService from
        // Scenario 22, hitting durable stores.
        grp.MapGet("/users/me/export",
            (HttpContext ctx, ConversationStore store, ApprovalHistoryStore history) =>
            {
                var userId = ResolveUser(ctx);
                var conversations = store.ListForUser(userId).Select(c => new
                {
                    id = c.Id,
                    title = c.Title,
                    createdAtUtc = c.CreatedAtUtc,
                    transcript = c.Transcript,
                }).ToList();
                var approvalHistory = conversations
                    .SelectMany(c => history.For(c.id))
                    .Select(e => new { e.At, e.ConversationId, e.Tools, e.Approved, e.Reason })
                    .ToList();
                return Results.Ok(new
                {
                    subjectId = userId,
                    generatedAt = DateTimeOffset.UtcNow,
                    conversations,
                    approvalHistory,
                });
            });

        grp.MapDelete("/users/me",
            (HttpContext ctx, ConversationStore store, ApprovalHistoryStore history) =>
            {
                var userId = ResolveUser(ctx);
                var convs = store.ListForUser(userId).Select(c => c.Id).ToList();
                foreach (var cid in convs) store.Delete(cid, userId);
                var approvalsRemoved = history.EraseForUser(userId);
                return Results.Ok(new
                {
                    subjectId = userId,
                    conversationsDeleted = convs.Count,
                    approvalsDeleted = approvalsRemoved,
                });
            });

        return app;
    }

    private static async Task SendMessageAsync(
        HttpContext ctx,
        string id,
        [FromBody] SendMessageRequest req,
        AIAgent agent,
        ConversationStore store,
        PendingApprovalsStore pending,
        IConfiguration config,
        ILogger<Program> log,
        CancellationToken ct)
    {
        var userId = ResolveUser(ctx);
        if (!store.TryGet(id, out var conv) || conv!.UserId != userId)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        store.AppendUser(conv, req.Message);
        await StreamAgentResponseAsync(ctx, agent, conv, store, pending, req.Message, config, log, ct);
    }

    private static async Task SubmitApprovalAsync(
        HttpContext ctx,
        string id,
        [FromBody] ApprovalDecision req,
        AIAgent agent,
        ConversationStore store,
        PendingApprovalsStore pending,
        ApprovalHistoryStore history,
        IConfiguration config,
        ILogger<Program> log,
        CancellationToken ct)
    {
        var userId = ResolveUser(ctx);
        if (!store.TryGet(id, out var conv) || conv!.UserId != userId)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!pending.TryTake(id, out var p) || p is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status409Conflict;
            await ctx.Response.WriteAsync("No pending approval for this conversation.");
            return;
        }

        var note = req.Approved
            ? $"Approved {p.Requests.Count} tool call(s)."
            : $"Rejected {p.Requests.Count} tool call(s).";
        store.AppendSystem(conv, note);

        // Record the decision for the approval history panel.
        var toolNames = p.Requests
            .Select(r => (r.ToolCall as FunctionCallContent)?.Name ?? "(unknown)")
            .ToList();
        history.Record(new ApprovalHistoryStore.ApprovalHistoryEntry(
            At: DateTimeOffset.UtcNow,
            ConversationId: id,
            Tools: toolNames,
            Approved: req.Approved,
            Reason: req.Reason,
            UserId: userId));

        // Send the decisions back as a User message on the same session.
        var contents = p.Requests
            .Select(r => (AIContent)r.CreateResponse(req.Approved, req.Reason))
            .ToList();
        var followUp = new ChatMessage(ChatRole.User, contents);

        await StreamAgentResponseAsync(ctx, agent, conv, store, pending, followUp, config, log, ct);
    }

    // --------------------------------------------------------------------
    // Shared streaming logic.
    //
    // The agent is run streaming; we relay text deltas as SSE "delta" events.
    // After the run completes we inspect the response for approval requests
    // and either:
    //   • emit a "done" event if all is well, or
    //   • emit an "approval" event carrying the pending tool calls, store
    //     the pending request, and stop. The client renders the modal and
    //     POSTs to /approvals which resumes the run.
    // --------------------------------------------------------------------
    private static Task StreamAgentResponseAsync(
        HttpContext ctx,
        AIAgent agent,
        ConversationStore.ConversationEntry conv,
        ConversationStore store,
        PendingApprovalsStore pending,
        string message,
        IConfiguration config,
        ILogger<Program> log,
        CancellationToken ct) =>
        StreamAgentResponseAsync(ctx, agent, conv, store, pending, (object)message, config, log, ct);

    private static async Task StreamAgentResponseAsync(
        HttpContext ctx,
        AIAgent agent,
        ConversationStore.ConversationEntry conv,
        ConversationStore store,
        PendingApprovalsStore pending,
        object messageObj,
        IConfiguration config,
        ILogger<Program> log,
        CancellationToken ct)
    {
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";

        // Emit a `start` event so the client can open a new timeline group with
        // the trace ID and configured model. The trace ID comes from the
        // ambient Activity that ASP.NET Core opened for this request — it ties
        // the SSE stream to the matching trace in your APM.
        var traceId = Activity.Current?.TraceId.ToString();
        var model = config["OpenAI:Model"] ?? "default";
        await WriteSseAsync(ctx, "start", new
        {
            conversationId = conv.Id,
            traceId,
            model,
            ts = DateTimeOffset.UtcNow,
        }, ct);

        var assistantText = new System.Text.StringBuilder();
        var approvalRequests = new List<ToolApprovalRequestContent>();
        // Track which tool calls we've already announced so a repeated
        // FunctionCallContent (some providers re-emit) doesn't double-fire.
        var seenCallIds = new HashSet<string>(StringComparer.Ordinal);

        // Per-request privacy counters. The SecurityChatClient reads this via
        // AsyncLocal during the pipeline and increments on each redaction,
        // so we can surface a privacy indicator after the stream completes.
        var privacy = new SecurityChatClient.PrivacyCounters();
        SecurityChatClient.Current = privacy;

        // Per-request citation sink. RunbookRagProvider appends one entry per
        // runbook it returned for this turn. Emit as a `citations` SSE event
        // so the inspector can render a citations panel.
        var citations = new List<RunbookRagProvider.Citation>();
        RunbookRagProvider.Current = citations;

        try
        {
            IAsyncEnumerable<AgentResponseUpdate> stream = messageObj switch
            {
                string s => agent.RunStreamingAsync(s, conv.Session, cancellationToken: ct),
                ChatMessage m => agent.RunStreamingAsync(m, conv.Session, cancellationToken: ct),
                _ => throw new ArgumentException("messageObj must be string or ChatMessage")
            };

            await foreach (var update in stream)
            {
                // Surface tool-call / tool-result / usage / approval contents
                // so the inspector can render a phase timeline.
                if (update.Contents is { Count: > 0 })
                {
                    foreach (var c in update.Contents)
                    {
                        switch (c)
                        {
                            case ToolApprovalRequestContent tar:
                                approvalRequests.Add(tar);
                                break;

                            case FunctionCallContent fcc when seenCallIds.Add(fcc.CallId):
                                await WriteSseAsync(ctx, "tool-call", new
                                {
                                    callId = fcc.CallId,
                                    name = fcc.Name,
                                    arguments = fcc.Arguments,
                                }, ct);
                                break;

                            case FunctionResultContent frc:
                                await WriteSseAsync(ctx, "tool-result", new
                                {
                                    callId = frc.CallId,
                                    status = frc.Exception is null ? "ok" : "error",
                                    result = frc.Result?.ToString(),
                                    error = frc.Exception?.Message,
                                }, ct);
                                break;

                            case UsageContent uc:
                                await WriteSseAsync(ctx, "usage", new
                                {
                                    inputTokens = uc.Details.InputTokenCount,
                                    outputTokens = uc.Details.OutputTokenCount,
                                    totalTokens = uc.Details.TotalTokenCount,
                                }, ct);
                                break;
                        }
                    }
                }

                if (update.Text is { Length: > 0 } delta)
                {
                    assistantText.Append(delta);
                    await WriteSseAsync(ctx, "delta", new { text = delta }, ct);
                }
            }
        }
        catch (OperationCanceledException) { /* client disconnected */ }
        catch (Exception ex)
        {
            log.LogError(ex, "Agent stream failed for conversation {ConvId}", conv.Id);
            await WriteSseAsync(ctx, "error", new { message = ex.Message }, ct);
            return;
        }
        finally
        {
            SecurityChatClient.Current = null;
            RunbookRagProvider.Current = null;
        }

        if (privacy.Inbound > 0 || privacy.Outbound > 0 || privacy.InjectionsBlocked > 0)
        {
            await WriteSseAsync(ctx, "privacy", new
            {
                inbound = privacy.Inbound,
                outbound = privacy.Outbound,
                injectionsBlocked = privacy.InjectionsBlocked,
            }, ct);
        }

        if (citations.Count > 0)
        {
            await WriteSseAsync(ctx, "citations", new
            {
                items = citations.Select(c => new
                {
                    id = c.Id,
                    title = c.Title,
                    score = c.Score,
                    snippet = c.Snippet,
                }),
            }, ct);
        }

        // Persist whatever the assistant said (even if approval was requested,
        // the model usually emits "I'd like to do X" first).
        if (assistantText.Length > 0)
            store.AppendAssistant(conv, assistantText.ToString());

        if (approvalRequests.Count > 0)
        {
            pending.Put(conv.Id, approvalRequests);
            var payload = approvalRequests.Select(r =>
            {
                var fn = r.ToolCall as FunctionCallContent;
                return new
                {
                    requestId = r.RequestId,
                    tool = fn?.Name ?? "(unknown)",
                    arguments = fn?.Arguments,
                };
            });
            await WriteSseAsync(ctx, "approval", new { requests = payload }, ct);
        }

        await WriteSseAsync(ctx, "done", new { ok = true }, ct);
    }

    private static async Task WriteSseAsync(HttpContext ctx, string eventName, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, SerializerOptions);
        var frame = $"event: {eventName}\ndata: {json}\n\n";
        await ctx.Response.WriteAsync(frame, ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    private static string ResolveUser(HttpContext ctx) =>
        ctx.Request.Headers.TryGetValue("X-User-Id", out var v) && v.Count > 0 && !string.IsNullOrWhiteSpace(v[0])
            ? v[0]!
            : "anonymous";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public sealed record CreateRequest(string? Title);
    public sealed record SendMessageRequest(string Message);
    public sealed record ApprovalDecision(bool Approved, string? Reason);
}
