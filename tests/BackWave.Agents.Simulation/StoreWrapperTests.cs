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
