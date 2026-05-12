# AGENTS.md

Guidance for coding agents working in this repository.

## Project Purpose

This repo is a training project for Microsoft Agent Framework on .NET 10. It has
three deliverables:

- `AgentDemo`: console scenarios that teach one agent pattern at a time.
- `ProductionAssistant`: ASP.NET Core assistant with SSE streaming UI, RAG,
  tools, approvals, security middleware, OpenTelemetry, optional JwtBearer
  auth, and A2A / AG-UI hosting.
- `OneOSAssistant`: ASP.NET Core architecture blueprint for a module-aware
  assistant in a car rental/subscription modular monolith. It is mock-backed so
  it runs without secrets, but it exposes real contracts for orchestration,
  module agents, tenant-scoped state, policy, approvals, and resumable sessions.

Keep changes educational. Prefer clear, readable examples over clever
abstractions.

## Commands

```bash
dotnet restore AgentDemo/AgentDemo.csproj --disable-build-servers --verbosity minimal
dotnet restore ProductionAssistant/ProductionAssistant.csproj --disable-build-servers --verbosity minimal
dotnet restore OneOSAssistant/OneOSAssistant.csproj --disable-build-servers --verbosity minimal

dotnet build AgentDemo/AgentDemo.csproj --no-restore --disable-build-servers -m:1 --verbosity minimal
dotnet build ProductionAssistant/ProductionAssistant.csproj --no-restore --disable-build-servers -m:1 --verbosity minimal
dotnet build OneOSAssistant/OneOSAssistant.csproj --no-restore --disable-build-servers -m:1 --verbosity minimal

cd AgentDemo && dotnet run -- 9
cd ProductionAssistant && dotnet run
cd OneOSAssistant && dotnet run
```

The solution-level restore/build may hang on some machines; prefer the
project-level commands above.

## Configuration

Do not put API keys in `appsettings.json`.

Use one of:

```bash
export OPENAI_API_KEY="sk-..."
cd AgentDemo && dotnet user-secrets set "OpenAI:ApiKey" "<key>"
cd ProductionAssistant && dotnet user-secrets set "OpenAI:ApiKey" "<key>"
```

Optional A2A test:

```bash
export OPENAI_API_KEY="sk-..."
cd ProductionAssistant && dotnet run
cd ../AgentDemo
export A2A_AGENT_ENDPOINT="http://localhost:5000/a2a/devops-assistant"
dotnet run -- 12          # scenario 12 = Agent-to-agent
```

### Optional JwtBearer auth (both web apps)

When `Assistant:Auth:JwtBearer:Authority` is set in configuration, both
`ProductionAssistant` and `OneOSAssistant` register JwtBearer authentication
and require it on the externally-exposed endpoints (PA's `/a2a/*` and
`/agui/*`; OneOS endpoints inherit auth via routing). Leave the config key
unset for dev runs — both apps then fall back to the `X-User-Id` header
flow that AgentDemo's cross-call scenarios depend on.

Config keys:

- `Assistant:Auth:JwtBearer:Authority` — IdP authority URL (e.g.
  `https://login.microsoftonline.com/{tenant}/v2.0`).
- `Assistant:Auth:JwtBearer:Audience` — optional `aud` validation.
- OneOS only — `Assistant:Auth:Claims:UserId` / `:TenantId` / `:Role`
  override the default Entra ID claim names (`oid` / `tid` / `roles`).

## Repo conventions

- **Central Package Management (CPM).** `Directory.Packages.props` at the
  repo root pins every direct NuGet dependency. `.csproj` files reference
  packages by name only — no `Version=` attributes. Bump in one place.
- **Shared MSBuild.** `Directory.Build.props` owns `TargetFramework`,
  `Nullable`, `ImplicitUsings`, `LangVersion`, and the repo-wide `NoWarn`
  list. Per-project `.csproj` files only carry their own deltas.
- **Reusable demo infra.** Heavy helper types extracted from the AgentDemo
  scenarios live under `AgentDemo/Support/`:
  - `Support/Pii/` — PII vault, regex detector, audit log, streaming-safe
    redactor, privacy gateway, deterministic chat client (Scenario 19).
  - `Support/Pipeline/` — cost ledger, tenant budget, semantic cache,
    accountant / budget-guard / cache / escalating middleware (Scenario 17).
  - `Support/Ui.cs` — console pretty-print + `Ui.RunTurnAsync` /
    `Ui.TryRunTurnAsync` for one-line agent turns.
  - `Support/AppConfig.cs` — provider-agnostic chat client construction;
    use `config.CreateChatClient()` instead of building the OpenAI client
    by hand.
- **Storage abstractions.** Both web apps inject store interfaces, not
  concrete types. The in-memory impls are dev-only — swap behind the
  interface for Redis/Cosmos/Postgres without touching call sites:
  - PA: `IConversationStore`, `ISessionStore`, `IPendingApprovalsStore`,
    `IApprovalHistoryStore`.
  - OneOS: `IConversationStore`, `ISessionStore`, `IApprovalStore`,
    `ITenantContextResolver` (`HeaderTenantContextResolver` for dev,
    `JwtClaimsTenantContextResolver` when JwtBearer is configured).
