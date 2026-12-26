using System.Data.Common;
using System.Text.Json;
using BackWave.Operations;
using BackWave.Storage;
using Microsoft.Extensions.Logging;

namespace BackWave.Pro.Agents;

/// <summary>Starts agent runs and reads their status. Get it with <c>client.Agents(services)</c> or from DI.</summary>
public interface IAgentClient
{
    /// <summary>Starts a run of <typeparamref name="TAgent"/> at its start node with <paramref name="state"/>.</summary>
    /// <typeparam name="TAgent">A registered agent class.</typeparam>
    /// <typeparam name="TState">The agent's state type.</typeparam>
    /// <param name="state">The state the start node receives.</param>
    /// <param name="options">Who starts the run and what it is about, or null.</param>
    /// <param name="transaction">
    /// Optional. When supplied, the run, its initial state, and its start node commit or roll back with your
    /// own writes in this transaction, and nothing of the run runs until it commits. The store must support
    /// transactional enqueue.
    /// </param>
    /// <param name="cancellationToken">Cancels the start until the run is stored.</param>
    /// <returns>
    /// The new run's id, once the run is stored, even when a later step of the start fails. The start writes the
    /// run's <see cref="GovernanceRecordKind.RunStarted"/> record; if that write fails, it is logged, and the run's
    /// first node writes it before it runs. When a cancel of the run's scope commits while the run starts, the
    /// run is cancelled at once and reads Cancelled; if that check fails, it is logged, and the cancel's second
    /// sweep or a node start ends the run. In a <paramref name="transaction"/>, the run is stored only when the
    /// transaction commits, the run's first node writes its RunStarted record, and that cancel always ends the
    /// run at its second sweep or at a node start.
    /// </returns>
    /// <exception cref="AgentStartRefusedException">
    /// A cancel, quarantine, disable, or drain control matches the run. The controls are read fresh, not from
    /// this process's copy. Nothing of the run is stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The agent is not registered, the store lacks an Agents capability, or the store rejected the run.
    /// Nothing of the run is stored.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// A <paramref name="transaction"/> was supplied, and the store does not support transactional enqueue.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="transaction"/> is not a transaction of the store, or the principal or the subject is longer
    /// than the store's <see cref="StoreBounds.MaxGovernanceTextLength"/>. Nothing of the run is stored.
    /// </exception>
    ValueTask<Guid> StartAsync<TAgent, TState>(
        TState state, AgentStartOptions? options = null, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        where TAgent : IAgent<TState>;

    /// <summary>
    /// Reads a run's status, the nodes it ran, and its latest committed state. The status reflects the agent
    /// controls up to the age of the controls cache, 5 seconds, when the control changed in another process. A
    /// run that waits on a delay keeps its <see cref="AgentWaitReason.Delay"/> status under a disable or a
    /// quarantine, and holds when the delay ends.
    /// </summary>
    /// <param name="runId">The run to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The run, or null when no agent run has this id.</returns>
    /// <exception cref="AgentStateIntegrityException">The run's latest state does not match its address.</exception>
    /// <exception cref="InvalidOperationException">
    /// The run's agent is not registered in this host, or the store does not keep state blobs or agent controls.
    /// </exception>
    ValueTask<AgentRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Reads the run until it ends: until it is neither <see cref="AgentRunStatus.Running"/> nor <see cref="AgentRunStatus.Waiting"/>.</summary>
    /// <param name="runId">The run to wait for.</param>
    /// <param name="pollInterval">How long to wait between reads. Defaults to 1 second.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns>The run in its final status.</returns>
    /// <exception cref="InvalidOperationException">
    /// No agent run has this id, the run's agent is not registered in this host, or the store does not keep state blobs.
    /// </exception>
    ValueTask<AgentRun> WaitAsync(Guid runId, TimeSpan? pollInterval = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Posts <paramref name="signal"/> to a run, serialized with the run's own agent's
    /// <c>JsonSerializerContext</c>. A node that suspended for a <typeparamref name="TSignal"/> takes it and
    /// runs again; a signal that comes before the run suspends waits in the run's inbox for
    /// <see cref="AgentsBuilder.SignalRetention"/>; once it expires untaken, a post with its dedupe key posts it
    /// again. Each signal is taken once. A repeat with the same
    /// <paramref name="dedupeKey"/> and the same content is harmless, so a sender can retry until it gets an
    /// answer. The controls are read fresh, not from this process's copy. Only a cancel refuses the signal: a
    /// run that a disable or a quarantine holds keeps it in its inbox and takes it after the lift or the release,
    /// while it has not expired (<see cref="AgentsBuilder.SignalRetention"/>).
    /// </summary>
    /// <typeparam name="TSignal">An <see cref="AgentSignalAttribute"/> record.</typeparam>
    /// <param name="runId">The run to signal.</param>
    /// <param name="signal">The signal.</param>
    /// <param name="dedupeKey">
    /// The sender's key for this signal, 1 to 128 characters, unique per run. A key that starts with
    /// <c>approval:</c> is reserved for the answers of <see cref="ApproveAsync"/> and <see cref="RejectAsync"/>, and
    /// one that starts with <c>child:</c> for the ends of child runs.
    /// </param>
    /// <param name="sender">Who sends the signal, or null. Stored with the signal as the poster states it.</param>
    /// <param name="cancellationToken">Cancels the post.</param>
    /// <returns>What happened to the signal.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="dedupeKey"/> is empty, too long, or starts with <c>approval:</c> or <c>child:</c>, or the serialized signal
    /// is larger than the store's <c>MaxSignalPayloadBytes</c>. Nothing is stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The name of <typeparamref name="TSignal"/> starts with <c>approval:</c> or <c>child:</c>, which BackWave
    /// Agents reserves for its own signals; the id is a workflow that is not an agent run; the run's agent is not
    /// registered in this host; or it does not list <typeparamref name="TSignal"/> in its
    /// <c>JsonSerializerContext</c>. Nothing is stored.
    /// </exception>
    ValueTask<AgentSignalResult> SignalAsync<TSignal>(
        Guid runId, TSignal signal, string dedupeKey, string? sender = null, CancellationToken cancellationToken = default)
        where TSignal : class, IAgentSignal;

    /// <summary>
    /// Approves the governed effect that a run waits on, by the action hash that <see cref="AgentRun.Wait"/> shows
    /// in <see cref="AgentWait.Approval"/>. The hash binds the approval to that one action: its effect, its exact
    /// parameters, and the node execution that proposed it. Read the hash with <see cref="GetRunAsync"/> before you
    /// approve: there is no approval without it by design, so an approver never approves an action they did not
    /// see. The approver is checked first by
    /// <see cref="GovernanceBuilder.CheckApprover"/>, or, when none is set, by <see cref="AgentsBuilder.CheckSignal"/>.
    /// With neither set, every approver is accepted, and the decision that uses the approval records that no
    /// check vetted the approver. The run takes the answers in the order they come, at once. The policies run
    /// again before the effect is dispatched, with <see cref="EffectRequest.Approver"/> set, so a later revoke or
    /// deny still stops it. The approval meets every policy that requires one, and a policy that returns
    /// <see cref="PolicyDecision.ApproverInsufficient"/> turns this approver's answer away: the decision records
    /// it, and the run waits for another answer until the same deadline. The approval allows the dispatch of
    /// that action only. Each approver answers once: a repeat of the same answer is harmless, also after the run
    /// took it, and another answer by the same approver conflicts. An answer after the run decided the action,
    /// or after the deadline, is <see cref="AgentApprovalResult.TooLate"/>: it is never taken, and expires when
    /// the run decides the action. Once the run decides the action, the answers it did not take expire. The
    /// controls are read fresh, and only a cancel refuses the answer.
    /// </summary>
    /// <param name="runId">The run that waits.</param>
    /// <param name="actionHash">The action hash of the approval the run waits on, 64 lower-case hex characters.</param>
    /// <param name="approver">Who approves, 1 to the store's <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.</param>
    /// <param name="cancellationToken">Cancels the answer.</param>
    /// <returns>What happened to the approval.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="actionHash"/> is not 64 lower-case hex characters, or <paramref name="approver"/> is blank or too long.
    /// </exception>
    /// <exception cref="InvalidOperationException">The id is a workflow that is not an agent run, or its agent is not registered in this host.</exception>
    ValueTask<AgentApprovalResult> ApproveAsync(Guid runId, string actionHash, string approver, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rejects the governed effect that a run waits on, as <see cref="ApproveAsync"/> approves it. The effect is
    /// denied for <paramref name="reason"/>, and the node after it reads the denial.
    /// </summary>
    /// <param name="runId">The run that waits.</param>
    /// <param name="actionHash">The action hash of the approval the run waits on, 64 lower-case hex characters.</param>
    /// <param name="approver">Who rejects, 1 to the store's <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.</param>
    /// <param name="reason">
    /// Why, as the decision record and the node after the effect show it, 1 to the store's
    /// <see cref="StoreBounds.MaxGovernanceTextLength"/> characters.
    /// </param>
    /// <param name="cancellationToken">Cancels the answer.</param>
    /// <returns>What happened to the rejection.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="actionHash"/> is not 64 lower-case hex characters, or <paramref name="approver"/> or
    /// <paramref name="reason"/> is blank or too long.
    /// </exception>
    /// <exception cref="InvalidOperationException">The id is a workflow that is not an agent run, or its agent is not registered in this host.</exception>
    ValueTask<AgentApprovalResult> RejectAsync(
        Guid runId, string actionHash, string approver, string reason, CancellationToken cancellationToken = default);
}

/// <summary>What <see cref="IAgentClient.ApproveAsync"/> or <see cref="IAgentClient.RejectAsync"/> did with an answer.</summary>
public enum AgentApprovalResult
{
    /// <summary>
    /// The run's inbox stored the answer while the run waited for it. The governed step can take it when it
    /// decides next, once no disable or quarantine holds the run, before any later answer. It never takes it
    /// when the wait times out before the answer is stored, or when the step is already deciding with another
    /// approver's answer: the answer then expires when the step decides the action.
    /// </summary>
    Posted,

    /// <summary>
    /// The run already has this answer from this approver. Nothing changed. After the run rolls over and the
    /// segment that took the answer is purged, a repeat is <see cref="TooLate"/> instead, and the run still
    /// refuses a second signal under the answer's dedupe key.
    /// </summary>
    AlreadyPresent,

    /// <summary>The run already has another answer to this approval from this approver. Nothing changed.</summary>
    Conflict,

    /// <summary>
    /// The run never asked for an approval with this action hash: the parameters or the proposal differ.
    /// Nothing changed.
    /// </summary>
    NotPending,

    /// <summary>
    /// The app's <see cref="GovernanceBuilder.CheckApprover"/>, or with none set its <see cref="AgentsBuilder.CheckSignal"/>,
    /// turned the approver away. Nothing changed, and the run goes on waiting.
    /// </summary>
    Ineligible,

    /// <summary>The run already holds the most signals it may hold that no node has taken. Nothing changed.</summary>
    InboxFull,

    /// <summary>No run has this id, or the run has ended or was cancelled. Nothing changed.</summary>
    RunEnded,

    /// <summary>A cancel control matches the run, so it takes no more answers. Nothing changed.</summary>
    Refused,

    /// <summary>
    /// The run's wait for this approval ended before the answer could count: the run decided the effect, or
    /// the deadline passed. The answer is never taken, and expires when the run decides the action.
    /// </summary>
    TooLate,
}

/// <summary>An approver that <see cref="GovernanceBuilder.CheckApprover"/> checks, and the approval they answer.</summary>
/// <param name="RunId">The run that waits.</param>
/// <param name="ActionId">The action: the node execution that proposed the effect.</param>
/// <param name="Effect">The effect's name.</param>
/// <param name="ActionHash">The action hash the approver answers.</param>
/// <param name="Approver">Who answers.</param>
/// <param name="Principal">Who started the run, or null.</param>
/// <param name="Subject">What the run is about, or null.</param>
/// <param name="Attributes">The run's scope attributes.</param>
/// <param name="Parameters">The effect's members, as the governed step parsed them, in camel case.</param>
/// <param name="RequiredCapabilities">The capabilities the effect requires.</param>
public sealed record AgentApproverRequest(
    Guid RunId, Guid ActionId, string Effect, string ActionHash, string Approver, string? Principal, string? Subject, ScopeAttributes Attributes,
    JsonElement Parameters, IReadOnlyList<string> RequiredCapabilities);

/// <summary>An approval that a run waits on, as <see cref="AgentWait.Approval"/> shows it to the approver.</summary>
/// <param name="ActionId">The action: the node execution that proposed the effect.</param>
/// <param name="Effect">The effect's name.</param>
/// <param name="ActionHash">The hash to pass to <see cref="IAgentClient.ApproveAsync"/>.</param>
/// <param name="Parameters">The effect's members, as the governed step parsed them, in camel case.</param>
public sealed record AgentPendingApproval(Guid ActionId, string Effect, string ActionHash, JsonElement Parameters)
{
    /// <summary>
    /// The capabilities the effect requires, so an approver can see what the action may do. The approval expires at
    /// <see cref="AgentWait.Until"/>.
    /// </summary>
    public IReadOnlyList<string> RequiredCapabilities { get; init; } = [];
}

/// <summary>What <see cref="IAgentClient.SignalAsync{TSignal}"/> did with a signal.</summary>
public enum AgentSignalResult
{
    /// <summary>The run's inbox took the signal, and a node that waits for it runs, once no disable or quarantine holds the run.</summary>
    Posted,

    /// <summary>The run already has this signal, with the same dedupe key and content. The waiting node is woken again.</summary>
    AlreadyPresent,

    /// <summary>The run already has a signal with this dedupe key and other content. Nothing changed.</summary>
    Conflict,

    /// <summary>The run already holds the most signals it may hold that no node has taken. Nothing changed.</summary>
    InboxFull,

    /// <summary>No run has this id, or the run has ended or was cancelled. Nothing changed.</summary>
    RunEnded,

    /// <summary>The app's <see cref="AgentsBuilder.CheckSignal"/> rejected the signal. Nothing changed.</summary>
    Rejected,

    /// <summary>A cancel control matches the run, so it takes no more signals. Nothing changed.</summary>
    Refused,
}

/// <summary>A signal that <see cref="IAgentClient.SignalAsync{TSignal}"/> is about to post, as <see cref="AgentsBuilder.CheckSignal"/> sees it.</summary>
/// <param name="RunId">The run the signal is for.</param>
/// <param name="Signal">The signal's name.</param>
/// <param name="DedupeKey">The sender's key for the signal.</param>
/// <param name="Sender">Who the poster says sends the signal, or null.</param>
public sealed record AgentSignalRequest(Guid RunId, string Signal, string DedupeKey, string? Sender);

/// <summary>Who starts a run and what it is about.</summary>
public sealed record AgentStartOptions
{
    /// <summary>Who started the run, for example a user id.</summary>
    public string? Principal { get; init; }

    /// <summary>What the run is about, for example a ticket id.</summary>
    public string? Subject { get; init; }

    /// <summary>The run's scope attributes, for example <c>tenant=acme</c>. They never change after the start.</summary>
    public ScopeAttributes Attributes { get; init; } = ScopeAttributes.Empty;
}

/// <summary>
/// Where a run is. The store keeps each run's status as this number in its run summary row, so a value never
/// changes once released and a new status takes a new number.
/// </summary>
public enum AgentRunStatus
{
    /// <summary>A node is due or running.</summary>
    Running = 0,

    /// <summary>The run waits, for the reason in <see cref="AgentRun.Wait"/>, and needs no worker until then.</summary>
    Waiting = 1,

    /// <summary>A node completed the run.</summary>
    Completed = 2,

    /// <summary>A node failed the run, a node kept failing until its attempts ran out, or the run passed one of its limits.</summary>
    Failed = 3,

    /// <summary>A node of the run was cancelled, or a cancel control ended the run.</summary>
    Cancelled = 4,

    /// <summary>A drain control ended the run before its next node.</summary>
    Drained = 5,
}

/// <summary>
/// Why a run waits. The store keeps each waiting run's reason as this number in its run summary row, so a value
/// never changes once released and a new reason takes a new number.
/// </summary>
public enum AgentWaitReason
{
    /// <summary>A node delayed the run.</summary>
    Delay = 0,

    /// <summary>A node suspended the run until a signal comes.</summary>
    Signal = 1,

    /// <summary>
    /// A disable control paused the run before its next node. Lifting the disable resumes it. When the run also waits
    /// for a signal, an approval, or a child run, <see cref="AgentRun.Wait"/> still shows what it waits for.
    /// </summary>
    Paused = 2,

    /// <summary>
    /// A quarantine control froze the run before its next node. Only <see cref="AgentOperator.ReleaseQuarantineAsync"/>
    /// or <see cref="AgentOperator.EndControlAsync"/> resumes it. Signals posted meanwhile wait in its inbox, in order.
    /// When the run also waits for a signal, an approval, or a child run, <see cref="AgentRun.Wait"/> still shows what
    /// it waits for.
    /// </summary>
    Quarantined = 3,

    /// <summary>A governed effect waits for a person to approve it, as <see cref="AgentWait.Approval"/> shows.</summary>
    Approval = 4,

    /// <summary>
    /// A budget had too little left for the run's next governed effect. Raising it with
    /// <see cref="AgentOperator.SetBudgetAsync"/> resumes the run, which tries the effect again; a cancel ends it.
    /// </summary>
    BudgetExhausted = 5,

    /// <summary>A node started a child run, and the run waits for it to end, as <see cref="AgentWait.ChildRunId"/> names it.</summary>
    Child = 6,
}

/// <summary>What a waiting run waits for.</summary>
/// <param name="Reason">Why it waits.</param>
/// <param name="Until">When the wait ends without a signal, or null when it waits until the signal, the lift, or the release comes.</param>
/// <param name="WaitKey">For a signal, the name of the signal the run waits for, also while a control holds the run.</param>
public sealed record AgentWait(AgentWaitReason Reason, DateTimeOffset? Until, string? WaitKey = null)
{
    /// <summary>
    /// For an approval, the effect that waits for it and the action hash to approve, also while a control holds the
    /// run; null otherwise. An approval posted while the run is held takes effect when the hold ends.
    /// </summary>
    public AgentPendingApproval? Approval { get; init; }

    /// <summary>For a child run, the child's id, also while a control holds the run; null otherwise.</summary>
    public Guid? ChildRunId { get; init; }

    /// <summary>
    /// For a signal, an approval, or a child run, the node execution that waits for it, also while a control holds
    /// the run; null otherwise. Apply an execution control to it with <see cref="AgentControlScope.Execution"/> to act
    /// on the wait. A cancel or a disable stops the action the run waits to take. A drain lets that action finish
    /// first. The id stays a handle for as long as the wait lasts, also after a signal that <see cref="AgentsBuilder.CheckSignal"/>
    /// denies and after a control that held the run is lifted. A signal or a child run is waited for by the execution that
    /// <see cref="AgentRun.Pending"/> lists. An approval is waited for by the governed step of the effect, which
    /// runs no node, so no list shows it.
    /// </summary>
    public Guid? ExecutionId { get; init; }
}

/// <summary>One node execution of a run: the slot that ran it, the node, and the fan-out branch it ran in.</summary>
/// <param name="ExecutionId">The node execution, the same across its attempts.</param>
/// <param name="Node">The node it ran.</param>
/// <param name="Branch">The fan-out branch it ran as, or null on the run's main chain.</param>
/// <param name="RerunOf">For a rerun, the execution it runs again, or null.</param>
public sealed record AgentNodeExecution(Guid ExecutionId, string Node, string? Branch = null, Guid? RerunOf = null);

/// <summary>A run as committed so far.</summary>
public sealed record AgentRun
{
    /// <summary>The run's id.</summary>
    public required Guid RunId { get; init; }

    /// <summary>The agent's name.</summary>
    public required string Agent { get; init; }

    /// <summary>The definition version the run started on.</summary>
    public required int Version { get; init; }

    /// <summary>The scope attributes the run started with.</summary>
    public required ScopeAttributes Attributes { get; init; }

    /// <summary>Where the run is.</summary>
    public required AgentRunStatus Status { get; init; }

    /// <summary>Why the run failed, when <see cref="Status"/> is <see cref="AgentRunStatus.Failed"/>.</summary>
    public string? FailureReason { get; init; }

    /// <summary>What the run waits for, when <see cref="Status"/> is <see cref="AgentRunStatus.Waiting"/>.</summary>
    public AgentWait? Wait { get; init; }

    /// <summary>
    /// Every node execution that ran and ended, first to last. A fan-out's branches come before its join
    /// node. A node that is due, runs, or waits is in <see cref="Pending"/> until it ends. An execution listed here ran
    /// its node, but it kept no state when it failed the run, when it failed until its attempts ran out, when a cancel
    /// stopped it during or between its attempts, or when a cancel ended the run while its node ran. <see cref="State"/>
    /// then does not hold its result. On a run that ended <see cref="AgentRunStatus.Cancelled"/> or
    /// <see cref="AgentRunStatus.Failed"/>, the last execution listed is often such an execution.
    /// </summary>
    public required IReadOnlyList<AgentNodeExecution> History { get; init; }

    /// <summary>
    /// The node executions that have not ended: the run's next node, due, running, or waiting on a delay,
    /// a signal, or a hold. While a fan-out runs, its unfinished branches and then its join node, listed before any
    /// of them starts. Apply an execution control to an id from this list with
    /// <see cref="AgentControlScope.Execution"/> to act on that execution until it ends, and set
    /// <see cref="AgentControlRequest.RunId"/> to this run, since an id listed here may have no job yet. While a
    /// disable or a quarantine holds an execution, or a branch that a join waits for, this list can show that
    /// execution under the id of the slot that resumes it. A cancel, a disable, or a quarantine of any id this list
    /// showed for it reaches it. Empty when the run has ended.
    /// </summary>
    public required IReadOnlyList<AgentNodeExecution> Pending { get; init; }

    /// <summary>
    /// The latest committed state, as JSON. Deserialize it with the agent's state type. A node execution that kept no
    /// state does not change it, so on a run that ended <see cref="AgentRunStatus.Cancelled"/> or
    /// <see cref="AgentRunStatus.Failed"/>, the state can come from an execution before the last one in
    /// <see cref="History"/>.
    /// </summary>
    public required JsonElement State { get; init; }

    /// <summary>The node executions the run started and what it spent, kept apart from the run's jobs.</summary>
    public required AgentRunTotals Totals { get; init; }

    /// <summary>
    /// The workflows the run holds now, in the order it ran in them: the first is the run id, unless a purge
    /// removed it, and the last is the segment the run goes on in. A run rolls over into a new segment after
    /// <see cref="AgentLimits.NodesPerSegment"/> node executions.
    /// </summary>
    public IReadOnlyList<Guid> Segments { get; init; } = [];

    /// <summary>When the run started.</summary>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>
    /// When the run ended: when the slot that completed, failed, cancelled, or drained it ended. Null while the run
    /// goes on or waits.
    /// </summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>Who started the run, as <see cref="AgentStartOptions.Principal"/> named them, or null.</summary>
    public string? Principal { get; init; }

    /// <summary>What the run is about, as <see cref="AgentStartOptions.Subject"/> named it, or null.</summary>
    public string? Subject { get; init; }

    /// <summary>The deployment the run started in, as <see cref="AgentsBuilder.DeploymentId"/> set it there.</summary>
    public string Deployment { get; init; } = "";

    /// <summary>For a child run, the run whose node started it; null for a run an app started.</summary>
    public Guid? ParentRunId { get; init; }

    /// <summary>
    /// The most node executions the run may start, as this host registers the run's agent with
    /// <see cref="AgentLimits.MaxNodeExecutions"/>; null for no limit. The run does not store its limit, so each host
    /// reads its own registration.
    /// </summary>
    public int? MaxNodeExecutions { get; init; }
}

internal sealed class AgentClient(
    IJobStore store, TimeProvider clock, AgentCatalog catalog, IAgentEntropy entropy, ILogger<AgentClient> logger) : IAgentClient
{
    public async ValueTask<Guid> StartAsync<TAgent, TState>(
        TState state, AgentStartOptions? options = null, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        where TAgent : IAgent<TState>
    {
        if (transaction is not null && !store.SupportsTransactionalEnqueue)
        {
            throw new NotSupportedException(
                "This storage adapter does not support Transactional Enqueue " +
                "(SupportsTransactionalEnqueue is false); start the run without a transaction instead.");
        }
        var agent = catalog.Find<TAgent, TState>();
        if (!AgentCatalog.HasCapabilities(store))
        {
            throw AgentCatalog.MissingCapability(store);
        }
        RequireAuditable(options?.Principal, nameof(AgentStartOptions.Principal));
        RequireAuditable(options?.Subject, nameof(AgentStartOptions.Subject));
        var index = (IRunIndexStore)store;
        var now = clock.GetUtcNow();
        var runId = entropy.NewRunId();
        var runKey = entropy.NewRunKey();
        var stateBytes = agent.Serialize(state);
        var definition = agent.Definition;
        var controls = await ((IAgentControlStore)store).ReadControlsAsync(cancellationToken).ConfigureAwait(false);
        var seed = new AgentSeed(
            runId, definition.Name, definition.Version, catalog.Deployment, definition.Name,
            options?.Principal, options?.Subject, options?.Attributes ?? ScopeAttributes.Empty, controls.Epoch, now, runKey,
            StateAddress.Of(runKey, stateBytes), definition.Capabilities);
        var decision = AgentControlRules.Decide(ControlPoint.RunStart, AgentRuns.Subject(seed, null, null), controls.Active);
        if (decision.Mode != AgentControlMode.Proceed)
        {
            throw new AgentStartRefusedException(definition.Name, decision);
        }
        var rawSeed = JsonSerializer.SerializeToUtf8Bytes(seed, AgentJson.Default.AgentSeed);

        var root = new NewJob(entropy.NewRootSlotId(), AgentSlot.WireName, AgentSlot.Payload(null, rawSeed), catalog.Queue, now)
        {
            Tags = AgentRuns.Tags(seed),
        };
        var started = await index.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Name = definition.Name, Members = [root] },
            now, seed.Input.Bytes, stateBytes, AgentRuns.IndexRows(seed),
            [.. agent.RunBudgets.Select(budget => BudgetRules.Own(runId, runId, budget))], AgentRunSummaries.Started(seed), transaction,
            cancellationToken).ConfigureAwait(false);
        if (started is not WorkflowEnqueueResult.Ok)
        {
            throw new InvalidOperationException($"Starting agent run {runId} returned {started}.");
        }
        if (transaction is not null)
        {
            return runId;
        }
        try
        {
            await ((IGovernanceAuditStore)store).AppendGovernanceRecordsAsync([AgentGovernance.RunStarted(seed)], now, cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AgentLog.RunStartedRecordFailed(logger, exception, runId);
        }
        try
        {
            await CancelIfACancelCameFirstAsync(seed, controls.Epoch).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AgentLog.StartCancelCheckFailed(logger, exception, runId);
        }
        return runId;
    }

    private void RequireAuditable(string? text, string what)
    {
        if (text?.Length > store.Bounds.MaxGovernanceTextLength)
        {
            throw new ArgumentException(
                $"The run's {what} is {text.Length} characters, more than the store's MaxGovernanceTextLength bound of {store.Bounds.MaxGovernanceTextLength}.",
                "options");
        }
    }

    /// <summary>
    /// Cancels the run just started when a cancel of its scope committed between the start's read of the
    /// controls and its commit. The cancel's sweep may have paged the scope before the run was in it. The run
    /// has committed, so the caller's token no longer stops this.
    /// </summary>
    private async ValueTask CancelIfACancelCameFirstAsync(AgentSeed seed, long readAt)
    {
        var controls = (IAgentControlStore)store;
        if (await controls.ReadControlEpochAsync(CancellationToken.None).ConfigureAwait(false) == readAt)
        {
            return;
        }
        var subject = AgentRuns.Subject(seed, null, null);
        var cancel = (await controls.ReadControlsAsync(CancellationToken.None).ConfigureAwait(false)).Active
            .FirstOrDefault(row => row.Verb == ControlVerb.Cancel
                && AgentControlRules.Decide(ControlPoint.RunStart, subject, [row]).Mode == AgentControlMode.Cancel);
        if (cancel is not null)
        {
            await new BackWaveOperator(store, clock).MarkWhileActiveThenCancelAsync(cancel.ControlId, seed.RunId, cancel.Actor, CancellationToken.None)
                .ConfigureAwait(false);
            catalog.Marks.MarkIfRoom(seed.RunId);
        }
    }

    public async ValueTask<AgentRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
        => await RunSegments.ReadAsync(store, runId, cancellationToken).ConfigureAwait(false) is { } run
            ? await ProjectAsync(store, clock, catalog, runId, run, cancellationToken).ConfigureAwait(false)
            : null;

    internal static async ValueTask<AgentRun> ProjectAsync(
        IJobStore store, TimeProvider clock, AgentCatalog catalog, Guid runId, RunGraph run, CancellationToken cancellationToken)
    {
        var (projected, state, _, _) = await ProjectWithoutStateAsync(store, clock, catalog, runId, run, cancellationToken).ConfigureAwait(false);
        return projected with { State = await StateAsync(store, run.Seed, run.Current, state, cancellationToken).ConfigureAwait(false) };
    }

    internal static async ValueTask<(AgentRun Run, StateAddress State, Guid StateSlot, BudgetHold? BudgetHold)> ProjectWithoutStateAsync(
        IJobStore store, TimeProvider clock, AgentCatalog catalog, Guid runId, RunGraph run, CancellationToken cancellationToken)
    {
        var seed = run.Seed;
        var agent = catalog.Find(seed.Definition);
        var startNode = agent.Definition.StartNode;

        var controlStore = store as IAgentControlStore ?? throw AgentCatalog.MissingCapability(store);
        var controls = await AgentControlSnapshot.For(controlStore).ReadAsync(clock, fresh: false, cancellationToken).ConfigureAwait(false);
        var projection = AgentRuns.Project(seed, startNode, run.RootId, run.Slots, clock.GetUtcNow(), controls.Active);
        var units = catalog.Governance.Units.Union(agent.RunBudgets.Select(b => b.Unit), StringComparer.Ordinal).ToList();
        var spent = await ((IBudgetStore)store).GetBudgetsAsync([.. units.Select(unit => BudgetRules.RunKey(runId, unit))], cancellationToken)
            .ConfigureAwait(false);
        var budgetHold = projection.BudgetHeldAt is { } held
            ? BudgetRules.HoldOf(catalog, seed, held, held.Payload.Parent is { } heldAfter ? run.Slots.GetValueOrDefault(heldAfter) : null)
            : null;
        return (new AgentRun
        {
            RunId = runId,
            Agent = seed.Definition,
            Version = seed.Version,
            Attributes = ScopeAttributes.FromSeed(seed.Attributes),
            Status = projection.Status,
            FailureReason = projection.FailureReason,
            Wait = projection.Wait,
            History = projection.History,
            Pending = projection.Pending,
            State = default,
            Totals = new AgentRunTotals(projection.Nodes, spent.ToDictionary(row => row.Unit, row => row.Consumed, StringComparer.Ordinal)),
            Segments = run.Segments,
            StartedAt = seed.StartedAt,
            EndedAt = projection.EndedAt,
            Principal = seed.Principal,
            Subject = seed.Subject,
            Deployment = seed.Deployment,
            ParentRunId = seed.Chain is [.., var parent] ? parent.RunId : null,
            MaxNodeExecutions = agent.Limits.MaxNodeExecutions,
        }, projection.State, projection.StateSlot, budgetHold);
    }

    internal static async ValueTask<JsonElement> StateAsync(IJobStore store, AgentSeed seed, Guid segment, StateAddress address, CancellationToken cancellationToken)
    {
        var blobs = store as IStateBlobStore ?? throw AgentCatalog.MissingCapability(store);
        using var document = JsonDocument.Parse(await AgentSlotRunner.ReadStateAsync(blobs, seed, segment, address, cancellationToken).ConfigureAwait(false));
        return document.RootElement.Clone();
    }

    public async ValueTask<AgentSignalResult> SignalAsync<TSignal>(
        Guid runId, TSignal signal, string dedupeKey, string? sender = null, CancellationToken cancellationToken = default)
        where TSignal : class, IAgentSignal
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(dedupeKey);
        var name = TSignal.SignalName;
        if (ReservedSignalNames.Refusal(typeof(TSignal), name) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }
        if (dedupeKey.StartsWith(Approvals.KeyPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException($"A dedupe key that starts with '{Approvals.KeyPrefix}' is reserved for approvals.", nameof(dedupeKey));
        }
        if (dedupeKey.StartsWith(ChildReports.KeyPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException($"A dedupe key that starts with '{ChildReports.KeyPrefix}' is reserved for the ends of child runs.", nameof(dedupeKey));
        }
        if (!AgentCatalog.HasCapabilities(store))
        {
            throw AgentCatalog.MissingCapability(store);
        }
        if (await CurrentSegmentAsync(runId, "signal", cancellationToken).ConfigureAwait(false) is not var (segment, seed))
        {
            return AgentSignalResult.RunEnded;
        }
        var info = catalog.Find(seed.Definition).FindSignalTypeInfo<TSignal>() ?? throw new InvalidOperationException(
            $"Agent '{seed.Definition}' of run {runId} does not list signal {typeof(TSignal).Name} in its JsonSerializerContext. " +
            $"Add [JsonSerializable(typeof({typeof(TSignal).Name}))] to the context of the agent that waits for it.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(signal, info);
        var controls = await ((IAgentControlStore)store).ReadControlsAsync(cancellationToken).ConfigureAwait(false);
        if (AgentControlRules.Decide(ControlPoint.SignalAccept, AgentRuns.Subject(seed, null, null), controls.Active).Mode == AgentControlMode.Cancel)
        {
            return AgentSignalResult.Refused;
        }
        if (catalog.CheckSignal is { } check
            && !await check(new AgentSignalRequest(runId, name, dedupeKey, sender), cancellationToken).ConfigureAwait(false))
        {
            return AgentSignalResult.Rejected;
        }
        var now = clock.GetUtcNow();
        var posted = await ((ISignalInboxStore)store).PostSignalAsync(
            new SignalPost
            {
                RunId = runId,
                WorkflowId = segment,
                SignalId = entropy.NewSignalId(),
                WaitKey = name,
                DedupeKey = dedupeKey,
                Payload = payload,
                Sender = sender,
                ExpiresAt = now + catalog.SignalRetention,
            },
            now, cancellationToken: cancellationToken).ConfigureAwait(false);
        catalog.Marks.MarkIfRoom(runId);
        return posted switch
        {
            SignalPostResult.Posted => AgentSignalResult.Posted,
            SignalPostResult.AlreadyPresent => AgentSignalResult.AlreadyPresent,
            SignalPostResult.Conflict => AgentSignalResult.Conflict,
            SignalPostResult.InboxFull => AgentSignalResult.InboxFull,
            SignalPostResult.RunEnded => AgentSignalResult.RunEnded,
            _ => throw new InvalidOperationException($"Posting a signal to agent run {runId} returned {posted}."),
        };
    }

    public ValueTask<AgentApprovalResult> ApproveAsync(Guid runId, string actionHash, string approver, CancellationToken cancellationToken = default)
        => AnswerAsync(runId, actionHash, approver, reason: null, cancellationToken);

    public ValueTask<AgentApprovalResult> RejectAsync(
        Guid runId, string actionHash, string approver, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ThrowIfTooLong(reason, nameof(reason));
        return AnswerAsync(runId, actionHash, approver, reason, cancellationToken);
    }

    private void ThrowIfTooLong(string text, string name)
    {
        if (text.Length > store.Bounds.MaxGovernanceTextLength)
        {
            throw new ArgumentException(
                $"The {name} is {text.Length} characters, more than the store's MaxGovernanceTextLength bound of {store.Bounds.MaxGovernanceTextLength}.",
                name);
        }
    }

    /// <summary>
    /// Posts an approver's answer to the run's pending approval of <paramref name="actionHash"/>, as the signal
    /// its governed slot waits for: an approval when <paramref name="reason"/> is null, else a rejection. The
    /// approver's check reads the pending effect from the output of the slot that asked. The dedupe key names
    /// the approver, so each approver answers once. The run's decisions and the approver's earlier answer are
    /// read before the post, and again after it, so an answer whose post raced the run's decision of the
    /// action is reported TooLate, and the answers up to it expire. An answer to a round that a retry of the
    /// decision opened since comes after it and stays.
    /// </summary>
    private async ValueTask<AgentApprovalResult> AnswerAsync(
        Guid runId, string actionHash, string approver, string? reason, CancellationToken cancellationToken)
    {
        if (!Approvals.IsActionHash(actionHash))
        {
            throw new ArgumentException("An action hash is 64 lower-case hex characters.", nameof(actionHash));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(approver);
        ThrowIfTooLong(approver, nameof(approver));
        if (!AgentCatalog.HasCapabilities(store))
        {
            throw AgentCatalog.MissingCapability(store);
        }
        if (await CurrentSegmentAsync(runId, "approval", cancellationToken).ConfigureAwait(false) is not var (segment, seed))
        {
            return AgentApprovalResult.RunEnded;
        }
        var inbox = (ISignalInboxStore)store;
        var key = Approvals.WaitKey(actionHash);
        var dedupeKey = Approvals.DedupeKey(actionHash, approver);
        var stage = Approvals.StageOf(await RunDecisionsAsync(runId, cancellationToken).ConfigureAwait(false), actionHash);
        var awaiting = stage is ApprovalStage.Waiting { Request.ExecutionId: { } asker }
            && await store.GetJobAsync(asker, cancellationToken).ConfigureAwait(false) is { } asking
            && await AgentSlotRunner.ReadOutputAsync(store, asking, cancellationToken).ConfigureAwait(false) is SlotOutput.AwaitingApproval output
            && output.ActionHash == actionHash
                ? output
                : null;
        var settled = Approvals.Settled(
            stage, awaiting?.Deadline, clock.GetUtcNow(), await EarlierAnswerAsync().ConfigureAwait(false), approved: reason is null, reason);
        if (settled is not null || awaiting is null)
        {
            return settled ?? AgentApprovalResult.NotPending;
        }
        var controls = await ((IAgentControlStore)store).ReadControlsAsync(cancellationToken).ConfigureAwait(false);
        if (AgentControlRules.Decide(ControlPoint.SignalAccept, AgentRuns.Subject(seed, null, null), controls.Active).Mode == AgentControlMode.Cancel)
        {
            return AgentApprovalResult.Refused;
        }
        bool? vetted = catalog.Governance.CheckApprover is { } checkApprover
            ? await checkApprover(
                new AgentApproverRequest(
                    runId, awaiting.ActionId, awaiting.Effect, actionHash, approver, seed.Principal, seed.Subject,
                    ScopeAttributes.FromSeed(seed.Attributes), awaiting.Parameters, awaiting.Required),
                cancellationToken).ConfigureAwait(false)
            : catalog.CheckSignal is { } checkSignal
                ? await checkSignal(new AgentSignalRequest(runId, key, dedupeKey, approver), cancellationToken).ConfigureAwait(false)
                : null;
        if (vetted == false)
        {
            return AgentApprovalResult.Ineligible;
        }
        var now = clock.GetUtcNow();
        var posted = await inbox.PostSignalAsync(
            new SignalPost
            {
                RunId = runId,
                WorkflowId = segment,
                SignalId = Guid.NewGuid(),
                WaitKey = key,
                DedupeKey = dedupeKey,
                Payload = Approvals.Answer(reason is null, approver, reason, approverChecked: vetted is not null),
                Sender = approver,
                ExpiresAt = now + catalog.SignalRetention,
            },
            now, cancellationToken: cancellationToken).ConfigureAwait(false);
        catalog.Marks.MarkIfRoom(runId);
        if (posted is SignalPostResult.Posted or SignalPostResult.AlreadyPresent)
        {
            var after = Approvals.StageOf(await RunDecisionsAsync(runId, cancellationToken).ConfigureAwait(false), actionHash);
            var mine = await EarlierAnswerAsync().ConfigureAwait(false);
            if (Approvals.Settled(after, awaiting.Deadline, clock.GetUtcNow(), mine, reason is null, reason) is AgentApprovalResult.TooLate)
            {
                if (after is ApprovalStage.Decided && mine is not null)
                {
                    await ExpireLateAnswerAsync(runId, key, mine.Sequence).ConfigureAwait(false);
                }
                return AgentApprovalResult.TooLate;
            }
        }
        return posted switch
        {
            SignalPostResult.Posted => AgentApprovalResult.Posted,
            SignalPostResult.AlreadyPresent => AgentApprovalResult.AlreadyPresent,
            SignalPostResult.Conflict => AgentApprovalResult.Conflict,
            SignalPostResult.InboxFull => AgentApprovalResult.InboxFull,
            SignalPostResult.RunEnded => AgentApprovalResult.RunEnded,
            _ => throw new InvalidOperationException($"Posting an approval to agent run {runId} returned {posted}."),
        };

        async ValueTask<InboxSignal?> EarlierAnswerAsync()
            => (await inbox.ListRunSignalsAsync(runId, key, cancellationToken).ConfigureAwait(false)).LastOrDefault(s => s.DedupeKey == dedupeKey);
    }

    /// <summary>
    /// Expires the run's unclaimed answers on <paramref name="key"/> through <paramref name="throughSequence"/>, the
    /// sequence of the late answer this call stored. The answer is already stored, so a failure is logged, not
    /// thrown: the expiry of the step that decided the action, or the answer's retention, removes it.
    /// </summary>
    private async ValueTask ExpireLateAnswerAsync(Guid runId, string key, long throughSequence)
    {
        try
        {
            await ((ISignalInboxStore)store).ExpireSignalsAsync(runId, key, throughSequence, clock.GetUtcNow(), cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AgentLog.LateAnswerNotExpired(logger, exception, runId);
        }
    }

    /// <summary>
    /// The segment run <paramref name="runId"/> goes on in now, with the run's seed, or null when the store holds
    /// none of its segments. Throws when the workflow is not an agent run, so it takes no <paramref name="what"/>.
    /// </summary>
    private async ValueTask<(Guid Segment, AgentSeed Seed)?> CurrentSegmentAsync(Guid runId, string what, CancellationToken cancellationToken)
    {
        var segment = await RunSegments.CurrentAsync(store, runId, cancellationToken).ConfigureAwait(false);
        if (await store.GetWorkflowAsync(segment, cancellationToken).ConfigureAwait(false) is not { } graph)
        {
            return null;
        }
        var slot = graph.Members.FirstOrDefault(m => m.WireName == AgentSlot.WireName)
                   ?? throw new InvalidOperationException($"Workflow {runId} is not an agent run, so it takes no {what}.");
        return (segment, JsonSerializer.Deserialize(AgentSlot.RawSeed(slot.Payload), AgentJson.Default.AgentSeed)!);
    }

    /// <summary>Every effect decision of run <paramref name="runId"/>, in sequence order.</summary>
    private async ValueTask<IReadOnlyList<GovernanceRecord>> RunDecisionsAsync(Guid runId, CancellationToken cancellationToken)
    {
        var audit = (IGovernanceAuditStore)store;
        var decisions = new List<GovernanceRecord>();
        var query = new GovernanceRecordQuery { RunId = runId, Kind = GovernanceRecordKind.EffectDecision, Limit = store.Bounds.MaxMonitorPageSize };
        while (true)
        {
            var page = await audit.ListGovernanceRecordsAsync(query, cancellationToken).ConfigureAwait(false);
            decisions.AddRange(page.Select(row => row.Record));
            if (page.Count < query.Limit)
            {
                return decisions;
            }
            query = query with { After = page[^1].Sequence };
        }
    }

    public async ValueTask<AgentRun> WaitAsync(Guid runId, TimeSpan? pollInterval = null, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var run = await GetRunAsync(runId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"No agent run has id {runId}.");
            if (run.Status is not (AgentRunStatus.Running or AgentRunStatus.Waiting))
            {
                return run;
            }
            await Task.Delay(pollInterval ?? TimeSpan.FromSeconds(1), clock, cancellationToken).ConfigureAwait(false);
        }
    }
}
