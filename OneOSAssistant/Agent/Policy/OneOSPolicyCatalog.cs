using OneOSAssistant.Agent.Architecture;
using OneOSAssistant.Agent.Orchestration;

namespace OneOSAssistant.Agent.Policy;

// Declarative policy table.
//
// One row per (Risk, optional Role) combination. Evaluation picks the most
// specific match — Role-targeted rules win over Role-agnostic ones. There is
// no procedural `if` in Evaluate; every decision is a row a reader (and a
// compliance auditor) can see in this file.
public sealed class OneOSPolicyCatalog
{
    public IReadOnlyList<ToolPolicyRule> Rules { get; } =
    [
        new(
            Name: "support-sensitive-read-review",
            AppliesToRisk: ToolRiskLevel.SensitiveRead,
            AppliesToRole: "support",
            Outcome: PolicyOutcome.RequireApproval,
            Reason: "Support agents can see sensitive domain data only through a reviewed flow."),

        new(
            Name: "public-support-read",
            AppliesToRisk: ToolRiskLevel.PublicRead,
            AppliesToRole: null,
            Outcome: PolicyOutcome.Allow,
            Reason: "Support articles and manuals are public to authenticated backoffice users."),

        new(
            Name: "tenant-read",
            AppliesToRisk: ToolRiskLevel.TenantRead,
            AppliesToRole: null,
            Outcome: PolicyOutcome.Allow,
            Reason: "Tenant-scoped read tools are allowed after normal backend permission checks."),

        new(
            Name: "sensitive-read",
            AppliesToRisk: ToolRiskLevel.SensitiveRead,
            AppliesToRole: null,
            Outcome: PolicyOutcome.Allow,
            Reason: "Sensitive reads are allowed for non-support roles, but outputs are audited and PII-aware."),

        new(
            Name: "mutating-regulated",
            AppliesToRisk: ToolRiskLevel.MutatingRegulated,
            AppliesToRole: null,
            Outcome: PolicyOutcome.RequireApproval,
            Reason: "Accounting, contract, payment, and customer-impacting mutations require human approval."),

        new(
            Name: "external-communication",
            AppliesToRisk: ToolRiskLevel.ExternalCommunication,
            AppliesToRole: null,
            Outcome: PolicyOutcome.RequireApproval,
            Reason: "Creating tickets or sending customer communication must be reviewed before submission.")
    ];

    public ToolPolicyDecision Evaluate(AgentToolDescriptor tool, OneOSRequestContext context)
    {
        // First: try to match a Role-specific rule for this risk. Then: the
        // role-agnostic default. Specificity is encoded in evaluation order,
        // not in procedural overrides — every applicable rule is in `Rules`.
        var roleRule = Rules.FirstOrDefault(r =>
            r.AppliesToRisk == tool.Risk &&
            r.AppliesToRole is not null &&
            r.AppliesToRole.Equals(context.Role, StringComparison.OrdinalIgnoreCase));

        var rule = roleRule ?? Rules.FirstOrDefault(r =>
            r.AppliesToRisk == tool.Risk &&
            r.AppliesToRole is null);

        if (rule is null)
        {
            return new ToolPolicyDecision(
                ToolName: tool.Name,
                Outcome: PolicyOutcome.Block,
                RuleName: "default-deny",
                Reason: "No matching policy rule was registered for this tool risk.",
                RequiresApproval: false);
        }

        return new ToolPolicyDecision(
            ToolName: tool.Name,
            Outcome: rule.Outcome,
            RuleName: rule.Name,
            Reason: rule.Reason,
            RequiresApproval: rule.Outcome == PolicyOutcome.RequireApproval || tool.RequiresApproval);
    }
}

public sealed record ToolPolicyRule(
    string Name,
    ToolRiskLevel AppliesToRisk,
    string? AppliesToRole,
    PolicyOutcome Outcome,
    string Reason);

public sealed record ToolPolicyDecision(
    string ToolName,
    PolicyOutcome Outcome,
    string RuleName,
    string Reason,
    bool RequiresApproval);
