using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

/// <summary>
/// A refund to propose: typed, as raw JSON under an effect name, or a mail the agent does not declare, in as many
/// rounds as <paramref name="Rounds"/> says.
/// </summary>
public sealed record RefundState(
    string Order, decimal Amount, string Kind = "typed", string? Raw = null, string? EffectName = null, string? Outcome = null, int Rounds = 1);

public sealed record RefundReceipt(string RefundId, string OrderId, decimal Amount);

[Effect("payments.refund", Requires = ["payments.refund"])]
public sealed partial record IssueRefund(string OrderId, decimal Amount) : IEffect<RefundReceipt>
{
    /// <summary>A note that never reaches the payment system, the parse, or the action hash.</summary>
    [JsonIgnore]
    public string? Memo { get; init; }
}

public sealed record RefundLine(string OrderId, decimal Amount, bool DryRun);

/// <summary>Refunds in a batch: a list of lines, lines by order, and a note the contract leaves out while it is null.</summary>
[Effect("payments.batch-refund", Requires = ["payments.refund"])]
public sealed partial record IssueRefunds(IReadOnlyList<RefundLine> Lines, IReadOnlyDictionary<string, RefundLine> ByOrder) : IEffect<RefundReceipt>
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }
}

public sealed record MailReceipt(string MessageId);

[Effect("mail.send", Requires = ["mail.send"])]
public sealed partial record SendMail(string To, string Body) : IEffect<MailReceipt>;

/// <summary>
/// Proposes a refund, then reports how it ended, and proposes it again while rounds are left. It declares only
/// the refund capability.
/// </summary>
[Agent("refunder", Requires = ["payments.refund"])]
public partial class RefundAgent(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<RefundState> Propose(RefundState state, AgentContext context)
    {
        log.Ran(context);
        return state.Kind switch
        {
            "raw" => Effect(state, new Proposal(state.EffectName ?? "payments.refund", JsonDocument.Parse(state.Raw!).RootElement), then: Next.Report),
            "mail" => Effect(state, new SendMail("ops@example.com", "refund issued"), then: Next.Report),
            _ => Effect(state, new IssueRefund(state.Order, state.Amount) { Memo = $"attempt {context.Attempt}" }, then: Next.Report),
        };
    }

    [AgentNode]
    public NodeResult<RefundState> Report(RefundState state, AgentContext context)
    {
        log.Ran(context);
        var outcome = context.Outcome<RefundReceipt>() switch
        {
            EffectOutcome<RefundReceipt>.Succeeded succeeded => $"succeeded {succeeded.Result.RefundId}",
            EffectOutcome<RefundReceipt>.Denied denied => $"denied: {denied.Reason}",
            EffectOutcome<RefundReceipt>.Unknown unknown => $"unknown: {unknown.Reason}",
            _ => "no effect",
        };
        log.Note(outcome);
        return state.Rounds > 1
            ? Next.Propose(state with { Outcome = outcome, Rounds = state.Rounds - 1 })
            : Complete(state with { Outcome = outcome });
    }
}

/// <summary>The dispatch of an effect that did it and then died before it returned.</summary>
public sealed class SimulatedCrash() : Exception("The worker died after the effect went out.");

/// <summary>
/// The external system the test effects reach: it does each refund once per idempotency key. Every dispatch
/// first checks that an Allow decision of its own attempt is already recorded, so a dispatch without one
/// does nothing and is listed in <see cref="Undecided"/>.
/// </summary>
public sealed class EffectLedger
{
    private readonly object _gate = new();
    private readonly Dictionary<string, RefundReceipt> _refunds = [];
    private readonly List<(string Key, Guid Execution, int Attempt)> _calls = [];
    private readonly List<string> _undecided = [];

    public IGovernanceAuditStore? Audit { get; set; }

    /// <summary>How many more dispatches do the refund and then die.</summary>
    public int CrashesLeft { get; set; }

    /// <summary>How many more refund handlers fail as they are created, before any dispatch.</summary>
    public int CreateFailuresLeft { get; set; }

    /// <summary>Runs after each refund is done, before the dispatch returns.</summary>
    public Action? AfterRefund { get; set; }

