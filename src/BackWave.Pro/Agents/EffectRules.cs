using System.Buffers;
using System.Security.Cryptography;
using System.Text;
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
/// <param name="Problem">Why the proposal cannot be evaluated, or null when it parsed.</param>
/// <param name="Required">The capabilities the effect requires.</param>
/// <param name="Declared">The capabilities the run's agent declared at its start: its ceiling.</param>
/// <param name="Policies">The effect's own policies, bound to the request.</param>
/// <param name="Constraints">The constraints of every effect, bound to the request.</param>
/// <param name="External">What the external engine said.</param>
/// <param name="ActionHash">The action's hash, or null when the proposal did not parse or has no canonical form.</param>
/// <param name="Approval">The answer to the action's approval that came, if any.</param>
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
    ApprovalEvidence Approval);

/// <summary>A governed effect's decision.</summary>
/// <param name="Decision">Allow, Deny, or Held.</param>
/// <param name="ReasonCode">A short machine-readable reason.</param>
/// <param name="Reason">Why, in words.</param>
/// <param name="Capability">The capability concerned, or null.</param>
/// <param name="HoldControl">For Held, the control that holds the run.</param>
/// <param name="Trace">One line per check, in the order they ran.</param>
/// <param name="ApprovalId">For an Allow that an approval met, the approval.</param>
internal sealed record PolicyVerdict(
    GovernanceDecision Decision, string ReasonCode, string Reason, string? Capability, Guid? HoldControl, IReadOnlyList<string> Trace,
    Guid? ApprovalId = null);

/// <summary>The decisions of a governed effect, as pure functions.</summary>
internal static class EffectRules
{
    /// <summary>
    /// Decides one proposal. The checks run in order: the controls, the proposal itself, the agent's declared
    /// capabilities, the effect's policies, the constraints, and the external engine's result. The first deny
    /// decides. With no deny, a disable at dispatch holds the run. Otherwise the effect is allowed only when a
    /// policy of the effect or the engine covers it; a constraint never does. A check that throws denies.
    /// </summary>
    public static PolicyVerdict Evaluate(EffectEvaluation input)
    {
        var trace = new List<string>();
        (string Code, string Reason, string? Capability)? denied = null;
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

        if (input.Problem is { } problem)
        {
            Deny(problem.Code, problem.Reason);
        }
        else
        {
            foreach (var capability in input.Required.Where(c => !input.Declared.Contains(c)))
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
                case ExternalResult.Decided { Decision.Reason: var reason }:
                    Deny("external-denied", $"The external engine denied it: {reason}");
                    break;
                case ExternalResult.Failed failed:
                    Deny("external-unavailable", $"The external engine {failed.Why}.");
                    break;
            }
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
        return new PolicyVerdict(GovernanceDecision.Allow, "allowed", $"Effect '{input.Effect}' is allowed.", capabilityConcerned, null, trace);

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
                if (decision is not { IsAllowed: true })
                {
                    Deny(code, $"The {kind} '{check.Name}' denied it: {decision?.Reason ?? "it returned no decision"}");
                    continue;
                }
                trace.Add($"{kind} {check.Name}: allow");
            }
        }
    }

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
    /// The SHA-256, as lower-case hex, of the effect's name and its members in canonical JSON: object keys sorted
    /// by ordinal, no white space. The same effect with the same members always has the same hash.
    /// </summary>
    public static string? ActionHash(Guid action, string effect, JsonElement parameters) => throw new NotSupportedException();

    public static string ActionHash(string effect, JsonElement parameters)
    {
        var buffer = new ArrayBufferWriter<byte>();
        buffer.Write(Encoding.UTF8.GetBytes(effect));
        buffer.Write("\n"u8);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(writer, parameters);
        }
        return Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan)).ToLowerInvariant();
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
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
