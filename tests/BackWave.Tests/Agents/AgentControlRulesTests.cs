using BackWave.Pro.Agents;
using BackWave.Storage;
using CsCheck;

namespace BackWave.Tests.Agents;

public sealed class AgentControlRulesTests
{
    private static readonly Guid Run = Guid.Parse("0193a1b2-0000-7000-8000-00000000000a");
    private static readonly Guid Execution = Guid.Parse("0193a1b2-0000-7000-8000-00000000000b");
    private static readonly Guid Parent = Guid.Parse("0193a1b2-0000-7000-8000-00000000000c");

    /// <summary>
    /// A run that every scope of the table matches: its run, the execution its deciding slot continues from,
    /// its deployment, definition, capability, and attribute.
    /// </summary>
    private static readonly ControlSubject Subject = new(
        Run, Execution, new HashSet<Guid> { Execution, Parent }, new HashSet<Guid>(), "eu-1", "research", new Dictionary<string, string> { ["tenant"] = "acme" }, ["payments"], StartEpoch: 10);

    private static readonly (string Name, AgentControlScope Scope)[] Scopes =
    [
        ("execution", AgentControlScope.Execution(Parent)),
        ("run", AgentControlScope.Run(Run)),
        ("deployment", AgentControlScope.Deployment("eu-1")),
        ("definition", AgentControlScope.Definition("research")),
        ("capability", AgentControlScope.Capability("payments")),
        ("global", AgentControlScope.Global),
        ("tenant=acme", AgentControlScope.Attribute("tenant", "acme")),
    ];

    private static readonly ControlPoint[] Points = [ControlPoint.RunStart, ControlPoint.ChildStart, ControlPoint.NodeStart, ControlPoint.Dispatch];

    /// <summary>
    /// The PRD control table, one row per scope and verb, one column per enforcement point. A cell is the
    /// mode, then any capability the run loses. A revoke below the capability level names "payments".
    /// </summary>
    private const string Golden = """
        scope        verb        RunStart          ChildStart        NodeStart         Dispatch
        execution    Cancel      Cancel            Cancel            Cancel            Cancel
        execution    Quarantine  Quarantine        Quarantine        Quarantine        Quarantine
        execution    Disable     Disable           Disable           Disable           Disable
        execution    Drain       Drain             Proceed           Drain             Proceed
        execution    Revoke      Proceed-payments  Proceed-payments  Proceed-payments  Proceed-payments
        run          Cancel      Cancel            Cancel            Cancel            Cancel
        run          Quarantine  Quarantine        Quarantine        Quarantine        Quarantine
        run          Disable     Disable           Disable           Disable           Disable
        run          Drain       Drain             Proceed           Drain             Proceed
        run          Revoke      Proceed-payments  Proceed-payments  Proceed-payments  Proceed-payments
        deployment   Cancel      Cancel            Cancel            Cancel            Cancel
        deployment   Quarantine  Quarantine        Quarantine        Quarantine        Quarantine
        deployment   Disable     Disable           Disable           Disable           Disable
        deployment   Drain       Drain             Proceed           Proceed           Proceed
        deployment   Revoke      Proceed-payments  Proceed-payments  Proceed-payments  Proceed-payments
        definition   Cancel      Cancel            Cancel            Cancel            Cancel
        definition   Quarantine  Quarantine        Quarantine        Quarantine        Quarantine
        definition   Disable     Disable           Disable           Disable           Disable
        definition   Drain       Drain             Proceed           Proceed           Proceed
        definition   Revoke      Proceed-payments  Proceed-payments  Proceed-payments  Proceed-payments
        capability   Cancel      Cancel            Cancel            Cancel            Cancel
        capability   Quarantine  Proceed-payments  Proceed-payments  Proceed-payments  Proceed-payments
        capability   Disable     Proceed-payments  Proceed-payments  Proceed-payments  Proceed-payments
        capability   Drain       Proceed-payments  Proceed-payments  Proceed-payments  Proceed-payments
        capability   Revoke      Proceed-payments  Proceed-payments  Proceed-payments  Proceed-payments
        global       Cancel      Cancel            Cancel            Cancel            Cancel
        global       Quarantine  Quarantine        Quarantine        Quarantine        Quarantine
        global       Disable     Disable           Disable           Disable           Disable
        global       Drain       Drain             Proceed           Proceed           Proceed
        global       Revoke      Proceed-payments  Proceed-payments  Proceed-payments  Proceed-payments
        tenant=acme  Cancel      Cancel            Cancel            Cancel            Cancel
        tenant=acme  Quarantine  Quarantine        Quarantine        Quarantine        Quarantine
        tenant=acme  Disable     Disable           Disable           Disable           Disable
        tenant=acme  Drain       Drain             Proceed           Proceed           Proceed
        tenant=acme  Revoke      Proceed-payments  Proceed-payments  Proceed-payments  Proceed-payments
        """;

