using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace AgentDemo.Scenarios;

// Scenario 04 — Context providers: agent memory and RAG.
//
// THE MENTAL MODEL
//   A ChatClientAgent invocation flows through this pipeline:
//       agent middleware  →  ChatHistoryProvider (loads history)
//                          →  AIContextProviders (inject context: memories, RAG, instructions)
//                          →  IChatClient middleware
//                          →  LLM
//   After the LLM responds, the same providers are notified so they can
//   *learn* from the new turn (extract memories, log audit trails, etc.).
//
// WHAT this shows
//   • A "UserPreferences" provider that records "I prefer X" facts and
//     replays them as instructions on later turns.
//   • A tiny in-memory RAG provider that retrieves docs and prepends them as
//     a system message. For production, use the framework's built-in
//     TextSearchProvider + a VectorStore — same shape, real index.
//   • Per-session state stored on the AgentSession's StateBag, not on
//     the provider instance (providers are shared across sessions — keep
//     them stateless).
//
// WHEN to use this pattern
//   • Memory: facts the user has stated, preferences, role.
//   • RAG: grounding answers in documents the model didn't see in training.
//   • Audit: every invocation, write the messages to a store (StoreAIContextAsync).
//
// WHEN NOT to use a context provider
//   • If the data is dynamic per-call and the model should decide *whether*
//     to fetch it, expose it as a tool instead. Context providers inject
//     unconditionally; tools are pulled on demand.
public sealed class Scenario04_ContextProviders : IScenario
{
    public string Number => "04";
    public string Title => "Context providers: memory and RAG";
    public string OneLiner => "AIContextProvider, per-session state, in-memory RAG.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var openAi = config.CreateOpenAIClient();
        ChatClient chatClient = openAi.GetChatClient(config.Model);

        // --- Part 1: A memory-style provider ---
        Ui.Section("Part 1: Memory provider (user preferences)");
        Ui.Note("UserPreferencesProvider remembers facts the user states and re-injects them.");

        var prefs = new UserPreferencesProvider();
        AIAgent prefAgent = chatClient.AsAIAgent(new ChatClientAgentOptions
        {
            Name = "PrefBot",
            ChatOptions = new ChatOptions { Instructions = "You are a friendly assistant. Honor the user's stated preferences." },
            AIContextProviders = new List<AIContextProvider> { prefs },
        });

        var session = await prefAgent.CreateSessionAsync(ct);
        await Turn(prefAgent, session, "I prefer responses in metric units and bullet points.", ct);
        await Turn(prefAgent, session, "How far is the Moon from Earth?", ct);

        // --- Part 2: A RAG-style provider ---
        Ui.Section("Part 2: RAG provider (document grounding)");
        Ui.Note("The provider runs before the LLM call, fetches relevant docs, and prepends them.");

