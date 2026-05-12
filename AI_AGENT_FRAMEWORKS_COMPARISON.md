# AI Agent Frameworks and Libraries Comparison

Last verified: 2026-05-12.

This guide compares well-known, featureful, and widely used frameworks for
building AI agents. It is not a strict ranking. Treat it as a practical
selection aid: start with the stack that fits your language, deployment model,
state needs, and tolerance for framework complexity.

In this repository, **Microsoft Agent Framework** is still the default teaching
stack because the project targets .NET 10 and demonstrates agents, workflows,
MCP, A2A, approvals, security middleware, observability, and production hosting
in one ecosystem.

## Quick pick

| Need | Start with | Why |
| --- | --- | --- |
| .NET-first enterprise agents | Microsoft Agent Framework | Native `AIAgent`, `Microsoft.Extensions.AI`, workflows, MCP, A2A, OpenTelemetry, and provider adapters. |
| Python or TypeScript agent apps with a huge integration ecosystem | LangChain + LangGraph | High-level agents plus low-level durable orchestration, human-in-the-loop, persistence, and LangSmith observability. |
| RAG-heavy or private-data agents | LlamaIndex | Strong data ingestion, indexing, retrieval, query engines, and agent workflows over those data tools. |
| OpenAI-first agent runtime with few abstractions | OpenAI Agents SDK | Lightweight Python/TypeScript runtime for tools, handoffs, sessions, guardrails, tracing, hosted tools, and realtime agents. |
| Google/Gemini/Vertex AI agent development | Google ADK | Code-first agents, multi-language SDKs, Google Search and Vertex AI integration, local dev UI, and Agent Engine deployment. |
| Type-safe Python business apps | Pydantic AI | Pydantic-native typed dependencies, structured outputs, validation, evals, durable execution, MCP, A2A, and Logfire/OTel. |
| Role-based multi-agent automations | CrewAI | Agent/team/task metaphor, crews, flows, memory, knowledge, guardrails, callbacks, and deployment-oriented automation. |
| Multi-agent research, experiments, or custom protocols | AutoGen | AgentChat presets, teams, stateful agents, streaming, MCP workbenches, GraphFlow, Magentic-One, and custom agents. |
| Existing Semantic Kernel apps | Semantic Kernel | Kernel/plugins abstraction, agents, agent orchestration, and strong Microsoft ecosystem continuity. |
| Search/RAG pipelines with agents as pipeline components | Haystack | Pipeline-first architecture, retrievers, generators, evaluators, and a loop-based `Agent` component. |
| Minimal Python code agents and Hugging Face ecosystem | smolagents | Small API surface, `CodeAgent`, tool-calling agent, LiteLLM/local/HF model support, Hub tools, and sandbox options. |

## Comparison table

