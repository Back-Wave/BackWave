using System.Reflection;
using BackWave.Agents.Simulation.Harness;
using BackWave.Storage;
using BackWave.Storage.InMemory;

namespace BackWave.Agents.Simulation;

public sealed class StoreWrapperTests
{
    [Theory]
    [InlineData(typeof(FaultingAgentStore))]
    [InlineData(typeof(SabotageStore))]
    public void AWrapper_DeclaresEveryMemberOfEveryCapabilityOfTheInMemoryStore(Type wrapper)
        => Assert.Empty(Unwrapped(wrapper, typeof(InMemoryJobStore), typeof(IJobStore).Assembly));

    [Fact]
    public void TheCheck_NamesAMissingCapability_AndADefaultMemberLeftToItsInterface()
        => Assert.Equal(
            ["IFixtureCapability is not implemented", "IFixtureStore.get_Described falls to the interface default"],
            Unwrapped(typeof(PartialWrapper), typeof(FixtureStore), typeof(IFixtureStore).Assembly));

    [Fact]
    public void EveryMethodOfEveryCapability_GoesThroughCall_OnceForEachOverloadOfItsName()
        => Assert.Empty(Unforwarded(new CountingStore()));

    [Fact]
    public void TheCheck_NamesAMethodThatForwardsPastCall()
        => Assert.Equal([nameof(IJobStore.GetJobAsync)], Unforwarded(new BypassingStore()));

    [Fact]
    public void EveryFaultPoint_NamesAMethodOfTheStore()
        => Assert.Empty(FaultingAgentStore.Points.Keys.Except(Capabilities().SelectMany(c => c.GetMethods()).Select(m => m.Name)));

    private static IEnumerable<Type> Capabilities()
        => typeof(ForwardingStore<InMemoryJobStore>).GetInterfaces().Where(i => i.Assembly == typeof(IJobStore).Assembly);

    /// <summary>
    /// Calls every method of every capability through its interface, and names each method whose calls did not
    /// all pass through <see cref="ForwardingStore{TInner}"/>'s <c>Call</c>, which applies the faults and traces.
    /// </summary>
    private static List<string> Unforwarded(CountingStore store)
    {
        var expected = new Dictionary<string, int>();
        foreach (var method in Capabilities().SelectMany(c => c.GetMethods()).Where(m => !m.IsSpecialName && !m.IsStatic))
        {
            expected[method.Name] = expected.GetValueOrDefault(method.Name) + 1;
            method.Invoke(store, [.. method.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)]);
        }
        return [.. expected.Where(pair => store.Calls.GetValueOrDefault(pair.Key) != pair.Value).Select(pair => pair.Key).Order(StringComparer.Ordinal)];
    }

    private class CountingStore() : ForwardingStore<InMemoryJobStore>(new InMemoryJobStore())
    {
        public Dictionary<string, int> Calls { get; } = [];

        protected override ValueTask<T> Call<T>(string method, object?[] arguments, Func<ValueTask<T>> inner)
        {
            Calls[method] = Calls.GetValueOrDefault(method) + 1;
            return ValueTask.FromResult(default(T)!);
        }

        protected override ValueTask Call(string method, object?[] arguments, Func<ValueTask> inner)
        {
            Calls[method] = Calls.GetValueOrDefault(method) + 1;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BypassingStore : CountingStore
    {
        public override ValueTask<JobRecord?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default) => Inner.GetJobAsync(jobId, cancellationToken);
    }

    /// <summary>
    /// Each capability of <paramref name="reference"/> from <paramref name="assembly"/> that
    /// <paramref name="wrapper"/> does not implement, and each member it leaves to an interface default, which a
    /// call through the interface would take without passing the wrapper.
    /// </summary>
    private static List<string> Unwrapped(Type wrapper, Type reference, Assembly assembly)
    {
        var gaps = new List<string>();
        foreach (var capability in reference.GetInterfaces().Where(i => i.Assembly == assembly).OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            if (!capability.IsAssignableFrom(wrapper))
            {
                gaps.Add($"{capability.Name} is not implemented");
                continue;
            }
            var map = wrapper.GetInterfaceMap(capability);
            gaps.AddRange(map.TargetMethods
                .Where(target => target.DeclaringType!.IsInterface)
                .Select(target => $"{capability.Name}.{target.Name} falls to the interface default")
                .Order(StringComparer.Ordinal));
        }
        return gaps;
    }

    internal interface IFixtureStore
    {
        ValueTask<int> CountAsync();

        string Described => "default";
    }

    internal interface IFixtureCapability
    {
        void Mark();
    }

    private sealed class FixtureStore : IFixtureStore, IFixtureCapability
    {
        public ValueTask<int> CountAsync() => ValueTask.FromResult(1);

        public string Described => "store";

        public void Mark()
        {
        }
    }

    private sealed class PartialWrapper(FixtureStore inner) : IFixtureStore
    {
        public ValueTask<int> CountAsync() => inner.CountAsync();
    }
}
