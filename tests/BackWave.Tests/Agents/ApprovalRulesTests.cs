using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;
using CsCheck;

namespace BackWave.Tests.Agents;

public sealed class ApprovalRulesTests
{
    private static readonly Guid Action = Guid.Parse("0193a1b2-0000-7000-8000-0000000000aa");

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static string Canonical(string json) => Encoding.UTF8.GetString(CanonicalJson.Serialize(Json(json)));

    [Fact]
    public void TheRfc8785Example_SerializesToItsCanonicalForm_WithEachNumberAsItsExactDecimal()
    {
        const string input = """
            {
              "numbers": [333333333.33333329, 1E30, 4.50, 2e-3, 0.000000000000000000000000001],
              "string": "\u20ac$\u000F\u000aA'\u0042\u0022\u005c\\\"\/",
              "literals": [null, true, false]
            }
            """;

        Assert.Equal(
            """{"literals":[null,true,false],"numbers":[333333333.33333329,1e+30,4.5,0.002,1e-27],"string":"€$\u000f\nA'B\"\\\\\"/"}""",
            Canonical(input));
    }

    [Fact]
    public void Keys_SortByTheirUtf16CodeUnits_AtEveryDepth()
    {
        const string input = """{"\u20ac":"Euro Sign","\r":"Carriage Return","\ufb33":"Hebrew Letter Dalet With Dagesh","1":"One","\ud83d\ude00":"Emoji: Grinning Face","\u0080":"Control","\u00f6":"Latin Small Letter O With Diaeresis","z":{"b":1,"a":[{"d":1,"c":2}]}}""";

        Assert.Equal(
            "{\"\\r\":\"Carriage Return\",\"1\":\"One\",\"z\":{\"a\":[{\"c\":2,\"d\":1}],\"b\":1},\"\u0080\":\"Control\",\"ö\":\"Latin Small Letter O With Diaeresis\",\"€\":\"Euro Sign\"," +
            "\"\U0001F600\":\"Emoji: Grinning Face\",\"\ufb33\":\"Hebrew Letter Dalet With Dagesh\"}",
            Canonical(input));
    }

    public static TheoryData<string, string> Numbers => new()
    {
        { "0", "0" },
        { "-0", "0" },
        { "0.0", "0" },
        { "500", "500" },
        { "500.00", "500" },
        { "5E2", "500" },
        { "-1.50", "-1.5" },
        { "0.1", "0.1" },
        { "0.000001", "0.000001" },
        { "0.0000001", "1e-7" },
        { "1.5e-7", "1.5e-7" },
        { "123e18", "123000000000000000000" },
        { "1e21", "1e+21" },
        { "1.25e21", "1.25e+21" },
        { "9007199254740992", "9007199254740992" },
        { "1.7976931348623157e308", "1.7976931348623157e+308" },
        { "5e-324", "5e-324" },
        { "12.5e2", "1250" },
        { "-0.0e5", "0" },
        { "100e-2", "1" },
        { "0.00001200", "0.000012" },
        { "9007199254740993", "9007199254740993" },
        { "-9223372036854775808", "-9223372036854775808" },
        { "18446744073709551615", "18446744073709551615" },
        { "12345678901234567.89", "12345678901234567.89" },
        { "0.30000000000000004441", "0.30000000000000004441" },
        { "79228162514264337593543950335.5", "7.92281625142643375935439503355e+28" },
        { "123456789012345678901", "123456789012345678901" },
        { "1234567890123456789012", "1.234567890123456789012e+21" },
        { "1E400", "1e+400" },
        { "-2.5e-400", "-2.5e-400" },
    };

    [Theory]
    [MemberData(nameof(Numbers))]
    public void ANumber_SerializesAsItsNormalizedDecimal(string number, string canonical)
        => Assert.Equal($"[{canonical}]", Canonical($"[{number}]"));

    [Fact]
    public void AString_EscapesOnlyQuotesBackslashesAndControlCharacters()
        => Assert.Equal(
            "[\"\\u0000\\u001f\\b\\t\\n\\f\\r <>&'/\u2028\u00e9\U0001F600\"]",
            Canonical("[\"\\u0000\\u001F\\b\\t\\n\\f\\r <>&'\\/\\u2028\\u00e9\\ud83d\\ude00\"]"));