| Framework | Primary stack | Key features | Pros | Cons | Good use cases |
| --- | --- | --- | --- | --- | --- |
| Microsoft Agent Framework | C#, Python | `AIAgent`, `AgentSession`, tools, context providers, middleware, structured outputs, workflows, MCP tools, A2A hosting/client, provider adapters, OpenTelemetry-oriented production shape. | Best fit for this repo and .NET teams; clean public abstraction; good enterprise and interoperability story; encourages explicit workflows when needed. | APIs and package names are still moving; smaller community than LangChain; most examples assume Microsoft/.NET patterns. | ASP.NET assistants, .NET monolith integration, enterprise security/observability demos, A2A services, workflow-heavy agent apps. |
| LangChain + LangGraph | Python, TypeScript | `create_agent`, model/tool integrations, structured output, memory, middleware, guardrails, LangGraph durable execution, persistence, interrupts, human-in-the-loop, LangSmith tracing/evals/deployment. | Broadest ecosystem; easy start path; LangGraph gives production-grade stateful orchestration; provider-neutral. | Many concepts and packages; old examples may target pre-v1 APIs; full production setup often involves several LangChain products. | General agent apps, multi-provider agents, long-running workflows, human approvals, stateful automation, teams that want a large integration catalog. |
| LlamaIndex | Python, TypeScript | Data connectors, indexes, retrievers, query engines, `FunctionAgent`, `AgentWorkflow`, tools, handoffs, workflow state, streaming events, observability integrations. | Excellent for agents over private data; good bridge between RAG and agents; multi-agent workflows are approachable. | Less ideal when data/RAG is not central; complex ingestion/index choices can dominate architecture. | Knowledge assistants, document-heavy RAG, agentic search, research/report workflows, private data products. |
| OpenAI Agents SDK | Python, TypeScript | Agents, function tools, hosted tools, agents as tools, handoffs, guardrails, sessions, human-in-the-loop, MCP, built-in tracing, realtime/voice agents, sandbox agents. | Small primitive set; strong OpenAI model/tool integration; good default tracing; easy to teach. | OpenAI-first defaults; less broad than LangChain for non-OpenAI integrations; SDK runtime is another abstraction over Responses API. | OpenAI-native support agents, tool-using assistants, voice/realtime agents, small teams that want a managed loop without a large framework. |
| Google ADK | Python, TypeScript, Go, Java | Code-first `Agent`, tools, multi-tool agents, agent teams, workflow agents, sessions/memory, callbacks, artifacts, MCP, A2A, local web/CLI runtime, evaluation, Agent Engine deployment. | Strong Gemini/Vertex path; multi-language support; good local developer tooling; cloud deployment story is clear. | Best experience is inside Google ecosystem; less broadly adopted than LangChain in general Python agent projects. | Gemini/Vertex AI systems, Google Search grounded agents, cloud-native agent deployments, teams already on Google Cloud. |
| Pydantic AI | Python | Typed agents, dependency injection, Pydantic structured output, function tools/toolsets, capabilities, model-agnostic providers, Logfire/OTel observability, evals, durable execution, MCP, A2A, UI event streams. | Strong type safety and validation; natural fit for FastAPI/Pydantic teams; good testing/eval story. | Younger ecosystem than LangChain; Python-only; less convenient if you do not want Pydantic-style modeling. | Typed business agents, API backends, validated structured outputs, testable support workflows, teams already using Pydantic/FastAPI. |
| CrewAI | Python | Agents, tasks, crews, sequential/hierarchical processes, flows, state, memory, knowledge, guardrails, callbacks, human-in-the-loop triggers, tool ecosystem, deployment/automation features. | Very readable role/task model; quick to prototype collaborative teams; flows give more production structure. | Role-play abstractions can hide control flow; less suited for low-level deterministic workflow engineering than graph runtimes. | Research/report teams, content/market workflows, business process automations, teams that think in roles, tasks, and managers. |
| AutoGen | Python, .NET ecosystem pieces | AgentChat, preset agents, tools/workbenches, teams, selector group chat, swarm, Magentic-One, GraphFlow, memory/RAG, logging, tracing, state serialization, custom agents. | Strong multi-agent experimentation framework; flexible event-driven core; useful reference for orchestration patterns. | More research/prototyping feel; can be lower-level than teams expect; Microsoft Agent Framework is the clearer strategic .NET path. | Multi-agent prototypes, research systems, custom agent protocols, experiments with team topologies and handoffs. |
| Semantic Kernel | C#, Python, Java | Kernel, plugins, planners/function calling, `ChatCompletionAgent`, agent orchestration patterns, Azure/OpenAI integrations, Microsoft ecosystem samples. | Mature plugin/kernel mental model; useful in existing SK apps; cross-language support; strong Microsoft docs. | New .NET agent work may be better served by Microsoft Agent Framework; some agent orchestration features are experimental or evolving. | Existing SK investments, plugin-heavy assistants, Microsoft 365/Azure integrations, migration bridge toward Agent Framework. |
| Haystack | Python | Pipelines, document stores, retrievers, rankers, generators, evaluators, loop-based `Agent`, tools, streaming callbacks, multimodal messages with supported generators. | Strong search/RAG pipeline architecture; agent can sit inside a larger pipeline; good for retrieval systems. | Agent abstraction is narrower than full agent runtimes; custom orchestration can require pipeline design work. | Search assistants, extractive/generative QA, RAG systems, production NLP pipelines that need optional tool use. |
| smolagents | Python | `CodeAgent`, `ToolCallingAgent`, multi-step execution, HF Inference/Transformers/Ollama/LiteLLM models, Hub tool sharing, MCP/LangChain/Space tools, sandboxed code execution options. | Very small and readable; good for learning and quick code-agent experiments; strong Hugging Face fit. | Experimental API caveats; fewer enterprise workflow primitives; code execution requires careful sandboxing. | Lightweight experiments, local/HF model agents, code-action agents, demos where framework simplicity matters. |

## Samples

