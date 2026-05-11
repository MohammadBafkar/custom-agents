namespace OneOSAssistant.Agent.Architecture;

public enum ToolRiskLevel
{
    PublicRead,
    TenantRead,
    SensitiveRead,
    MutatingLowRisk,
    MutatingRegulated,
    ExternalCommunication
}

public enum PolicyOutcome
{
    Allow,
    RequireApproval,
    Block
}

public sealed record AgentModuleDescriptor(
    string Key,
    string DisplayName,
    string AgentName,
    string Purpose,
    string Owner,
    string Color,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> ContextInputs,
    IReadOnlyList<string> DependsOn);

public sealed record AgentToolDescriptor(
    string Name,
    string ModuleKey,
    string Description,
    ToolRiskLevel Risk,
    bool RequiresApproval,
    IReadOnlyList<string> Reads,
    IReadOnlyList<string> Writes);

public sealed record AgentFlowDescriptor(
    string Key,
    string DisplayName,
    string Trigger,
    string ExecutionMode,
    IReadOnlyList<string> ModuleKeys,
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> ApprovalGates);

// Module-owned flow registry. Top-level AgentFlowDescriptor covers
// cross-module sagas (invoice-dispute, subscription-change). This descriptor
// is for the per-module catalog — module teams declare what their agent can
// do, with which tools, and whether each is gated by approval.
public sealed record AgentModuleFlow(
    string Key,
    string DisplayName,
    string Trigger,
    IReadOnlyList<string> Tools,
    bool RequiresApproval,
    string? Notes = null);

public sealed record AgentGraphNode(
    string Id,
    string Label,
    string Kind,
    string ModuleKey,
    string Status);

public sealed record AgentGraphEdge(
    string From,
    string To,
    string Label);

public sealed record AgentArchitectureSnapshot(
    IReadOnlyList<AgentModuleDescriptor> Modules,
    IReadOnlyList<AgentToolDescriptor> Tools,
    IReadOnlyList<AgentFlowDescriptor> Flows,
    IReadOnlyDictionary<string, IReadOnlyList<AgentModuleFlow>> FlowsByModule,
    IReadOnlyList<AgentGraphNode> Nodes,
    IReadOnlyList<AgentGraphEdge> Edges);
