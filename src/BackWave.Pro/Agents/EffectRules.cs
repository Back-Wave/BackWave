using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>What the governed step got from the external policy engine before it evaluated.</summary>
internal abstract record ExternalResult
{
    private ExternalResult()
    {
    }

    public static readonly ExternalResult NotConfigured = new None();

    /// <summary>No engine is set.</summary>
    public sealed record None : ExternalResult;

    /// <summary>The controls denied first, so the engine was not asked.</summary>
    public sealed record NotAsked : ExternalResult;

    /// <summary>The engine decided.</summary>
    public sealed record Decided(PolicyDecision Decision) : ExternalResult;

    /// <summary>The engine threw, timed out, or is not registered.</summary>
    public sealed record Failed(string Why) : ExternalResult;
}

/// <summary>Why a proposal cannot be evaluated: the effect is unknown or its parameters do not parse.</summary>
internal sealed record EffectProblem(string Code, string Reason);

/// <summary>Everything a governed effect's decision depends on, read or fetched before it is made.</summary>
/// <param name="Effect">The proposed effect's name.</param>
/// <param name="Controls">What the active controls decide at dispatch.</param>
/// <param name="Hold">The control that holds the run at dispatch, or null.</param>
/// <param name="Problem">Why the proposal cannot be evaluated: it did not parse, or its bound cannot be read. Null when neither.</param>
/// <param name="Required">The capabilities the effect requires.</param>
/// <param name="Declared">
/// The capabilities the run may use (<see cref="Delegation.Grants"/>): those its agent and the agent of every run
/// above it declared, less those the controls take away.
/// </param>
/// <param name="Policies">The effect's own policies, bound to the request.</param>
/// <param name="Constraints">The constraints of every effect, bound to the request.</param>
/// <param name="External">What the external engine said.</param>
/// <param name="ActionHash">The action's hash, or null when the proposal did not parse or has no canonical form.</param>
/// <param name="Approval">The answer to the action's approval that came, if any.</param>
/// <param name="RerunRequested">Whether a rerun of the execution that proposed the effect was requested.</param>
internal sealed record EffectEvaluation(
    string Effect,
    AgentControlDecision Controls,
    (HoldReason Reason, Guid ControlId)? Hold,
    EffectProblem? Problem,
    IReadOnlyList<string> Required,
    IReadOnlyCollection<string> Declared,
    IReadOnlyList<NamedCheck> Policies,
    IReadOnlyList<NamedCheck> Constraints,
    ExternalResult External,
    string? ActionHash,
    ApprovalEvidence Approval,
    bool RerunRequested = false);

/// <summary>A governed effect's decision.</summary>
/// <param name="Decision">Allow, Deny, or Held.</param>
/// <param name="ReasonCode">A short machine-readable reason.</param>
/// <param name="Reason">Why, in words.</param>
/// <param name="Capability">The capability concerned, or null.</param>
/// <param name="HoldControl">For Held, the control that holds the run.</param>
/// <param name="Trace">One line per check, in the order they ran.</param>
/// <param name="ApprovalId">For an Allow given with an approval, the approval.</param>
/// <param name="TurnedAway">For a RequireApproval that an approval did not meet, that approval.</param>
internal sealed record PolicyVerdict(
    GovernanceDecision Decision, string ReasonCode, string Reason, string? Capability, Guid? HoldControl, IReadOnlyList<string> Trace,
    Guid? ApprovalId = null, Guid? TurnedAway = null);

