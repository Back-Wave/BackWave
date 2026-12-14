using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

/// <summary>
/// A guardian run: the mode its ward runs in, how deep the wards go, what each refunds, and what it read back.
/// <c>FlakyMerge</c> makes the first attempt of its Merge node throw, and <c>ReadAsGuardian</c>
/// makes Merge read the ward's state as the wrong type.
/// </summary>
public sealed record GuardianState(
    string Ward, int Depth = 0, decimal Amount = 40m, string? AddKey = null, string? AddValue = null, string? Outcome = null, bool FlakyMerge = false,
    bool ReadAsGuardian = false);

/// <summary>A ward run: its mode, how many wards it starts below it, and what it refunds.</summary>
public sealed record WardState(string Mode, int Depth = 0, decimal Amount = 40m, string? Outcome = null);

[JsonSerializable(typeof(GuardianState))]
[JsonSerializable(typeof(WardState))]
[JsonSerializable(typeof(Approve))]
[JsonSerializable(typeof(IssueRefund))]
[JsonSerializable(typeof(RefundReceipt))]
[JsonSerializable(typeof(SendMail))]
[JsonSerializable(typeof(MailReceipt))]
public partial class ChildTestJson : JsonSerializerContext;

/// <summary>
/// Starts one ward, optionally with one more scope attribute, and notes how it ended. It declares only the refund
/// capability.
/// </summary>
[Agent("guardian", Requires = ["payments.refund"])]
public partial class GuardianAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<GuardianState> Start(GuardianState state, AgentContext context)
    {
        log.Ran(context);
        var added = state.AddKey is null ? null : ScopeAttributes.Empty.With(state.AddKey, state.AddValue!);
        return StartChild<WardAgent, WardState>(state, new WardState(state.Ward, state.Depth, state.Amount), then: Next.Merge, added);
    }

    [AgentNode]
    public NodeResult<GuardianState> Merge(GuardianState state, AgentContext context)
    {
        log.Ran(context);
        if (state.FlakyMerge && context.Attempt == 1)
        {
            throw new InvalidOperationException("the guardian stumbled");
        }
        var outcome = state.ReadAsGuardian ? $"read {context.Child<GuardianState>()?.GetType().Name}" : Describe(context.Child<WardState>());
        log.Note($"guardian: {outcome}");
        return Complete(state with { Outcome = outcome });
    }

    public static string Describe(ChildOutcome<WardState>? child) => child switch
    {
        ChildOutcome<WardState>.Completed completed => $"completed {completed.State.Outcome}",
        ChildOutcome<WardState>.Failed failed => $"failed: {failed.Reason}",
        ChildOutcome<WardState>.Cancelled cancelled => $"cancelled: {cancelled.Reason}",
        _ => "no child",
    };
}

/// <summary>
/// Starts a ward below it while its depth is above 0, then acts by its mode: completes, fails, throws, waits for
/// an approval, refunds, refunds twice, or sends a mail. It declares the refund and the mail capabilities.
/// </summary>
[Agent("ward", Requires = ["payments.refund", "mail.send"])]
public partial class WardAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<WardState> Start(WardState state, AgentContext context)
    {
        log.Ran(context);
        return state.Depth > 0
            ? StartChild<WardAgent, WardState>(state, state with { Depth = state.Depth - 1 }, then: Next.Act)
            : Next.Act(state);
    }

    [AgentNode]
    public NodeResult<WardState> Act(WardState state, AgentContext context)
    {
        log.Ran(context);
        if (context.Child<WardState>() is { } below)
        {
            log.Note($"ward {state.Depth} read: {GuardianAgent.Describe(below)}");
        }
        var approved = context.Signal<Approve>() is not null;
        return state.Mode switch
        {
            "complete" => Complete(state with { Outcome = "done" }),
            "fail" => Fail("the ward gave up"),
            "throw" => throw new InvalidOperationException("the ward broke"),
            "wait" => approved ? Complete(state with { Outcome = "approved" }) : Suspend.For<Approve>(state),
            "wait-refund" => approved ? Refund(state, state.Amount) : Suspend.For<Approve>(state),
            "refund" or "refund-twice" => Refund(state, state.Amount),
            "mail" => Effect(state, new SendMail("ops@example.com", "from a ward"), then: Next.Report),
            _ => Fail($"unknown mode {state.Mode}"),
        };
    }

    [AgentNode]
    public NodeResult<WardState> Report(WardState state, AgentContext context)
    {
        log.Ran(context);
        var outcome = state.Mode == "mail"
            ? context.Outcome<MailReceipt>() switch
            {
                EffectOutcome<MailReceipt>.Succeeded => "mailed",
                EffectOutcome<MailReceipt>.Denied denied => $"denied: {denied.Reason}",
                _ => "unknown",
            }
            : context.Outcome<RefundReceipt>() switch
            {
                EffectOutcome<RefundReceipt>.Succeeded succeeded => $"refunded {succeeded.Result.Amount}",
                EffectOutcome<RefundReceipt>.Denied denied => $"denied: {denied.Reason}",
                _ => "unknown",
            };
        log.Note($"ward {state.Depth}: {outcome}");
        return state.Mode == "refund-twice"
            ? Refund(state with { Mode = "refund" }, 20m)
            : Complete(state with { Outcome = outcome });
    }

    private static NodeResult<WardState> Refund(WardState state, decimal amount)
        => Effect(state, new IssueRefund($"ward-{state.Depth}-{amount}", amount), then: Next.Report);
}