        var rag = new InMemoryDocsRagProvider(BuildSampleDocs());
        AIAgent ragAgent = chatClient.AsAIAgent(new ChatClientAgentOptions
        {
            Name = "DocsBot",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "Answer ONLY from the supplied context documents. " +
                    "If the answer is not in the documents, say you don't know.",
            },
            AIContextProviders = new List<AIContextProvider> { rag },
        });

        var ragSession = await ragAgent.CreateSessionAsync(ct);
        await Turn(ragAgent, ragSession, "What's our policy on staging deployments after 4pm Friday?", ct);
        await Turn(ragAgent, ragSession, "Do we have a published SLA for the auth service?", ct);
        await Turn(ragAgent, ragSession, "What's the capital of France?", ct); // out-of-corpus → should decline.

        Ui.Section("Takeaways");
        Console.WriteLine("  • Providers run AROUND each invocation: inject before, learn after.");
        Console.WriteLine("  • Keep provider instances STATELESS. Per-session state lives on AgentSession.StateBag.");
        Console.WriteLine("  • Use a context provider for unconditional injection; use tools for on-demand fetch.");
        Console.WriteLine("  • Production: use TextSearchProvider + a real VectorStore (Azure AI Search, pgvector, Redis).");
    }

    private static async Task Turn(AIAgent agent, AgentSession session, string text, CancellationToken ct)
    {
        Ui.User(text);
        var resp = await agent.RunAsync(text, session, cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(resp.Text);
    }

    // --------------------------------------------------------------------
    // A context provider that learns simple "I prefer X" statements and
    // replays them as a system message on subsequent turns.
    //
    // Design notes:
    //  • The provider INSTANCE is shared across sessions — never store
    //    per-session state in instance fields.
    //  • Per-session preferences live on AgentSession.StateBag, which is the
    //    framework's typed, serialization-aware state store.
    //  • Override ProvideAIContextAsync to inject; override StoreAIContextAsync
    //    to learn from new messages.
    // --------------------------------------------------------------------
    private sealed class UserPreferencesProvider : AIContextProvider
    {
        private const string StateKey = "user.preferences";

        protected override ValueTask<AIContext> ProvideAIContextAsync(
            InvokingContext context, CancellationToken cancellationToken = default)
        {
            if (context.Session is null)
                return new ValueTask<AIContext>(new AIContext());

            var list = ReadPrefs(context.Session);
            if (list.Count == 0)
                return new ValueTask<AIContext>(new AIContext());

            var note = "User preferences (honor strictly): " + string.Join("; ", list);
            return new ValueTask<AIContext>(new AIContext
            {
                Messages = new List<ChatMessage> { new(ChatRole.System, note) },
            });
        }

        protected override ValueTask StoreAIContextAsync(
            InvokedContext context, CancellationToken cancellationToken = default)
        {
            if (context.Session is null)
                return ValueTask.CompletedTask;

            var list = ReadPrefs(context.Session);
            var changed = false;
            foreach (var msg in context.RequestMessages)
            {
                if (msg.Role != ChatRole.User) continue;
                var text = msg.Text ?? "";
                var ix = text.IndexOf("I prefer ", StringComparison.OrdinalIgnoreCase);
                if (ix >= 0)
                {
                    var slice = text[(ix + "I prefer ".Length)..].TrimEnd('.', ' ');
                    if (!string.IsNullOrWhiteSpace(slice) &&
                        !list.Contains(slice, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(slice);
                        changed = true;
                    }
                }
            }
            if (changed) context.Session.StateBag.SetValue(StateKey, list);
            return ValueTask.CompletedTask;
        }

        private static List<string> ReadPrefs(AgentSession session)
        {
            if (session.StateBag.TryGetValue<List<string>>(StateKey, out var existing) && existing is not null)
                return existing;
            var fresh = new List<string>();
            session.StateBag.SetValue(StateKey, fresh);
            return fresh;
        }
    }

    // --------------------------------------------------------------------
    // A toy RAG provider: keyword-matches the latest user message against a
    // tiny doc corpus and injects matches as a system message.
    // --------------------------------------------------------------------
    private sealed class InMemoryDocsRagProvider : AIContextProvider
    {
        private static readonly char[] Punctuation = [',', '.', '?', '!'];
        private readonly IReadOnlyList<(string Title, string Body)> _docs;

        public InMemoryDocsRagProvider(IReadOnlyList<(string Title, string Body)> docs) => _docs = docs;

        protected override ValueTask<AIContext> ProvideAIContextAsync(
            InvokingContext context, CancellationToken cancellationToken = default)
        {
            // The AIContext on InvokingContext carries the input messages for
            // this invocation. Grab the most recent user turn for grounding.
            var latest = context.AIContext.Messages?
                .LastOrDefault(m => m.Role == ChatRole.User)?.Text;
            if (string.IsNullOrWhiteSpace(latest))
                return new ValueTask<AIContext>(new AIContext());

            // Tokenize the query once, then score each doc against it.
            var queryTokens = Tokenize(latest);
            var hits = _docs
                .Select(d => (Doc: d, Score: Overlap(queryTokens, d.Body)))
                .Where(t => t.Score > 0)
                .OrderByDescending(t => t.Score)
                .Take(3)
                .Select(t => t.Doc)
                .ToList();

            if (hits.Count == 0)
                return new ValueTask<AIContext>(new AIContext());

            var grounding = "Context documents:\n" +
                string.Join("\n\n", hits.Select(d => $"## {d.Title}\n{d.Body}"));

            return new ValueTask<AIContext>(new AIContext
            {
                Messages = new List<ChatMessage> { new(ChatRole.System, grounding) },
            });
        }

        private static HashSet<string> Tokenize(string text) =>
            text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Trim(Punctuation).ToLowerInvariant())
                .Where(w => w.Length > 3)
                .ToHashSet();

        private static int Overlap(HashSet<string> queryTokens, string body) =>
            Tokenize(body).Count(queryTokens.Contains);
    }

    private static (string Title, string Body)[] BuildSampleDocs() => new[]
    {
        ("Deployment Policy",
         "Production and staging deployments are frozen Friday 16:00 local through Monday 08:00 " +
         "unless a Sev1 incident is open. Off-hours deploys require on-call approval."),
        ("Auth Service SLA",
         "The auth service has a 99.95% monthly availability SLA, p95 latency under 200ms for /login, " +
         "and on-call response under 5 minutes for Sev1."),
        ("Incident Severity Matrix",
         "P1: customer-facing outage. P2: degraded experience for >10% users. " +
         "P3: limited impact, workaround exists. P4: cosmetic."),
    };
}
