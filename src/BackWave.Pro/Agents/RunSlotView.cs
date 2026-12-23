using System.Collections;
using System.Diagnostics.CodeAnalysis;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

internal abstract class RunSlotView(Dictionary<Guid, RunSlot> read) : IReadOnlyDictionary<Guid, RunSlot>
{
    private readonly HashSet<Guid> _touched = [];

    protected Dictionary<Guid, RunSlot> Read { get; } = read;

    public IEnumerable<RunSlot> Touched => _touched.Select(id => Read[id]);

    public abstract IReadOnlyCollection<Guid> Missed { get; }

    public abstract bool NeedsAFullRead(RunProjection projection);

    public abstract bool LookedUpAnAbsentSlot { get; }

    public virtual void BeginWalk() => _touched.Clear();

    protected abstract void LookedUpUnread(Guid key);

    protected abstract Exception NoSlot(Guid key);

    public RunSlot this[Guid key] => TryGetValue(key, out var slot) ? slot : throw NoSlot(key);

    public bool TryGetValue(Guid key, [MaybeNullWhen(false)] out RunSlot value)
    {
        if (Read.TryGetValue(key, out value))
        {
            _touched.Add(key);
            return true;
        }
        LookedUpUnread(key);
        return false;
    }

    public bool ContainsKey(Guid key) => TryGetValue(key, out _);

    public IEnumerable<Guid> Keys => Read.Keys;

    public IEnumerable<RunSlot> Values => Read.Values;

    public int Count => Read.Count;

    public IEnumerator<KeyValuePair<Guid, RunSlot>> GetEnumerator() => Read.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class WholeRunSlots(IReadOnlyDictionary<Guid, RunSlot> slots) : RunSlotView(new Dictionary<Guid, RunSlot>(slots))
{
    public override IReadOnlyCollection<Guid> Missed => [];

    public override bool NeedsAFullRead(RunProjection projection) => false;

    public override bool LookedUpAnAbsentSlot => false;

    protected override void LookedUpUnread(Guid key)
    {
    }

    protected override Exception NoSlot(Guid key) => new KeyNotFoundException($"The run has no slot {key}.");
}

internal sealed class SlotsReadById() : RunSlotView([])
{
    private readonly HashSet<Guid> _absent = [];
    private readonly HashSet<Guid> _missed = [];
    private readonly HashSet<Guid> _lookedUpAbsent = [];

    public override IReadOnlyCollection<Guid> Missed => _missed;

    public bool Knows(Guid id) => Read.ContainsKey(id) || _absent.Contains(id);

    public RunSlot? Find(Guid id) => Read.GetValueOrDefault(id);

    public void Add(RunSlot slot) => Read[slot.Job.JobId] = slot;

    public void Absent(Guid id) => _absent.Add(id);

    public override bool NeedsAFullRead(RunProjection projection) => projection.EndsBeforeAPurgedSegment || FoundAPurgedParent;

    public override bool LookedUpAnAbsentSlot => _lookedUpAbsent.Count > 0;

    private bool FoundAPurgedParent => Touched.Any(slot => slot.Payload.Parent is { } parent && _lookedUpAbsent.Contains(parent));

    public override void BeginWalk()
    {
        base.BeginWalk();
        _missed.Clear();
        _lookedUpAbsent.Clear();
    }

    protected override void LookedUpUnread(Guid key)
    {
        if (_absent.Contains(key))
        {
            _lookedUpAbsent.Add(key);
        }
        else
        {
            _missed.Add(key);
        }
    }

    protected override Exception NoSlot(Guid key)
        => _absent.Contains(key) ? new KeyNotFoundException($"The run has no slot {key}.") : new NotReadYet(key);

    private sealed class NotReadYet(Guid slotId) : Exception($"Slot {slotId} has not been read yet.");
}