    [Fact]
    public void EveryScopeVerbAndPoint_MatchesTheControlTable()
    {
        var lines = new List<string> { Line("scope", "verb", [.. Points.Select(p => p.ToString())]) };
        foreach (var (name, scope) in Scopes)
        {
            foreach (var verb in Enum.GetValues<ControlVerb>())
            {
                var row = Row(verb, scope, epoch: 5, capability: verb == ControlVerb.Revoke && name != "capability" ? "payments" : null);
                lines.Add(Line(name, verb.ToString(), [.. Points.Select(point => Cell(AgentControlRules.Decide(point, Subject, [row])))]));
            }
        }

        Assert.Equal(Golden.ReplaceLineEndings("\n"), string.Join("\n", lines));
    }

    [Fact]
    public void AnExecutionDrain_LetsThatExecutionRun_AndEndsTheRunAtTheSlotAfterIt()
    {
        var onItself = Row(ControlVerb.Drain, AgentControlScope.Execution(Execution));

        Assert.Equal(AgentControlMode.Proceed, AgentControlRules.Decide(ControlPoint.NodeStart, Subject, [onItself]).Mode);
        Assert.Equal(AgentControlMode.Drain, AgentControlRules.Decide(ControlPoint.NodeStart, Subject with { Execution = Guid.NewGuid(), Executions = new HashSet<Guid> { Execution } }, [onItself]).Mode);
        Assert.Equal(AgentControlMode.Cancel, AgentControlRules.Decide(ControlPoint.NodeStart, Subject, [Row(ControlVerb.Cancel, AgentControlScope.Execution(Execution))]).Mode);
    }

    [Fact]
    public void AnExecutionDrainOfAFanOutBranch_AppliesToEachSlotThatDoesTheJoinsWork_AndNotToTheSlotAfterTheJoin()
    {
        var node = Guid.NewGuid();
        var fork = LineageIds.Derive(node, LineageIds.Next);
        var (web, docs, join) = (LineageIds.Branch(fork, "web"), LineageIds.Branch(fork, "docs"), LineageIds.Derive(fork, LineageIds.Join));
        var (webResumer, joinSuccessor, joinRerun) = (LineageIds.Derive(web, LineageIds.Next), LineageIds.Derive(join, LineageIds.Next), LineageIds.Rerun(join));
        var branch = Lineage([web, fork, node], [(web, new AgentSlot(fork, "web"))]);
        var resumedBranch = Lineage([webResumer, web, fork, node], [(webResumer, new AgentSlot(web, "web")), (web, new AgentSlot(fork, "web"))]);
        var joinSlot = Lineage([join, fork, node], [(join, new AgentSlot(fork))]);
        var resumedJoin = Lineage([joinSuccessor, join, fork, node], [(joinSuccessor, new AgentSlot(join)), (join, new AgentSlot(fork))]);
        var rerunJoin = Lineage([joinRerun, join, fork, node], [(joinRerun, new AgentSlot(fork, Reruns: [join]))], reran: [join]);
        var afterJoin = Lineage([joinSuccessor, join, fork, node], [(joinSuccessor, new AgentSlot(join))]);
        var sibling = Lineage([docs, fork, node], [(docs, new AgentSlot(fork, "docs"))]);

        foreach (var named in new[] { branch, resumedBranch })
        {
            Assert.All(new[] { joinSlot, resumedJoin, rerunJoin }, slot => Assert.True(AgentControlRules.DrainsAtJoin(named, slot)));
            Assert.All(new[] { afterJoin, sibling }, slot => Assert.False(AgentControlRules.DrainsAtJoin(named, slot)));
        }
        var atJoin = Subject with { Execution = join, Executions = joinSlot.Executions, Branches = new HashSet<Guid> { web } };
        Assert.Equal(AgentControlMode.Drain, AgentControlRules.Decide(ControlPoint.NodeStart, atJoin, [Row(ControlVerb.Drain, AgentControlScope.Execution(web))]).Mode);
        Assert.Equal(AgentControlMode.Proceed, AgentControlRules.Decide(ControlPoint.NodeStart, atJoin, [Row(ControlVerb.Cancel, AgentControlScope.Execution(web))]).Mode);

        static SlotLineage Lineage(Guid[] executions, (Guid, AgentSlot)[] resumes, Guid[]? reran = null)
            => new(executions.ToHashSet(), new HashSet<Guid>(), resumes, (reran ?? []).ToHashSet());
    }

