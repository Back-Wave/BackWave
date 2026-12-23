using BackWave.Agents.Simulation.Plan;

namespace BackWave.Agents.Simulation.Harness;

internal enum ProcessStatus
{
    Alive,
    Zombie,
    Dead,
}

/// <summary>
/// One process of the simulated deployment: a node's current incarnation, the client, or the operator. A
/// restarted node is a new process. A paused (zombie) process keeps the releases due to it until it resumes; a
/// dead one never gets them.
/// </summary>
internal sealed class SimProcess(string name, int? node)
{
    public string Name { get; } = name;

    public int? Node { get; } = node;

    public ProcessStatus Status { get; set; } = ProcessStatus.Alive;

    public List<Action> Deferred { get; } = [];
}

/// <summary>
/// One handler execution: an attempt of a job on a process. A handler that is not done must be parked on
/// exactly one <see cref="Waiter"/> the harness owns after every step.
/// </summary>
internal sealed class HandlerRecord(SimProcess process, Guid jobId, int attempt, string label, string? path, CancellationToken cancellation)
{
    private static readonly AsyncLocal<HandlerRecord?> Running = new();

    /// <summary>The handler whose code is running, or null outside a handler: the pump, the client, or the operator.</summary>
    public static HandlerRecord? Current
    {
        get => Running.Value;
        set => Running.Value = value;
    }

    public SimProcess Process { get; } = process;

    public Guid JobId { get; } = jobId;

    public int Attempt { get; } = attempt;

    /// <summary>The lineage path of an agent slot, or the wire name and id of another job.</summary>
    public string Label { get; } = label;

    /// <summary>The lineage path, only for an agent slot: the key of its faults.</summary>
    public string? Path { get; } = path;

    /// <summary>True once the pump cancelled the handler. A cancelled handler takes no crash, and the pump waits for it to end.</summary>
    public bool Cancelled => cancellation.IsCancellationRequested;

    public int Calls { get; set; }

    /// <summary>What the attempt is doing, for the crash odds and the coverage tally. A hold for a control changes it.</summary>
    public SlotKind Kind { get; set; }

    /// <summary>True once the handler has its parent's output, or is a root slot past its start: it reads the controls next.</summary>
    public bool PastParentRead { get; set; }

    /// <summary>
    /// True once the handler parked on its halted process after <see cref="PastParentRead"/>, so time passed
    /// between its read of the controls and what it did next.
    /// </summary>
    public bool PausedAfterParentRead { get; set; }

    /// <summary>The pages a control sweep has asked for.</summary>
    public int Pages { get; set; }

    /// <summary>The run segments a cancel sweep has marked cancelled.</summary>
    public int Marks { get; set; }

    public Waiter? ParkedOn { get; set; }

    public bool Done { get; set; }

    public override string ToString() => $"{Label} attempt {Attempt} on {Process.Name}";
}

/// <summary>
/// A wait the harness owns: a scripted call, or a halted process. Its continuations run inline on the harness's
/// step when the harness completes it, so a handler only ever moves inside a step.
/// </summary>
internal sealed class Waiter(HandlerRecord handler, string what)
{
    public HandlerRecord Handler { get; } = handler;

    public string What { get; } = what;

    public TaskCompletionSource<int> Completion { get; } = new();

    public CancellationTokenRegistration Cancellation { get; set; }
}

/// <summary>Thrown from a store call the pump makes on a process that is dead or paused. The harness catches it around the pump.</summary>
internal sealed class ProcessHaltedException(string process) : Exception($"Process {process} is halted.");

/// <summary>Thrown into a handler where the Fault Map fails its attempt. The pump reports the attempt failed, and its retry policy retries it.</summary>
internal sealed class SimulatedStoreFailureException(string key) : Exception($"The store connection dropped at {key}.");