/// <summary>The decisions of a governed effect, as pure functions.</summary>
internal static class EffectRules
{
    /// <summary>
    /// Decides one proposal. The checks run in order: the controls, a rerun of the proposer, the proposal itself, the agent's declared
    /// capabilities, the effect's policies, the constraints, the external engine's result, and then the answer
    /// to the approval, if any. The first deny decides. The checks run with the approver of an approval of this
    /// action hash. The approval meets a check that requires one, and a check that finds the approver
    /// insufficient turns that approver's answer away; a rejection, an approval of another hash, and, when a
    /// check asks, an expiry, an approval that another action used, and an action with no hash deny. With no
    /// deny, a disable at dispatch holds the run, and then an ask requires an approval, for the first time or
    /// after an answer it turned away. Otherwise the effect is
    /// allowed, with the approval when one came, only when a policy of the effect or the engine covers it; a
    /// constraint never does. A check that throws denies.
    /// </summary>
    public static PolicyVerdict Evaluate(EffectEvaluation input)
    {
        var trace = new List<string>();
        (string Code, string Reason, string? Capability)? denied = null;
        var asks = new List<string>();
        var approved = input.Approval as ApprovalEvidence.Approved;
        void Deny(string code, string reason, string? capability = null)
        {
            trace.Add($"deny {code}: {reason}");
            denied ??= (code, reason, capability);
        }

        foreach (var (code, reason, capability) in ControlDenials(input.Controls, input.Required))
        {
            Deny(code, reason, capability);
        }
        if (denied is null)
        {
            trace.Add($"controls: {input.Controls.Mode}");
        }
        if (input.RerunRequested)
        {
            Deny("rerun-requested", "A rerun of the execution that proposed it was requested, so its proposal never goes out.");
        }

        if (input.Problem is { } problem)
        {
            Deny(problem.Code, problem.Reason);
        }
        else
        {
            foreach (var capability in input.Required.Where(c => !input.Declared.Contains(c) && !ControlsDeny(input.Controls, c)))
            {
                Deny("not-declared", $"Agent does not declare capability '{capability}', which effect '{input.Effect}' requires.", capability);
            }
            if (input.Policies.Count == 0 && input.External is ExternalResult.None)
            {
                Deny("no-policy", $"No policy of effect '{input.Effect}' and no external engine covers it.");
            }
            Run("policy", input.Policies, "policy-denied");
            Run("constraint", input.Constraints, "constraint-denied");
            switch (input.External)
            {
                case ExternalResult.Decided { Decision.IsAllowed: true }:
                    trace.Add("external: allow");
                    break;
                case ExternalResult.Decided { Decision.RequiresApproval: true } asked:
                    AskOrMeet("external engine", asked.Decision);
                    break;
                case ExternalResult.Decided { Decision.Reason: var reason }:
                    Deny("external-denied", $"The external engine denied it: {reason}");
                    break;
                case ExternalResult.Failed failed:
                    Deny("external-unavailable", $"The external engine {failed.Why}.");
                    break;
            }
        }

        if (asks.Count > 0 || input.Approval is not ApprovalEvidence.None)
        {
            Approve();
        }

        var capabilityConcerned = denied?.Capability ?? input.Required.FirstOrDefault();
        if (denied is { } deny)
        {
            return new PolicyVerdict(GovernanceDecision.Deny, deny.Code, deny.Reason, capabilityConcerned, null, trace);
        }
        if (input.Controls.Mode == AgentControlMode.Disable && input.Hold is { Reason: HoldReason.Paused, ControlId: var control })
        {
            trace.Add($"hold: control {control:D}");
            return new PolicyVerdict(
                GovernanceDecision.Held, "disabled", $"A disable holds the run until it is lifted. {string.Join(" ", input.Controls.Reasons)}",
                capabilityConcerned, control, trace);
        }
        if (asks.Count > 0)
        {
            return approved is null
                ? new PolicyVerdict(GovernanceDecision.RequireApproval, "approval-required", string.Join(" ", asks), capabilityConcerned, null, trace)
                : new PolicyVerdict(
                    GovernanceDecision.RequireApproval, "approval-insufficient",
                    $"The approval of '{approved.Approver}' does not meet it, so the run waits for another answer. {string.Join(" ", asks)}",
                    capabilityConcerned, null, trace, TurnedAway: approved.ApprovalId);
        }
        var allowed = approved is null
            ? $"Effect '{input.Effect}' is allowed."
            : $"Effect '{input.Effect}' is allowed with the approval of '{approved.Approver}'"
                + (approved.ApproverChecked ? "." : ", whom no CheckApprover or CheckSignal checked.");
        return new PolicyVerdict(GovernanceDecision.Allow, "allowed", allowed, capabilityConcerned, null, trace, approved?.ApprovalId);

        void Ask(string reason)
        {
            trace.Add($"ask approval: {reason}");
            asks.Add(reason);
        }

        void AskOrMeet(string check, PolicyDecision decision)
        {
            if (approved is not null && !decision.IsApproverInsufficient)
            {
                trace.Add($"{check}: the approval of {approved.Approver} meets it");
            }
            else if (approved is not null)
            {
                Ask($"The {check} finds the approver insufficient: {decision.Reason}");
            }
            else
            {
                Ask($"The {check} requires an approval: {decision.Reason}");
            }
        }

        void Approve()
        {
            switch (input.Approval)
            {
                case ApprovalEvidence.None when input.ActionHash is null:
                    Deny("approval-unbindable", $"Effect '{input.Effect}' needs an approval, and a string of its parameters is not valid Unicode, so they have no canonical form to bind one to.");
                    break;
                case ApprovalEvidence.Approved { ActionHash: var hash } when hash != input.ActionHash:
                case ApprovalEvidence.Rejected { ActionHash: var other } when other != input.ActionHash:
                    Deny("approval-mismatch", "The answer is for another action hash, so it does not approve this action.");
                    break;
                case ApprovalEvidence.Approved { ApprovalId: var id, Approver: var approver, ApproverChecked: var vetted }:
                    trace.Add($"approval {id:D} by {approver}{(vetted ? "" : ", unchecked")}{(asks.Count > 0 ? ": turned away" : "")}");
                    break;
                case ApprovalEvidence.Rejected rejected:
                    Deny("approval-rejected", $"{rejected.Approver} rejected it: {rejected.Reason}");
                    break;
                case ApprovalEvidence.Expired when asks.Count > 0:
                    Deny("approval-expired", "The approval expired: no answer came before the deadline.");
                    break;
                case ApprovalEvidence.Used used when asks.Count > 0:
                    Deny("approval-used", $"Approval {used.ApprovalId:D} allowed another action, and an approval allows one action only.");
                    break;
            }
        }

        void Run(string kind, IReadOnlyList<NamedCheck> checks, string code)
        {
            foreach (var check in checks)
            {
                PolicyDecision? decision;
                try
                {
                    decision = check.Decide();
                }
                catch (Exception exception)
                {
                    Deny($"{kind}-threw", $"The {kind} '{check.Name}' threw {exception.GetType().Name}.");
                    continue;
                }
                if (decision is { RequiresApproval: true })
                {
                    AskOrMeet($"{kind} '{check.Name}'", decision);
                    continue;
                }
                if (decision is not { IsAllowed: true })
                {
                    Deny(code, $"The {kind} '{check.Name}' denied it: {decision?.Reason ?? "it returned no decision"}");
                    continue;
                }
                trace.Add($"{kind} {check.Name}: allow");
            }
        }
    }