- **Session persistence.** Sessions are NOT held as live CLR refs.
  `ISessionStore.LoadOrCreateAsync` deserializes the JSON blob via
  `agent.DeserializeSessionAsync`; `SaveAsync` re-serializes after the
  turn via `agent.SerializeSessionAsync`. The blob is keyed by
  `(tenantId, conversationId)` in OneOS, `conversationId` in PA.

## Current Scenario Map

The single source of truth for scenario numbering is
[`AgentDemo/Program.cs`](AgentDemo/Program.cs). If you reorder, update both
that file AND the table in `README.md` AND this list.

0. **Library overview** — read first. MEAI ↔ Microsoft.Agents.AI ↔ vendor-SDK
    layer cake, middleware composition (`AsBuilder` + `Use`), tokenizers,
    and a package map.
1. **Basic agent** — `AsAIAgent`, `RunAsync`, `RunStreamingAsync`,
    `AgentSession`.
2. **Multiple LLM providers** — same `AIAgent` API on OpenAI / Azure /
    Foundry / Anthropic / Ollama / Gemini / Bedrock.
3. **Function tools + structured outputs** — `AIFunctionFactory`,
    agent-as-tool, `RunAsync<T>`.
4. **Context providers** — memory and RAG via `AIContextProvider`.
5. **Session persistence** — `SerializeSession` / `DeserializeSessionAsync`,
    compaction sketch, server-managed sessions.
6. **Agent middleware** — the three middleware layers: Agent Run /
    Function Invocation / `IChatClient`.
7. **Hosted tools** — OpenAI Responses API and provider-hosted tools
    (code interpreter, file search, web search, image generation, hosted MCP).
8. **MCP tools** — discover from a Model Context Protocol server,
    risk-classify, curate, wrap mutating tools with
    `ApprovalRequiredAIFunction`.
9. **Agent Skills** — `AgentInlineSkill`, `AgentClassSkill<T>`, file-based
    `AgentSkillsProvider(skillPath)` combined via
    `AgentSkillsProviderBuilder` with `UseFilter` + `UseScriptApproval`.
10. **Workflows** — sequential / concurrent / custom graphs.
11. **Dynamic agent teams** — planner-controlled team size + topology.
12. **Agent-to-agent** — in-process, handoff, remote A2A.
13. **Human-in-the-loop** — tool approvals (`ApprovalRequiredAIFunction`
    → `ToolApprovalRequestContent`).
14. **Security & privacy** — PII redaction, prompt-injection heuristics,
    rate limits via `DelegatingChatClient` middleware.
15. **Evaluation** — local checks + LLM-as-judge.
16. **Observability** — OpenTelemetry traces and metrics, GenAI conventions.
17. **Cost / caching / routing** — `CostAccountantChatClient` +
    `BudgetGuardChatClient` + `SemanticCacheChatClient` +
    `EscalatingChatClient` pipeline (helper types live in
    `Support/Pipeline/`).
18. **Enterprise auth & multi-tenancy** — `TenantContext`, tenant-scoped
    tools, per-tenant rate limiter, tenant-namespaced session keys.
19. **Advanced PII** — German entities (Steuer-ID, Sozial-ID,
    Personalausweis, KFZ, DE-IBAN), reversible tokenization via
    `PiiVault`, streaming-safe redaction, inbound/outbound policy split,
    audit trail (helper types live in `Support/Pii/`).
20. **Policy engine** — declarative `ToolPolicy` table evaluated against
    `CallingContext`; outcomes Allow / RequireApproval / Block + audit trail.
21. **Red-team safety eval** — static attack corpus, per-category
    pass/fail, JSON regression report.
22. **GDPR rights** — stable subject id, fan-out export / erase /
    rectify, retention scheduler (Art. 5(1)(e)).
23. **EU AI Act readiness** — Art. 4 literacy, Art. 50 disclosure,
    Annex IV system card, Art. 12 high-risk run log, CRA prep.
24. **Declarative agents** — `kind: Prompt` YAML loaded via
    `ChatClientPromptAgentFactory.CreateFromYamlAsync`.
25. **Declarative workflows** — `kind: Workflow` YAML + PowerFx +
    `DeclarativeWorkflowBuilder.Eject` source-gen path.
26. **AG-UI** — `AGUIChatClient` against an `app.MapAGUI(path, agent)`
    server. Complements MCP (agent↔tools) and A2A (agent↔agent).

When adding a scenario, update `AgentDemo/Program.cs`, the scenario map in
`README.md`, this list, and keep the file comments in tutorial style.

## Coding Style

- Target `net10.0` and keep `Nullable` enabled. Both flow from
  `Directory.Build.props` — don't restate them in `.csproj`.
- Reach for `AIAgent` as the public abstraction unless provider-specific
  code is the topic being taught.
