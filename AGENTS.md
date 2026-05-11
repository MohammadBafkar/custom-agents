# AGENTS.md

Guidance for coding agents working in this repository.

## Project Purpose

This repo is a training project for Microsoft Agent Framework on .NET 10. It has
three deliverables:

- `AgentDemo`: console scenarios that teach one agent pattern at a time.
- `ProductionAssistant`: ASP.NET Core assistant with SSE streaming UI, RAG,
  tools, approvals, security middleware, OpenTelemetry, and A2A hosting.
- `OneOSAssistant`: ASP.NET Core architecture blueprint for a module-aware
  assistant in a car rental/subscription modular monolith. It is mock-backed so
  it runs without secrets, but it exposes real contracts for orchestration,
  module agents, support knowledge, policy, approvals, and resumable state.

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
dotnet run -- 10
```

## Current Scenario Map

0. Library overview: read first. The MEAI ↔ Microsoft.Agents.AI ↔ vendor-SDK
   layer cake, middleware composition (`AsBuilder`+`Use`), tokenizers, and a
   package map covering every NuGet the rest of the deck references.
1. Basic agent: one-shot, streaming, sessions
2. Function tools, agent-as-tool, structured outputs
3. Context providers: memory and RAG
4. Workflows: sequential, concurrent, custom graphs
5. Human-in-the-loop and tool approvals
6. Evaluation: local checks and LLM-as-judge
7. Observability: OpenTelemetry traces and metrics
8. Security and privacy: PII, prompt-injection, rate limits
9. Adaptive orchestration: dynamic agent teams
10. Agent-to-agent: in-process, handoff, A2A
11. Same agent, many LLM providers
12. MCP tools: discover from a Model Context Protocol server, risk-classify,
    curate, and wrap mutating tools with `ApprovalRequiredAIFunction`
13. Advanced PII: German entities (Steuer-ID, Sozial-ID, Personalausweis,
    KFZ, DE-IBAN), reversible tokenization via `PiiVault`, streaming-safe
    boundary buffering, inbound/outbound policy split, audit trail
14. Policy engine: declarative `ToolPolicy` table evaluated per request
    against `CallingContext` (role / env / region / data class); outcomes
    Allow / RequireApproval / Block; full audit trail
15. GDPR rights: stable subject id, fan-out export/erase/rectify across
    every store, retention scheduler (Art. 5(1)(e))
16. EU AI Act readiness: Art. 4 literacy, Art. 50 disclosure (NOT reasoning),
    Annex IV system card, Art. 12 high-risk run log, CRA prep
17. Enterprise auth & multi-tenancy: `TenantContext` from claims, tenant-
    scoped tool catalog, per-tenant rate limiter, tenant-namespaced session keys
18. Red-team safety eval: static attack corpus (injection / PII-exfil /
    tool-misuse / jailbreak), per-category pass/fail, JSON regression report
19. Cost / caching / routing: `CostAccountantChatClient` + `BudgetGuard` +
    `SemanticCache` + `EscalatingChatClient` pipeline
20. Agent Skills: portable capability packages with progressive disclosure.
    Three provider types — `AgentInlineSkill`, `AgentClassSkill<T>`, file-based
    `AgentSkillsProvider(skillPath)` — combined via `AgentSkillsProviderBuilder`
    with `UseFilter` + `UseScriptApproval`
21. AG-UI: standardized agent↔UI protocol over HTTP POST + SSE.
    `AGUIChatClient` connects to a remote endpoint exposed by
    `app.MapAGUI(path, agent)`. Complements MCP (agent↔tools) and A2A
    (agent↔agent); pair with CopilotKit on the frontend
22. Declarative agents: `kind: Prompt` YAML loaded via
    `ChatClientPromptAgentFactory.CreateFromYamlAsync`. Agent
    instructions, model options, and structured output schema as data
23. Three middleware types: Agent Run, Function Invocation,
    IChatClient. Pick the smallest scope that fits the concern
24. Session persistence: AgentSession continuity, the
    Serialize/Deserialize surface, compaction, server-managed sessions
25. Declarative workflows: `kind: Workflow` YAML with PowerFx
    expressions and the `DeclarativeWorkflowBuilder.Eject` source-gen path
26. Hosted tools + OpenAI Responses API: `GetResponsesClient()` for
    server-managed state and hosted tools (code interpreter, file search,
    web search, image generation, hosted MCP)

When adding a scenario, update `AgentDemo/Program.cs`, the scenario map in
`README.md`, and keep the file comments in tutorial style.

## Coding Style

- Target `net10.0` and keep `Nullable` enabled.
- Use `AIAgent` as the public abstraction unless provider-specific code is the
  topic being taught.
- Prefer small, deterministic fake tools for demos.
- Tool descriptions matter; write `[Description]` text as model-facing prompt.
- Keep context providers stateless. Per-session state belongs in
  `AgentSession.StateBag`.
- Mutating tools must use `ApprovalRequiredAIFunction`.
- Keep UI files build-free: plain HTML, CSS, and JavaScript.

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

- `Program.cs` owns DI, CORS, rate limiting, OpenTelemetry, static files, chat
  endpoints, and A2A endpoint mapping.
- `DevOpsAssistantFactory` is the single place to compose the agent.
- `ConversationStore` and `PendingApprovalsStore` are in-memory teaching
  stores. Replace them with durable storage for real deployment.
- The frontend consumes POST-based SSE through `fetch` and `ReadableStream`;
  do not replace it with `EventSource` unless the backend API changes to GET.

## OneOSAssistant Notes

- This app is a blueprint for an existing C# modular monolith + Angular
  frontend, mainly for a German car rental/subscription platform.
- It should remain runnable without API keys. Use simulated orchestration until
  a task explicitly asks to connect real LLMs, Freshdesk, Azure AI Search, or
  backend module services.
- `OneOSModuleCatalog` is the source of truth for module agents, tool
  descriptors, and flows. Add modules there before changing the UI.
- `OneOSOrchestrator` should show routing and execution strategy. Keep real
  domain logic in module-owned services/tools, not in the orchestrator.
- `OneOSPolicyCatalog` is deterministic policy-as-code. Mutating financial,
  contract, payment, or customer communication tools must require approval.
- The frontend is build-free HTML/CSS/JS by design, but its component layout is
  intended to map cleanly to Angular libraries/features later.

## Safety Rules

- Never commit real API keys, tokens, connection strings, or production URLs.
- Do not add tools that execute arbitrary shell, SQL, filesystem, or network
  operations without a narrow allowlist and approval flow.
- If adding A2A remote calls, document auth, timeout, retry, and state-loss
  behavior. Remote agents are services, not local functions.