    /// <summary>True when <paramref name="controls"/> deny an effect that requires <paramref name="capability"/>.</summary>
    public static bool ControlsDeny(AgentControlDecision controls, string capability) => ControlDenials(controls, [capability]).Count > 0;

    /// <summary>
    /// Every deny the controls alone give an effect that requires <paramref name="required"/>: a cancel, a
    /// quarantine, and a revoke of every capability or of one the effect requires. Empty when they deny nothing.
    /// </summary>
    public static IReadOnlyList<(string Code, string Reason, string? Capability)> ControlDenials(
        AgentControlDecision controls, IReadOnlyList<string> required)
    {
        var reasons = string.Join(" ", controls.Reasons);
        var denials = new List<(string, string, string?)>();
        switch (controls.Mode)
        {
            case AgentControlMode.Cancel:
                denials.Add(("cancelled", $"The run is cancelled. {reasons}", null));
                break;
            case AgentControlMode.Quarantine:
                denials.Add(("quarantined", $"The run is quarantined. {reasons}", null));
                break;
        }
        if (controls.Revoked.Contains(AgentControlRules.Every))
        {
            denials.Add(("revoked", $"Every capability is revoked for this run. {reasons}", null));
        }
        else if (required.FirstOrDefault(controls.Revoked.Contains) is { } revoked)
        {
            denials.Add(("revoked", $"Capability '{revoked}' is revoked for this run. {reasons}", revoked));
        }
        return denials;
    }

    /// <summary>
    /// The action hash: the SHA-256, as lower-case hex, of the canonical JSON (<see cref="CanonicalJson"/>) of
    /// <c>{"action": action, "effect": effect, "parameters": parameters}</c>. An approval names it, so it binds the
    /// approval to the proposing action, the effect, and its exact parameter values, whatever their key order or
    /// number formatting. Null when a string of the parameters is not valid Unicode: such an action has no hash
    /// to bind an approval to.
    /// </summary>
    public static string? ActionHash(Guid action, string effect, JsonElement parameters)
    {
        var buffer = new ArrayBufferWriter<byte>();
        buffer.Write("{\"action\":"u8);
        CanonicalJson.WriteString(buffer, action.ToString("D"));
        buffer.Write(",\"effect\":"u8);
        CanonicalJson.WriteString(buffer, effect);
        buffer.Write(",\"parameters\":"u8);
        try
        {
            CanonicalJson.Write(buffer, parameters);
        }
        catch (ArgumentException)
        {
            return null;
        }
        buffer.Write("}"u8);
        return Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan)).ToLowerInvariant();
    }

    /// <summary>
    /// True when an open dispatch of <paramref name="execution"/> will never get an outcome: the execution's job
    /// is gone or ended, so no attempt runs again to record one.
    /// </summary>
    public static bool IsAbandoned(JobRecord? execution) => execution is null || execution.State.IsTerminal();

    /// <summary>
    /// True while <paramref name="attempt"/> of <paramref name="execution"/> is live at <paramref name="now"/>, as
    /// the decision fence reads it: the job is leased, at that attempt, and its lease has not expired.
    /// </summary>
    public static bool IsLive(JobRecord? execution, int attempt, DateTimeOffset now)
        => execution is { State: JobState.Leased } && execution.Attempt == attempt && execution.LeaseExpiry > now;
}
