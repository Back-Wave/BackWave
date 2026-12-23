using BackWave.Pro.Agents;
using BackWave.Storage;
using CsCheck;

namespace BackWave.Tests.Agents;

public sealed class DelegationTests
{
    private static readonly Guid Root = Guid.Parse("0193a1b2-0000-7000-8000-0000000000a1");
    private static readonly Guid Parent = Guid.Parse("0193a1b2-0000-7000-8000-0000000000a2");
    private static readonly Guid Child = Guid.Parse("0193a1b2-0000-7000-8000-0000000000a3");
    private static readonly string[] Capabilities = ["payments", "mail", "files"];
    private static readonly string[] Definitions = ["planner", "worker"];
    private static readonly string[] Deployments = ["eu-1", "us-1"];

    private static ControlSubject Run(
        Guid runId, string definition, string[] capabilities, long startEpoch = 1, IReadOnlyList<Delegator>? chain = null, string deployment = "eu-1",
        Dictionary<string, string>? attributes = null)
        => new(runId, null, new HashSet<Guid>(), new HashSet<Guid>(), deployment, definition, attributes ?? new() { ["tenant"] = "acme" }, capabilities, startEpoch)
        {
            Chain = chain ?? [],
        };

    private static ControlSubject ChildOf(ControlSubject parent, Guid runId, string definition, string[] capabilities, long startEpoch, string deployment, string? region = null)
    {
        var attributes = new Dictionary<string, string>(parent.Attributes);
        if (region is not null)
        {
            attributes["region"] = region;
        }
        return Run(
            runId, definition, capabilities, startEpoch,
            [.. parent.Chain, new Delegator(parent.RunId, parent.Definition, parent.Deployment, [.. parent.Capabilities], parent.StartEpoch, [StartOf(parent.RunId)], [])],
            deployment, attributes);
    }

    /// <summary>The start slot from which run <paramref name="runId"/> started the run below it.</summary>
    private static Guid StartOf(Guid runId) => LineageIds.Derive(runId, "start");

    private static ControlRow Row(ControlVerb verb, AgentControlScope scope, long epoch = 1, string? capability = null) => new()
    {
        ControlId = Guid.NewGuid(),
        ScopeKind = scope.Kind,
        ScopeKey = scope.Key,
        ScopeValue = scope.Value,
        Verb = verb,
        Capability = capability,
        Actor = "alice",
        Reason = "incident",
        CreatedAt = DateTimeOffset.UnixEpoch,
        Epoch = epoch,
    };

    [Fact]
    public void AChild_GetsOnlyTheCapabilitiesItsAgentAndEveryRunAboveItDeclare()
    {
        var root = Run(Root, "planner", ["payments", "mail"]);
        var parent = ChildOf(root, Parent, "worker", ["payments", "files"], 1, "eu-1");
        var child = ChildOf(parent, Child, "worker", ["payments", "mail", "files"], 1, "eu-1");

        Assert.Equal(["mail", "payments"], Delegation.Grants(root, []).Order());
        Assert.Equal(["payments"], Delegation.Grants(parent, []));
        Assert.Equal(["payments"], Delegation.Grants(child, []));
    }

    [Fact]
    public void AControlOnARunAbove_TakesTheCapabilityFromEveryRunBelowIt()
    {
        var root = Run(Root, "planner", ["payments", "mail"]);
        var parent = ChildOf(root, Parent, "worker", ["payments", "mail"], 2, "eu-1");
        var child = ChildOf(parent, Child, "worker", ["payments", "mail"], 3, "eu-1");

        ControlRow[] revokeAtTheRoot = [Row(ControlVerb.Revoke, AgentControlScope.Run(Root), capability: "payments")];
        Assert.Equal(["mail"], Delegation.Grants(parent, revokeAtTheRoot));
        Assert.Equal(["mail"], Delegation.Grants(child, revokeAtTheRoot));
        Assert.Equal(["mail", "payments"], Delegation.Grants(ChildOf(Run(Guid.NewGuid(), "planner", ["payments", "mail"]), Child, "worker", ["payments", "mail"], 1, "eu-1"), revokeAtTheRoot).Order());

        ControlRow[] revokeTheRootsAgent = [Row(ControlVerb.Revoke, AgentControlScope.Definition("planner"))];
        Assert.Empty(Delegation.Grants(child, revokeTheRootsAgent));
        Assert.Empty(Delegation.Grants(child, [Row(ControlVerb.Cancel, AgentControlScope.Run(Root))]));
        Assert.Empty(Delegation.Grants(child, [Row(ControlVerb.Quarantine, AgentControlScope.Run(Parent))]));
        Assert.Equal(["mail", "payments"], Delegation.Grants(child, [Row(ControlVerb.Drain, AgentControlScope.Run(Root))]).Order());
    }

    [Fact]
    public void AControlOnARunAbove_ReachesAChildAtItsNodeStart_ButADrainDoesNot()
    {
        var root = Run(Root, "planner", ["payments"]);
        var child = ChildOf(ChildOf(root, Parent, "worker", [], 1, "eu-1"), Child, "worker", [], 1, "eu-1") with { Execution = Guid.NewGuid() };

        foreach (var (verb, mode) in new[]
                 {
                     (ControlVerb.Cancel, AgentControlMode.Cancel), (ControlVerb.Quarantine, AgentControlMode.Quarantine),
                     (ControlVerb.Disable, AgentControlMode.Disable), (ControlVerb.Drain, AgentControlMode.Proceed),
                 })
        {
            Assert.Equal(mode, AgentControlRules.Decide(ControlPoint.NodeStart, child, [Row(verb, AgentControlScope.Run(Root))]).Mode);
            Assert.Equal(mode, AgentControlRules.Decide(ControlPoint.ChildStart, child, [Row(verb, AgentControlScope.Run(Root))]).Mode);
        }
        Assert.Equal(AgentControlMode.Proceed, AgentControlRules.Decide(ControlPoint.NodeStart, child, [Row(ControlVerb.Cancel, AgentControlScope.Execution(Root))]).Mode);
        Assert.Equal(
            (HoldReason.Paused, Root),
            AgentControlRules.HoldOf(ControlPoint.NodeStart, child, [Row(ControlVerb.Disable, AgentControlScope.Run(Root)) with { ControlId = Root }]));
    }