    [Fact]
    public void AStringThatIsNotUnicode_HasNoCanonicalForm()
        => Assert.ThrowsAny<ArgumentException>(() => CanonicalJson.Serialize(Json("[\"\\ud800\"]")));

    [Fact]
    public void TheActionHash_IsTheSha256OfTheCanonicalActionEffectAndParameters()
    {
        var hash = EffectRules.ActionHash(Action, "payments.refund", Json("""{"orderId":"order-7","amount":500.00}"""));

        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
            $$$"""{"action":"{{{Action:D}}}","effect":"payments.refund","parameters":{"amount":500,"orderId":"order-7"}}"""))).ToLowerInvariant();
        Assert.Equal(expected, hash);
    }

    [Fact]
    public void EveryChangeToTheAction_ChangesTheHash()
    {
        var hash = EffectRules.ActionHash(Action, "payments.refund", Json("""{"orderId":"order-7","amount":500}"""));

        string?[] changed =
        [
            EffectRules.ActionHash(Action, "payments.refund", Json("""{"orderId":"order-7","amount":500.01}""")),
            EffectRules.ActionHash(Action, "payments.refund", Json("""{"orderId":"order-8","amount":500}""")),
            EffectRules.ActionHash(Action, "payments.refund", Json("""{"orderId":"order-7","amount":"500"}""")),
            EffectRules.ActionHash(Action, "payments.refund", Json("""{"orderId":"order-7","amount":500,"memo":null}""")),
            EffectRules.ActionHash(Action, "payments.wire", Json("""{"orderId":"order-7","amount":500}""")),
            EffectRules.ActionHash(Guid.NewGuid(), "payments.refund", Json("""{"orderId":"order-7","amount":500}""")),
        ];

        Assert.All(changed, other => Assert.NotEqual(hash, other));
        Assert.Equal(changed.Length, changed.Distinct().Count());
    }

    [Theory]
    [InlineData("""{"id":9007199254740993}""", """{"id":9007199254740992}""")]
    [InlineData("""{"id":1234567890123456789}""", """{"id":1234567890123456788}""")]
    [InlineData("""{"amount":12345678901234567.89}""", """{"amount":12345678901234567.88}""")]
    [InlineData("""{"rate":0.30000000000000004441}""", """{"rate":0.30000000000000004}""")]
    public void NumbersADoubleCannotTellApart_HaveAHashEach(string json, string neighbor)
    {
        var hash = EffectRules.ActionHash(Action, "payments.refund", Json(json));

        Assert.NotNull(hash);
        Assert.NotEqual(hash, EffectRules.ActionHash(Action, "payments.refund", Json(neighbor)));
    }

    [Fact]
    public void ParametersAtTheDeepestDepthTheyParseAt_HaveAHash()
    {
        const int defaultMaxDepth = 64;
        var deep = Json(new string('[', defaultMaxDepth) + "1" + new string(']', defaultMaxDepth));

        Assert.Matches("^[0-9a-f]{64}$", EffectRules.ActionHash(Action, "payments.refund", deep));
    }

    /// <summary>A decimal as its unscaled digits and its scale, with the forms JSON can write it in.</summary>
    private static readonly Gen<(BigInteger Unscaled, int Scale)> Decimals =
        Gen.Select(Gen.Char['0', '9'].Array[1, 40], Gen.Int[0, 30], Gen.Bool)
            .Select((digits, scale, negative) => ((negative ? -1 : 1) * BigInteger.Parse(new string(digits), CultureInfo.InvariantCulture), scale));

    private static string Plain(BigInteger unscaled, int scale, int zeros)
    {
        var digits = BigInteger.Abs(unscaled).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0') + new string('0', zeros);
        var point = digits.Length - scale - zeros;
        return (unscaled.Sign < 0 ? "-" : "") + digits[..point] + (scale + zeros > 0 ? "." + digits[point..] : "");
    }

    [Fact]
    public void EveryFormOfOneDecimal_HasOneCanonicalForm()
        => Gen.Select(Decimals, Gen.Int[0, 5], Gen.Int[-30, 30]).Sample(((BigInteger Unscaled, int Scale) value, int zeros, int shift) =>
        {
            var (unscaled, scale) = value;
            var forms = new[]
            {
                Plain(unscaled, scale, 0),
                Plain(unscaled, scale, zeros),
                FormattableString.Invariant($"{unscaled}e{-scale}"),
                FormattableString.Invariant($"{unscaled * BigInteger.Pow(10, zeros)}E{-scale - zeros}"),
                FormattableString.Invariant($"{Plain(unscaled, scale + Math.Max(shift, 0), 0)}e+{Math.Max(shift, 0)}"),
            };
            return forms.Select(form => Canonical($"[{form}]")).Distinct().Count() == 1;
        });

    [Fact]
    public void TwoDecimals_ShareACanonicalForm_OnlyWhenTheyAreEqual()
        => Gen.Select(Decimals, Decimals, Gen.Int[0, 2]).Sample(((BigInteger Unscaled, int Scale) a, (BigInteger Unscaled, int Scale) b, int pair) =>
        {
            b = pair switch
            {
                0 => (a.Unscaled * 1000, a.Scale + 3),
                1 => (a.Unscaled * BigInteger.Pow(10, 20) + 1, a.Scale + 20),
                _ => b,
            };
            var equal = a.Unscaled * BigInteger.Pow(10, b.Scale) == b.Unscaled * BigInteger.Pow(10, a.Scale);
            return equal == (Canonical($"[{Plain(a.Unscaled, a.Scale, 0)}]") == Canonical($"[{Plain(b.Unscaled, b.Scale, 0)}]"));
        });

    [Fact]
    public void TrailingZerosAndKeyOrder_NeverChangeTheHash()
        => Gen.Select(Gen.Long[-999_999_999_999, 999_999_999_999], Gen.Int[0, 4], Gen.Int[0, 3], Gen.Bool).Sample((units, scale, zeros, reversed) =>
        {
            var value = units / (decimal)Math.Pow(10, scale);
            var plain = value.ToString(CultureInfo.InvariantCulture);
            var padded = value.ToString("F" + (scale + zeros), CultureInfo.InvariantCulture);
            var first = $$"""{"orderId":"o","amount":{{plain}}}""";
            var second = reversed ? $$"""{"amount":{{padded}},"orderId":"o"}""" : $$"""{"orderId":"o","amount":{{padded}}}""";
            return EffectRules.ActionHash(Action, "payments.refund", Json(first)) is { } hash
                && hash == EffectRules.ActionHash(Action, "payments.refund", Json(second));
        });

    private static readonly NamedCheck NeedsApproval = new("refund-limit", () => PolicyDecision.RequireApproval("over 100"));

    private static readonly NamedCheck NeedsAManager = new("managers-approve", () => PolicyDecision.ApproverInsufficient("a manager must approve"));

    private static readonly string Hash = new('a', 64);

    private static readonly Guid ApprovalId = Guid.Parse("0193a1b2-0000-7000-8000-0000000000bb");

    private static EffectEvaluation Evaluation(
        ApprovalEvidence approval, IReadOnlyList<NamedCheck>? policies = null, IReadOnlyList<NamedCheck>? constraints = null,
        AgentControlDecision? controls = null, (HoldReason, Guid)? hold = null, bool unbindable = false, ExternalResult? external = null)
        => new(
            "payments.refund", controls ?? AgentControlDecision.Proceed, hold, null, ["payments.refund"], ["payments.refund"],
            policies ?? [NeedsApproval], constraints ?? [], external ?? ExternalResult.NotConfigured, unbindable ? null : Hash, approval);

    public static TheoryData<string, GovernanceDecision, string> ApprovalRows => new()
    {
        { "no approval yet", GovernanceDecision.RequireApproval, "approval-required" },
        { "an approval the checks accept", GovernanceDecision.Allow, "allowed" },
        { "an approval of a policy that requires one", GovernanceDecision.Allow, "allowed" },
        { "an approval of a constraint that requires one", GovernanceDecision.Allow, "allowed" },
        { "an approval of an engine that requires one", GovernanceDecision.Allow, "allowed" },
        { "an approval a policy finds insufficient", GovernanceDecision.RequireApproval, "approval-insufficient" },
        { "an approval an engine finds insufficient", GovernanceDecision.RequireApproval, "approval-insufficient" },
        { "no approval yet, of a policy that would find an approver insufficient", GovernanceDecision.RequireApproval, "approval-required" },
        { "an approval of another hash", GovernanceDecision.Deny, "approval-mismatch" },
        { "a rejection", GovernanceDecision.Deny, "approval-rejected" },
        { "the deadline passed", GovernanceDecision.Deny, "approval-expired" },
        { "another action used it", GovernanceDecision.Deny, "approval-used" },
        { "no hash", GovernanceDecision.Deny, "approval-unbindable" },
        { "a policy denies too", GovernanceDecision.Deny, "policy-denied" },
        { "a revoke", GovernanceDecision.Deny, "revoked" },
        { "a disable", GovernanceDecision.Held, "disabled" },
        { "only a constraint asks for it", GovernanceDecision.Deny, "no-policy" },
        { "a constraint asks for it on top of an allow", GovernanceDecision.RequireApproval, "approval-required" },
        { "a rejection no check asked for", GovernanceDecision.Deny, "approval-rejected" },
    };

    [Theory]
    [MemberData(nameof(ApprovalRows))]
    public void AnApproval_IsMetOnlyByAnAnswerToThisHash_AndADenyOrAHoldComesFirst(string row, GovernanceDecision decision, string code)
    {
        var approved = new ApprovalEvidence.Approved(ApprovalId, Hash, "bob", ApproverChecked: true);
        var allow = new NamedCheck("any", () => PolicyDecision.Allow);
        var revoked = new AgentControlDecision(AgentControlMode.Proceed, ["payments.refund"], ["revoke"]);
        var disabled = new AgentControlDecision(AgentControlMode.Disable, [], ["disable"]);
        var input = row switch
        {
            "no approval yet" => Evaluation(new ApprovalEvidence.None()),
            "an approval the checks accept" => Evaluation(approved, policies: [allow]),
            "an approval of a policy that requires one" => Evaluation(approved),
            "an approval of a constraint that requires one" => Evaluation(approved, policies: [allow], constraints: [NeedsApproval]),
            "an approval of an engine that requires one" => Evaluation(
                approved, policies: [], external: new ExternalResult.Decided(PolicyDecision.RequireApproval("the engine asks"))),
            "an approval a policy finds insufficient" => Evaluation(approved, policies: [NeedsAManager]),
            "an approval an engine finds insufficient" => Evaluation(
                approved, policies: [], external: new ExternalResult.Decided(PolicyDecision.ApproverInsufficient("bob is not a manager"))),
            "no approval yet, of a policy that would find an approver insufficient" => Evaluation(new ApprovalEvidence.None(), policies: [NeedsAManager]),
            "an approval of another hash" => Evaluation(approved with { ActionHash = new string('b', 64) }),
            "a rejection" => Evaluation(new ApprovalEvidence.Rejected(ApprovalId, Hash, "carol", "shipped")),
            "the deadline passed" => Evaluation(new ApprovalEvidence.Expired()),
            "another action used it" => Evaluation(new ApprovalEvidence.Used(ApprovalId)),
            "no hash" => Evaluation(new ApprovalEvidence.None(), unbindable: true),
            "a policy denies too" => Evaluation(approved, policies: [NeedsApproval, new NamedCheck("limit", () => PolicyDecision.Deny("no"))]),
            "a revoke" => Evaluation(approved, controls: revoked),
            "a disable" => Evaluation(new ApprovalEvidence.None(), controls: disabled, hold: (HoldReason.Paused, ApprovalId)),
            "only a constraint asks for it" => Evaluation(new ApprovalEvidence.None(), policies: [], constraints: [NeedsApproval]),
            "a constraint asks for it on top of an allow" => Evaluation(new ApprovalEvidence.None(), policies: [allow], constraints: [NeedsApproval]),
            "a rejection no check asked for" => Evaluation(new ApprovalEvidence.Rejected(ApprovalId, Hash, "carol", "shipped"), policies: [allow]),
            _ => throw new ArgumentOutOfRangeException(nameof(row)),
        };

        var verdict = EffectRules.Evaluate(input);

        Assert.Equal((decision, code), (verdict.Decision, verdict.ReasonCode));
        Assert.Equal(decision == GovernanceDecision.Allow ? ApprovalId : null, verdict.ApprovalId);
    }

    [Fact]
    public void ARerunRequest_DeniesBeforeAnUnreadableBound()
    {
        var input = Evaluation(new ApprovalEvidence.None()) with
        {
            Problem = BudgetRules.BoundUnreadable("payments.refund", "The bound threw."),
            RerunRequested = true,
        };

        var verdict = EffectRules.Evaluate(input);

        Assert.Equal((GovernanceDecision.Deny, "rerun-requested"), (verdict.Decision, verdict.ReasonCode));
    }

    private static GovernanceRecord Decision(Guid action, GovernanceDecision decision, string? hash) => new()
    {
        RecordId = Guid.NewGuid(),
        Kind = GovernanceRecordKind.EffectDecision,
        ExecutionId = Guid.NewGuid(),
        Attempt = 1,
        ActionId = action,
        Effect = "payments.refund",
        Decision = decision,
        ActionHash = hash,
    };

    [Fact]
    public void AnApprovalWaits_UntilItsActionIsAllowedOrDenied()
    {
        var other = Guid.NewGuid();
        var request = Decision(Action, GovernanceDecision.RequireApproval, Hash);
        var waiting = new ApprovalStage.Waiting(request);

        Assert.Equal(waiting, Approvals.StageOf([request], Hash));
        Assert.Equal(waiting, Approvals.StageOf([request, Decision(other, GovernanceDecision.Allow, new string('b', 64))], Hash));
        Assert.Equal(waiting, Approvals.StageOf([Decision(Action, GovernanceDecision.Held, Hash), request], Hash));
        Assert.Equal(waiting, Approvals.StageOf([request, Decision(Action, GovernanceDecision.Held, Hash)], Hash));
        Assert.IsType<ApprovalStage.NotAsked>(Approvals.StageOf([request], new string('b', 64)));
        Assert.IsType<ApprovalStage.NotAsked>(Approvals.StageOf([Decision(Action, GovernanceDecision.Allow, Hash)], Hash));
        Assert.IsType<ApprovalStage.Decided>(Approvals.StageOf([request, Decision(Action, GovernanceDecision.Allow, Hash)], Hash));
        Assert.IsType<ApprovalStage.Decided>(Approvals.StageOf([request, Decision(Action, GovernanceDecision.Deny, Hash)], Hash));
    }

    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddDays(7);

    public static TheoryData<string, AgentApprovalResult?> SettledRows => new()
    {
        { "waiting, before the deadline", null },
        { "waiting, at the deadline", null },
        { "waiting, past the deadline", AgentApprovalResult.TooLate },
        { "waiting, past the deadline, with an earlier answer by it", null },
        { "waiting, past the deadline, with an earlier answer after it", AgentApprovalResult.TooLate },
        { "waiting, past the deadline, with an earlier answer that expired", AgentApprovalResult.TooLate },
        { "decided", AgentApprovalResult.TooLate },
        { "decided, with the same answer taken", AgentApprovalResult.AlreadyPresent },
        { "decided, with another answer taken", AgentApprovalResult.Conflict },
        { "waiting, with the same answer taken", AgentApprovalResult.AlreadyPresent },
        { "never asked", AgentApprovalResult.NotPending },
    };

    [Theory]
    [MemberData(nameof(SettledRows))]
    public void AnAnswer_IsTooLateOnceTheWaitEnded_UnlessTheApproversEarlierAnswerCounts(string row, AgentApprovalResult? expected)
    {
        var waiting = new ApprovalStage.Waiting(Decision(Action, GovernanceDecision.RequireApproval, Hash));
        var approve = Approvals.Answer(approved: true, "bob", reason: null, approverChecked: true);
        var reject = Approvals.Answer(approved: false, "bob", "no", approverChecked: true);
        var key = Approvals.WaitKey(Hash);
        InboxSignal Earlier(byte[] payload, DateTimeOffset receivedAt, Guid? consumedBy = null, DateTimeOffset? expiresAt = null)
            => Signal(key, payload, consumedBy) with { ReceivedAt = receivedAt, ExpiresAt = expiresAt };
        var late = Deadline.AddTicks(1);
        var (stage, now, earlier) = row switch
        {
            "waiting, before the deadline" => ((ApprovalStage)waiting, Deadline.AddTicks(-1), (InboxSignal?)null),
            "waiting, at the deadline" => (waiting, Deadline, null),
            "waiting, past the deadline" => (waiting, late, null),
            "waiting, past the deadline, with an earlier answer by it" => (waiting, late, Earlier(approve, Deadline)),
            "waiting, past the deadline, with an earlier answer after it" => (waiting, late, Earlier(approve, late)),
            "waiting, past the deadline, with an earlier answer that expired" => (waiting, late, Earlier(approve, Deadline, expiresAt: late)),
            "decided" => (new ApprovalStage.Decided(), Deadline.AddDays(-1), null),
            "decided, with the same answer taken" => (new ApprovalStage.Decided(), late, Earlier(approve, Deadline, Guid.NewGuid())),
            "decided, with another answer taken" => (new ApprovalStage.Decided(), late, Earlier(reject, Deadline, Guid.NewGuid())),
            "waiting, with the same answer taken" => (waiting, Deadline.AddDays(-1), Earlier(approve, Deadline.AddDays(-2), Guid.NewGuid())),
            "never asked" => (new ApprovalStage.NotAsked(), Deadline.AddDays(-1), null),
            _ => throw new ArgumentOutOfRangeException(nameof(row)),
        };

        Assert.Equal(expected, Approvals.Settled(stage, stage is ApprovalStage.Waiting ? Deadline : null, now, earlier, approved: true, reason: null));
    }

    private static InboxSignal Signal(string waitKey, byte[] payload, Guid? consumedBy, SignalDisposition? disposition = SignalDisposition.Consumed) => new()
    {
        Sequence = 1,
        RunId = Guid.NewGuid(),
        WorkflowId = Guid.NewGuid(),
        SignalId = ApprovalId,
        WaitKey = waitKey,
        DedupeKey = waitKey,
        PayloadHash = Array.Empty<byte>(),
        Payload = payload,
        ReceivedAt = DateTimeOffset.UnixEpoch,
        ConsumedBy = consumedBy,
        Disposition = consumedBy is null ? null : disposition,
    };

    [Fact]
    public void AnAnswerThatAnySlotOfTheActionTook_AndNoDecisionTurnedAway_IsTheActionsApproval()
    {
        var approve = Approvals.Answer(approved: true, "bob", reason: null, approverChecked: true);
        var reject = Approvals.Answer(approved: false, "carol", "shipped", approverChecked: false);
        var key = Approvals.WaitKey(Hash);
        var none = new HashSet<Guid>();

        Assert.Equal(new ApprovalEvidence.Approved(ApprovalId, Hash, "bob", true), Approvals.Taken([Signal(key, approve, Guid.NewGuid())], Hash, none));
        Assert.Equal(new ApprovalEvidence.Rejected(ApprovalId, Hash, "carol", "shipped"), Approvals.Taken([Signal(key, reject, Guid.NewGuid())], Hash, none));
        Assert.IsType<ApprovalEvidence.None>(Approvals.Taken([Signal(key, approve, consumedBy: null)], Hash, none));
        Assert.IsType<ApprovalEvidence.None>(Approvals.Taken([Signal(Approvals.WaitKey(new string('b', 64)), approve, Guid.NewGuid())], Hash, none));
        Assert.IsType<ApprovalEvidence.None>(Approvals.Taken([Signal(key, approve, Guid.NewGuid(), SignalDisposition.Denied)], Hash, none));
        Assert.IsType<ApprovalEvidence.None>(Approvals.Taken([Signal(key, approve, Guid.NewGuid())], Hash, new HashSet<Guid> { ApprovalId }));
        Assert.IsType<ApprovalEvidence.Rejected>(Approvals.Of(Signal(key, "not json"u8.ToArray(), Guid.NewGuid()), Hash));
    }

    [Fact]
    public void TheAnswersADecisionTurnedAway_AreTheRelatedIdsOfItsRequireApprovals()
    {
        var turnedAway = Decision(Action, GovernanceDecision.RequireApproval, Hash) with { RelatedId = ApprovalId };
        var held = Decision(Action, GovernanceDecision.Held, Hash) with { RelatedId = Guid.NewGuid() };

        Assert.Equal([ApprovalId], Approvals.TurnedAway([Decision(Action, GovernanceDecision.RequireApproval, Hash), turnedAway, held]));
    }

    [Fact]
    public void EachApprover_HasItsOwnDedupeKey_UnderTheReservedPrefix()
    {
        var bob = Approvals.DedupeKey(Hash, "bob");

        Assert.StartsWith(Approvals.WaitKey(Hash) + ":", bob, StringComparison.Ordinal);
        Assert.Equal(bob, Approvals.DedupeKey(Hash, "bob"));
        Assert.NotEqual(bob, Approvals.DedupeKey(Hash, "carol"));
        Assert.InRange(Approvals.DedupeKey(Hash, new string('x', 256)).Length, 1, InboxSignal.MaxKeyLength);
    }
}