- Prefer small, deterministic fake tools for demos.
- Tool descriptions matter; write `[Description]` text as model-facing prompt.
- Keep context providers stateless. Per-session state belongs in
  `AgentSession.StateBag`. Per-call state flows through
  `ChatOptions.AdditionalProperties` (see `SecurityChatClient` /
  `OneOSAssistant.Agent.Security.SecurityChatClient` for the pattern).
- Mutating tools must use `ApprovalRequiredAIFunction`.
- Keep UI files build-free: plain HTML, CSS, and JavaScript.
- For one-line agent turns inside scenarios use `Ui.RunTurnAsync` /
  `Ui.TryRunTurnAsync`. Don't reintroduce the local `Turn` / `TryRun`
  helper that scenarios used to duplicate.

## Docs Hygiene

Agent Framework and A2A APIs are moving. Before changing framework-facing code,
check current Microsoft Learn or Context7 docs for:

- `Microsoft.Agents.AI`
- `Microsoft.Agents.AI.Workflows`
- `Microsoft.Agents.AI.A2A`
- `Microsoft.Agents.AI.Hosting.A2A.AspNetCore`
- `Microsoft.Extensions.AI`

README currently records the last docs/NuGet check date. Update that note when
you intentionally refresh package versions or API patterns.

## ProductionAssistant Notes

- `Program.cs` owns DI, CORS (origins from `Assistant:AllowedOrigins`),
  rate limiting (per `X-User-Id` then per remote-IP), OpenTelemetry
  (tracing and metrics), optional JwtBearer auth, static files, chat
  endpoints, and A2A / AG-UI endpoint mapping.
- `DevOpsAssistantFactory` is the single place to compose the agent.
- Stores are injected via interfaces (`IConversationStore`, `ISessionStore`,
  `IPendingApprovalsStore`, `IApprovalHistoryStore`). The concrete in-memory
  classes are dev-only — swap for Redis/Cosmos/Postgres without touching
  endpoints.
- `ConversationStore` uses `ImmutableList<TranscriptItem>` swapped via CAS
  for transcript appends. Conversation count is capped per user by
  `Assistant:MaxSessionsPerUser` (LRU drop).
- `SessionStore` persists `AgentSession` as a JSON blob via the framework's
  `SerializeSessionAsync` / `DeserializeSessionAsync` — sessions are
  portable across replicas. Endpoints hydrate per turn.
- `PendingApprovalsCleanupService` (hosted) drops orphaned approvals older
  than `Assistant:PendingApprovalTtl` (default 1 h).
- Per-request state — `PrivacyCounters` + `Citations` — is owned by
  `AgentRequestScope` (IDisposable). `PrivacyCounters` flow through
  `ChatOptions.AdditionalProperties[SecurityChatClient.PrivacyCountersKey]`;
  the citations sink is still AsyncLocal-backed because
  `AIContextProvider.InvokingContext` does not expose a per-run mutable
  bag in the current MAF preview.
- The frontend consumes POST-based SSE through `fetch` and `ReadableStream`;
  do not replace it with `EventSource` unless the backend API changes to GET.

## OneOSAssistant Notes

- This app is a blueprint for an existing C# modular monolith + Angular
  frontend, mainly for a German car rental/subscription platform.
- It should remain runnable without API keys. Use simulated orchestration
  until a task explicitly asks to connect real LLMs, Freshdesk, Azure AI
  Search, or backend module services.
- `OneOSModuleCatalog` is the source of truth for module agents, tool
  descriptors, and flows. Add modules there before changing the UI.
- `OneOSOrchestrator` should show routing and execution strategy. Keep real
  domain logic in module-owned services/tools, not in the orchestrator.
- `OneOSPolicyCatalog` is deterministic policy-as-code. Mutating financial,
  contract, payment, or customer communication tools must require approval.
- Tenancy is threaded through every store and the PII vault. Conversation
  and session stores key by composite `(tenantId, …)`; `PiiVault` partitions
  its token maps per tenant. `SecurityChatClient` reads the tenant from
  `ChatOptions.AdditionalProperties[PiiVault.TenantPropertyKey]`.
- `ITenantContextResolver` has two implementations: `HeaderTenantContextResolver`
  (dev — trusts `X-User-Id` / `X-Tenant-Id` headers) and
  `JwtClaimsTenantContextResolver` (production — reads from validated JWT
  claims, registered when `Assistant:Auth:JwtBearer:Authority` is set).
- `OneOSInvoiceDisputeWorkflow.ParallelReadsExecutor` enforces a per-task
  timeout so one slow module doesn't stall the dispute synthesis. Failed
  module reads surface as `ModuleReadOutput { Result=null, Error=… }`.
- The frontend is build-free HTML/CSS/JS by design, but its component
  layout is intended to map cleanly to Angular libraries/features later.

## Safety Rules

- Never commit real API keys, tokens, connection strings, or production URLs.
- Do not add tools that execute arbitrary shell, SQL, filesystem, or network
  operations without a narrow allowlist and approval flow.
- If adding A2A remote calls, document auth, timeout, retry, and state-loss
  behavior. Remote agents are services, not local functions.