    /// <summary>Runs as each refund handler is created, before a failure that <see cref="CreateFailuresLeft"/> plants.</summary>
    public Action? BeforeCreate { get; set; }

    public IReadOnlyList<(string Key, Guid Execution, int Attempt)> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    public IReadOnlyDictionary<string, RefundReceipt> Refunds
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, RefundReceipt>(_refunds);
            }
        }
    }

    public IReadOnlyList<string> Undecided
    {
        get
        {
            lock (_gate)
            {
                return [.. _undecided];
            }
        }
    }

    public async ValueTask RequireDecisionAsync(EffectContext context)
    {
        var decisions = await Audit!.ListGovernanceRecordsAsync(new GovernanceRecordQuery
        {
            ExecutionId = context.ExecutionId,
            Kind = GovernanceRecordKind.EffectDecision,
        });
        if (!decisions.Any(d => d.Record is { Decision: GovernanceDecision.Allow } allow
                && allow.Attempt == context.Attempt && allow.ActionId == context.ActionId))
        {
            lock (_gate)
            {
                _undecided.Add($"{context.ExecutionId} attempt {context.Attempt}");
            }
            throw new InvalidOperationException($"Dispatch of {context.ExecutionId} attempt {context.Attempt} has no Allow decision recorded before it.");
        }
    }

    public void Created()
    {
        BeforeCreate?.Invoke();
        lock (_gate)
        {
            if (CreateFailuresLeft > 0)
            {
                CreateFailuresLeft--;
                throw new InvalidOperationException("The refund handler could not be created.");
            }
        }
    }

    public RefundReceipt Refund(IssueRefund refund, EffectContext context)
    {
        var receipt = Record(refund, context);
        AfterRefund?.Invoke();
        return receipt;
    }

    private RefundReceipt Record(IssueRefund refund, EffectContext context)
    {
        lock (_gate)
        {
            _calls.Add((context.IdempotencyKey, context.ExecutionId, context.Attempt));
            if (!_refunds.TryGetValue(context.IdempotencyKey, out var receipt))
            {
                receipt = new RefundReceipt($"refund-{_refunds.Count + 1}", refund.OrderId, refund.Amount);
                _refunds.Add(context.IdempotencyKey, receipt);
            }
            if (CrashesLeft > 0)
            {
                CrashesLeft--;
                throw new SimulatedCrash();
            }
            return receipt;
        }
    }
}

public sealed class RefundHandler : IEffectHandler<IssueRefund, RefundReceipt>
{
    private readonly EffectLedger ledger;

    public RefundHandler(EffectLedger ledger)
    {
        ledger.Created();
        this.ledger = ledger;
    }

    public async ValueTask<RefundReceipt> DispatchAsync(IssueRefund effect, EffectContext context, CancellationToken cancellationToken)
    {
        await ledger.RequireDecisionAsync(context);
        return ledger.Refund(effect, context);
    }
}

public sealed class BatchRefundHandler(EffectLedger ledger) : IEffectHandler<IssueRefunds, RefundReceipt>
{
    public async ValueTask<RefundReceipt> DispatchAsync(IssueRefunds effect, EffectContext context, CancellationToken cancellationToken)
    {
        await ledger.RequireDecisionAsync(context);
        return new RefundReceipt(context.IdempotencyKey, string.Join(",", effect.Lines.Select(l => l.OrderId)), effect.Lines.Sum(l => l.Amount));
    }
}

public sealed class MailHandler(EffectLedger ledger) : IEffectHandler<SendMail, MailReceipt>
{
    public async ValueTask<MailReceipt> DispatchAsync(SendMail effect, EffectContext context, CancellationToken cancellationToken)
    {
        await ledger.RequireDecisionAsync(context);
        return new MailReceipt(context.IdempotencyKey);
    }
}

/// <summary>An external policy engine whose answer each test sets.</summary>
public sealed class TestPolicyEngine : IExternalPolicyEngine
{
    private int _calls;

    public Func<EffectRequest, CancellationToken, ValueTask<PolicyDecision>> Decide { get; set; } = (_, _) => ValueTask.FromResult(PolicyDecision.Allow);

    public int Calls => Volatile.Read(ref _calls);

    public ValueTask<PolicyDecision> EvaluateAsync(EffectRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return Decide(request, cancellationToken);
    }
}