These are intentionally tiny sketches. They show the programming model, not full
production setup, retries, secrets, logging, auth, approval, or persistence.

### Microsoft Agent Framework

```csharp
using Microsoft.Agents.AI;
using OpenAI;

OpenAIClient client = new(Environment.GetEnvironmentVariable("OPENAI_API_KEY"));

AIAgent agent = client.GetChatClient("gpt-4o-mini").AsAIAgent(
    name: "PatternTutor",
    instructions: "Explain agent architecture choices briefly.");

Console.WriteLine(await agent.RunAsync("When should I use a workflow?"));
```

### LangChain

```python
from langchain.agents import create_agent

def get_weather(city: str) -> str:
    """Get weather for a city."""
    return f"It is sunny in {city}."

agent = create_agent(
    model="openai:gpt-5.4",
    tools=[get_weather],
    system_prompt="You are a helpful assistant.",
)

result = agent.invoke({
    "messages": [{"role": "user", "content": "Weather in Berlin?"}]
})
print(result["messages"][-1].content_blocks)
```

### LangGraph

```python
from typing_extensions import TypedDict
from langgraph.graph import StateGraph, START, END

class State(TypedDict):
    question: str
    answer: str

def answer(state: State):
    return {"answer": f"Draft answer for: {state['question']}"}

builder = StateGraph(State)
builder.add_node("answer", answer)
builder.add_edge(START, "answer")
builder.add_edge("answer", END)
graph = builder.compile()

print(graph.invoke({"question": "Why use durable execution?"})["answer"])
```

### LlamaIndex

```python
from llama_index.core.agent.workflow import FunctionAgent
from llama_index.llms.openai import OpenAI

def multiply(a: float, b: float) -> float:
    """Multiply two numbers."""
    return a * b

agent = FunctionAgent(
    tools=[multiply],
    llm=OpenAI(model="gpt-4o-mini"),
    system_prompt="You are a concise calculator assistant.",
)

response = await agent.run("What is 6 * 7?")
print(response)
```

### OpenAI Agents SDK

```python
from agents import Agent, Runner, function_tool

@function_tool
def get_weather(city: str) -> str:
    return f"It is sunny in {city}."

agent = Agent(
    name="SupportAgent",
    instructions="Answer briefly and use tools when helpful.",
    tools=[get_weather],
)

result = Runner.run_sync(agent, "What is the weather in Seattle?")
print(result.final_output)
```

### Google ADK

```python
from google.adk import Agent
from google.adk.tools import google_search

agent = Agent(
    name="researcher",
    model="gemini-flash-latest",
    instruction="Help users research topics thoroughly.",
    tools=[google_search],
)
```

### Pydantic AI

```python
from pydantic_ai import Agent

agent = Agent(
    "openai:gpt-5.2",
    instructions="Be concise and reply in one sentence.",
)

result = agent.run_sync("Where does 'hello world' come from?")
print(result.output)
```

### CrewAI

```python
from crewai import Agent, Crew, Process, Task

researcher = Agent(
    role="Researcher",
    goal="Find concise facts about the topic.",
    backstory="You write short, sourced research notes.",
    llm="gpt-4o",
)

task = Task(
    description="Research current agent framework tradeoffs.",
    expected_output="A short bullet list with recommendations.",
    agent=researcher,
)

crew = Crew(agents=[researcher], tasks=[task], process=Process.sequential)
result = crew.kickoff()
```

### AutoGen

```python
from autogen_agentchat.agents import AssistantAgent
from autogen_ext.models.openai import OpenAIChatCompletionClient

async def web_search(query: str) -> str:
    """Find information on the web."""
    return "AutoGen is a framework for multi-agent applications."

model_client = OpenAIChatCompletionClient(model="gpt-4.1-nano")
agent = AssistantAgent(
    name="assistant",
    model_client=model_client,
    tools=[web_search],
    system_message="Use tools to solve tasks.",
)

result = await agent.run(task="Find information on AutoGen")
print(result.messages[-1].content)
```

### Semantic Kernel

```csharp
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.Agents;

IKernelBuilder builder = Kernel.CreateBuilder();
builder.AddAzureOpenAIChatCompletion(/* deployment, endpoint, credential */);

Kernel kernel = builder.Build();

ChatCompletionAgent agent = new()
{
    Name = "SummarizationAgent",
    Instructions = "Summarize user input.",
    Kernel = kernel
};
```

### Haystack