    [Fact]
    public void ACapabilityDrain_TakesTheCapabilityOnlyFromRunsStartedAtOrAfterIt()
    {
        var drain = Row(ControlVerb.Drain, AgentControlScope.Capability("payments"), epoch: 5);

        Assert.Equal(["payments"], AgentControlRules.Decide(ControlPoint.NodeStart, Subject with { StartEpoch = 5 }, [drain]).Revoked);
        Assert.Empty(AgentControlRules.Decide(ControlPoint.NodeStart, Subject with { StartEpoch = 4 }, [drain]).Revoked);
    }

    [Fact]
    public void AScopeMatchesOnlyItsOwnValue_AndALevelNeverMatchesAnAttributeOfTheSameName()
    {
        AgentControlScope[] others =
        [
            AgentControlScope.Execution(Guid.NewGuid()),
            AgentControlScope.Run(Guid.NewGuid()),
            AgentControlScope.Deployment("us-1"),
            AgentControlScope.Definition("other"),
            AgentControlScope.Capability("mail"),
            AgentControlScope.Attribute("tenant", "globex"),
            AgentControlScope.Attribute("deployment", "eu-1"),
            AgentControlScope.Attribute("run", Run.ToString("D")),
        ];
        var subject = Subject with { Attributes = new Dictionary<string, string> { ["tenant"] = "acme", ["run"] = "x" } };

        foreach (var scope in others)
        {
            Assert.Equal(AgentControlDecision.Proceed, AgentControlRules.Decide(ControlPoint.NodeStart, subject, [Row(ControlVerb.Cancel, scope)]));
        }
    }

    [Fact]
    public void ARevokeWithNoCapability_TakesEveryCapability_AndTheReasonsNameEachControl()
    {
        var revoke = Row(ControlVerb.Revoke, AgentControlScope.Run(Run));
        var drain = Row(ControlVerb.Drain, AgentControlScope.Run(Run)) with { Actor = "bob", Reason = "rollout" };

        var decision = AgentControlRules.Decide(ControlPoint.NodeStart, Subject, [drain, revoke]);

        Assert.Equal(AgentControlMode.Drain, decision.Mode);
        Assert.Equal(["*"], decision.Revoked);
        Assert.Equal(2, decision.Reasons.Count);
        Assert.Contains(decision.Reasons, r => r.Contains("bob: rollout") && r.Contains(drain.ControlId.ToString("D")));
        Assert.Equal(decision.Reasons.Order(StringComparer.Ordinal), decision.Reasons);
    }

    [Fact]
    public void AHold_IsSetByTheOldestControlOfTheMode_AndOnlyADisableOrAQuarantineHolds()
    {
        var older = Row(ControlVerb.Disable, AgentControlScope.Attribute("tenant", "acme"), epoch: 3);
        var newer = Row(ControlVerb.Disable, AgentControlScope.Global, epoch: 7);
        var quarantine = Row(ControlVerb.Quarantine, AgentControlScope.Run(Run), epoch: 9);

        Assert.Equal((HoldReason.Paused, older.ControlId), AgentControlRules.HoldOf(ControlPoint.NodeStart, Subject, [newer, older]));
        Assert.Equal((HoldReason.Quarantined, quarantine.ControlId), AgentControlRules.HoldOf(ControlPoint.NodeStart, Subject, [older, quarantine, newer]));
        foreach (var verb in new[] { ControlVerb.Cancel, ControlVerb.Drain, ControlVerb.Revoke })
        {
            Assert.Null(AgentControlRules.HoldOf(ControlPoint.NodeStart, Subject, [Row(verb, AgentControlScope.Run(Run))]));
        }
        Assert.Null(AgentControlRules.HoldOf(ControlPoint.NodeStart, Subject, [Row(ControlVerb.Disable, AgentControlScope.Capability("payments"))]));
        Assert.Null(AgentControlRules.HoldOf(ControlPoint.NodeStart, Subject, [older, Row(ControlVerb.Cancel, AgentControlScope.Global)]));
    }