    [Fact]
    public void AnExecutionControlOnTheSlotThatStartedTheChild_OrOnASlotThatStartsOrWaitsOnIt_ReachesTheChild()
    {
        var root = Run(Root, "planner", ["payments"]);
        var child = ChildOf(ChildOf(root, Parent, "worker", ["payments"], 1, "eu-1"), Child, "worker", ["payments"], 1, "eu-1") with { Execution = Guid.NewGuid() };
        Func<ControlVerb, ControlRow>[] reaching =
        [
            verb => Row(verb, AgentControlScope.Execution(StartOf(Root))), verb => Waiting(verb, Parent),
            verb => Row(verb, AgentControlScope.Execution(StartOf(Parent))), verb => Waiting(verb, Child),
        ];

        foreach (var row in reaching)
        {
            foreach (var (verb, mode) in new[]
                     {
                         (ControlVerb.Cancel, AgentControlMode.Cancel), (ControlVerb.Quarantine, AgentControlMode.Quarantine),
                         (ControlVerb.Disable, AgentControlMode.Disable), (ControlVerb.Drain, AgentControlMode.Proceed),
                     })
            {
                Assert.Equal(mode, AgentControlRules.Decide(ControlPoint.NodeStart, child, [row(verb)]).Mode);
                Assert.Equal(mode, AgentControlRules.Decide(ControlPoint.ChildStart, child, [row(verb)]).Mode);
            }
            Assert.Empty(Delegation.Grants(child, [row(ControlVerb.Revoke)]));
        }
        foreach (var below in new Guid?[] { null, Root, Guid.NewGuid() })
        {
            Assert.Equal(["payments"], Delegation.Grants(child, [Waiting(ControlVerb.Revoke, below)]));
        }
        Assert.Equal(
            ["payments"], Delegation.Grants(child, [Row(ControlVerb.Revoke, AgentControlScope.Execution(LineageIds.Derive(StartOf(Root), LineageIds.Next)))]));

        static ControlRow Waiting(ControlVerb verb, Guid? below) => Row(verb, AgentControlScope.Execution(Guid.NewGuid())) with { ChildRunId = below };
    }

    [Fact]
    public void AChildsGrants_NeverExceedItsParents()
        => Cases.Sample(c =>
        {
            var parentGrants = Delegation.Grants(c.Parent, c.Rows);
            var childGrants = Delegation.Grants(c.Child, c.Rows);
            Assert.Subset(parentGrants.ToHashSet(), childGrants.ToHashSet());
        }, iter: 5_000);

    private static readonly Gen<string[]> CapabilityGen = Gen.OneOfConst(Capabilities).Array[0, 3].Select(c => c.Distinct().ToArray());

    private static readonly Gen<ControlSubject> RootGen =
        from definition in Gen.OneOfConst(Definitions)
        from deployment in Gen.OneOfConst(Deployments)
        from capabilities in CapabilityGen
        from epoch in Gen.Long[1, 10]
        select Run(Root, definition, capabilities, epoch, deployment: deployment);

    private static readonly Gen<(ControlSubject Parent, ControlSubject Child)> FamilyGen =
        from root in RootGen
        from depth in Gen.Int[0, 2]
        from parentDefinition in Gen.OneOfConst(Definitions)
        from parentCapabilities in CapabilityGen
        from childDefinition in Gen.OneOfConst(Definitions)
        from childCapabilities in CapabilityGen
        from deployment in Gen.OneOfConst(Deployments)
        from epochStep in Gen.Long[0, 5]
        from region in Gen.OneOfConst<string?>(null, "eu")
        let parent = depth == 0 ? root : ChildOf(root, Parent, parentDefinition, parentCapabilities, root.StartEpoch + epochStep, deployment)
        select (parent, ChildOf(parent, Child, childDefinition, childCapabilities, parent.StartEpoch + epochStep, deployment, region));

    private static readonly Gen<ControlRow> RowGen =
        from scope in Gen.OneOfConst(
            AgentControlScope.Run(Root), AgentControlScope.Run(Parent), AgentControlScope.Run(Child), AgentControlScope.Execution(Child),
            AgentControlScope.Execution(StartOf(Root)), AgentControlScope.Execution(LineageIds.Derive(StartOf(Parent), LineageIds.Next)),
            AgentControlScope.Definition("planner"), AgentControlScope.Definition("worker"), AgentControlScope.Deployment("eu-1"),
            AgentControlScope.Deployment("us-1"), AgentControlScope.Capability("payments"), AgentControlScope.Capability("mail"),
            AgentControlScope.Global, AgentControlScope.Attribute("tenant", "acme"), AgentControlScope.Attribute("region", "eu"))
        from verb in Gen.Enum<ControlVerb>()
        from capability in Gen.OneOfConst<string?>(null, "payments", "mail", "files")
        from epoch in Gen.Long[1, 20]
        select Row(verb, scope, epoch, verb == ControlVerb.Revoke && scope.Key != "capability" ? capability : null);

    private static readonly Gen<(ControlSubject Parent, ControlSubject Child, ControlRow[] Rows)> Cases =
        from family in FamilyGen
        from rows in RowGen.Array[0, 6]
        select (family.Parent, family.Child, rows);
}