```python
from haystack.components.agents import Agent
from haystack.components.generators.chat import OpenAIChatGenerator
from haystack.dataclasses import ChatMessage

agent = Agent(
    chat_generator=OpenAIChatGenerator(model="gpt-5.4-nano"),
    tools=[...],
    system_prompt="Answer with citations when tools provide sources.",
)

result = agent.run(messages=[ChatMessage.from_user("Summarize this source.")])
print(result["messages"][-1].text)
```

### smolagents

```python
from smolagents import CodeAgent, InferenceClientModel, DuckDuckGoSearchTool

model = InferenceClientModel()
agent = CodeAgent(
    tools=[DuckDuckGoSearchTool()],
    model=model,
)

result = agent.run("What is the current weather in Paris?")
print(result)
```

## Practical guidance

- Prefer **plain functions** when a deterministic function can solve the task.
  Use an agent only when the model must decide which tool or step is needed.
- Prefer **explicit workflows** for regulated, financial, destructive, or
  approval-heavy processes. Open-ended agent loops are harder to reason about.
- Treat **tools as a security boundary**. Mutating tools need narrow schemas,
  policy checks, idempotency, audit logs, and approval where appropriate.
- Separate **agent state** from business state. Agent memory is not a source of
  truth for orders, invoices, payments, customer data, or compliance records.
- Add **observability early**. Agent failures are often prompt, context, tool,
  state, or model-provider failures, not just code exceptions.
- Keep samples and demos **small and deterministic**. Complex framework
  features are easier to teach after the reader understands the smallest loop.

## Sources

- Microsoft Agent Framework overview:
  <https://learn.microsoft.com/agent-framework/overview/>
- Microsoft .NET AI ecosystem guidance:
  <https://learn.microsoft.com/dotnet/ai/dotnet-ai-ecosystem#microsoft-agent-framework>
- Microsoft Agent Framework OpenAI provider sample:
  <https://learn.microsoft.com/agent-framework/agents/providers/openai>
- Semantic Kernel agent orchestration:
  <https://learn.microsoft.com/semantic-kernel/frameworks/agent/agent-orchestration/>
- Semantic Kernel `ChatCompletionAgent`:
  <https://learn.microsoft.com/semantic-kernel/frameworks/agent/agent-types/chat-completion-agent>
- LangChain overview:
  <https://docs.langchain.com/oss/python/langchain/overview>
- LangChain philosophy and v1 history:
  <https://docs.langchain.com/oss/python/langchain/philosophy>
- LangGraph overview:
  <https://docs.langchain.com/oss/javascript/langgraph/overview>
- LangGraph durable execution:
  <https://docs.langchain.com/oss/python/langgraph/durable-execution>
- LlamaIndex basic agents:
  <https://docs.llamaindex.ai/en/stable/understanding/agent/>
- LlamaIndex multi-agent workflows:
  <https://docs.llamaindex.ai/en/stable/understanding/agent/multi_agent/>
- LlamaIndex observability:
  <https://docs.llamaindex.ai/en/latest/module_guides/observability/>
- OpenAI Agents SDK:
  <https://openai.github.io/openai-agents-python/>
- OpenAI Agents SDK guardrails:
  <https://openai.github.io/openai-agents-python/guardrails/>
- AutoGen AgentChat:
  <https://microsoft.github.io/autogen/stable/user-guide/agentchat-user-guide/index.html>
- AutoGen agents:
  <https://microsoft.github.io/autogen/stable/user-guide/agentchat-user-guide/tutorial/agents.html>
- AutoGen teams:
  <https://microsoft.github.io/autogen/stable/user-guide/agentchat-user-guide/tutorial/teams.html>
- CrewAI quickstart:
  <https://docs.crewai.com/en/quickstart>
- CrewAI processes:
  <https://docs.crewai.com/en/concepts/processes>
- CrewAI flows:
  <https://docs.crewai.com/en/concepts/flows>
- Pydantic AI overview:
  <https://pydantic.dev/docs/ai/overview/>
- Pydantic AI agents:
  <https://pydantic.dev/docs/ai/core-concepts/agent/>
- Haystack Agent component:
  <https://docs.haystack.deepset.ai/docs/agent>
- Google ADK:
  <https://adk.dev/>
- Google Cloud ADK overview:
  <https://cloud.google.com/vertex-ai/generative-ai/docs/agent-development-kit/overview>
- smolagents:
  <https://huggingface.co/docs/smolagents/index>