    [Fact]
    public void AnExecutionControl_AppliesToASlotExactlyWhenTheSlotStandsForTheExecution()
    {
        var standing = Subject with { Execution = Guid.NewGuid(), Executions = new HashSet<Guid> { Guid.NewGuid(), Execution } };
        var unrelated = standing with { Executions = new HashSet<Guid> { Guid.NewGuid() } };

        foreach (var (verb, mode) in new[]
                 {
                     (ControlVerb.Cancel, AgentControlMode.Cancel), (ControlVerb.Quarantine, AgentControlMode.Quarantine),
                     (ControlVerb.Disable, AgentControlMode.Disable), (ControlVerb.Drain, AgentControlMode.Drain),
                 })
        {
            Assert.Equal(mode, AgentControlRules.Decide(ControlPoint.NodeStart, standing, [Row(verb, AgentControlScope.Execution(Execution))]).Mode);
            Assert.Equal(AgentControlMode.Proceed, AgentControlRules.Decide(ControlPoint.NodeStart, unrelated, [Row(verb, AgentControlScope.Execution(Execution))]).Mode);
        }
        var revoke = Row(ControlVerb.Revoke, AgentControlScope.Execution(Execution), capability: "payments");
        Assert.Equal(["payments"], AgentControlRules.Decide(ControlPoint.Dispatch, standing, [revoke]).Revoked);
        Assert.Empty(AgentControlRules.Decide(ControlPoint.Dispatch, unrelated, [revoke]).Revoked);
    }

    [Fact]
    public void AddingARow_NeverRelaxes()
        => Cases.Sample(c =>
        {
            var before = AgentControlRules.Decide(c.Point, Subject, c.Rows);
            var after = AgentControlRules.Decide(c.Point, Subject, [.. c.Rows, c.Extra]);
            Assert.True(after.Mode >= before.Mode);
            Assert.Superset(before.Revoked.ToHashSet(), after.Revoked.ToHashSet());
        }, iter: 2_000);

    [Fact]
    public void TheOrderAndRepeatsOfTheRows_ChangeNothing()
        => Cases.Sample(c =>
        {
            var decision = AgentControlRules.Decide(c.Point, Subject, c.Rows);
            var shuffled = AgentControlRules.Decide(c.Point, Subject, [.. c.Rows.Concat(c.Rows).OrderBy(r => r.ControlId)]);
            Assert.Equal(Shape(decision), Shape(shuffled));
        }, iter: 2_000);

    [Fact]
    public void LiftingARow_OnlyRelaxes()
        => Cases.Sample(c =>
        {
            var before = AgentControlRules.Decide(c.Point, Subject, [.. c.Rows, c.Extra]);
            var lifted = AgentControlRules.Decide(c.Point, Subject, c.Rows);
            Assert.True(lifted.Mode <= before.Mode);
            Assert.Subset(before.Revoked.ToHashSet(), lifted.Revoked.ToHashSet());
        }, iter: 2_000);

    [Fact]
    public void ARevoke_NeverChangesTheMode()
        => Cases.Sample(c =>
        {
            var revoke = c.Extra with { Verb = ControlVerb.Revoke };
            Assert.Equal(
                AgentControlRules.Decide(c.Point, Subject, c.Rows).Mode,
                AgentControlRules.Decide(c.Point, Subject, [.. c.Rows, revoke]).Mode);
        }, iter: 2_000);

    private static readonly Gen<ControlRow> RowGen =
        from scope in Gen.OneOfConst(
            [.. Scopes.Select(s => s.Scope),
             AgentControlScope.Run(Guid.Empty), AgentControlScope.Deployment("us-1"), AgentControlScope.Capability("mail"),
             AgentControlScope.Attribute("tenant", "globex")])
        from verb in Gen.Enum<ControlVerb>()
        from capability in Gen.OneOfConst<string?>(null, "payments", "mail")
        from epoch in Gen.Long[1, 20]
        select Row(verb, scope, epoch, verb == ControlVerb.Revoke && scope.Key != "capability" ? capability : null);

    private static readonly Gen<(ControlPoint Point, ControlRow[] Rows, ControlRow Extra)> Cases =
        from point in Gen.OneOfConst(Points)
        from rows in RowGen.Array[0, 6]
        from extra in RowGen
        select (point, rows, extra);

    private static (AgentControlMode, string, string) Shape(AgentControlDecision decision)
        => (decision.Mode, string.Join(",", decision.Revoked), string.Join("\n", decision.Reasons));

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

    private static string Cell(AgentControlDecision decision)
        => decision.Revoked.Count == 0 ? decision.Mode.ToString() : $"{decision.Mode}-{string.Join("+", decision.Revoked)}";

    private static string Line(string scope, string verb, string[] cells)
        => $"{scope,-13}{verb,-12}{string.Join("", cells.Select(c => $"{c,-18}"))}".TrimEnd();
}
