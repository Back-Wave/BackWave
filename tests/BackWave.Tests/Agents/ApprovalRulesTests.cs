using System.Globalization;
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
    public void TheRfc8785Example_SerializesToItsCanonicalForm()
    {
        const string input = """
            {
              "numbers": [333333333.33333329, 1E30, 4.50, 2e-3, 0.000000000000000000000000001],
              "string": "\u20ac$\u000F\u000aA'\u0042\u0022\u005c\\\"\/",
              "literals": [null, true, false]
            }
            """;

        Assert.Equal(
            """{"literals":[null,true,false],"numbers":[333333333.3333333,1e+30,4.5,0.002,1e-27],"string":"€$\u000f\nA'B\"\\\\\"/"}""",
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
    };

    [Theory]
    [MemberData(nameof(Numbers))]
    public void ANumber_SerializesAsTheShortestFormOfItsDouble(string number, string canonical)
        => Assert.Equal($"[{canonical}]", Canonical($"[{number}]"));

    [Fact]
    public void AString_EscapesOnlyQuotesBackslashesAndControlCharacters()
        => Assert.Equal(
            "[\"\\u0000\\u001f\\b\\t\\n\\f\\r <>&'/\u2028\u00e9\U0001F600\"]",
            Canonical("[\"\\u0000\\u001F\\b\\t\\n\\f\\r <>&'\\/\\u2028\\u00e9\\ud83d\\ude00\"]"));

    [Fact]
    public void AStringThatIsNotUnicode_HasNoCanonicalForm()
        => Assert.ThrowsAny<ArgumentException>(() => CanonicalJson.Serialize(Json("[\"\\ud800\"]")));

    [Theory]
    [InlineData("""{"amount":500}""", true)]
    [InlineData("""{"amount":500.00,"rate":0.1,"ids":[1,2,9007199254740992]}""", true)]
    [InlineData("""{"amount":12345678901234567.89}""", false)]
    [InlineData("""{"id":9007199254740993}""", false)]
    [InlineData("""{"nested":{"list":[0.30000000000000004441]}}""", false)]
    public void ANumberThatItsDoubleCannotHold_IsNotLossless(string json, bool lossless)
        => Assert.Equal(lossless, CanonicalJson.IsLossless(Json(json)));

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

    [Fact]
    public void AnActionWhoseNumbersTheCanonicalFormLoses_HasNoHash()
        => Assert.Null(EffectRules.ActionHash(Action, "payments.refund", Json("""{"orderId":"order-7","amount":12345678901234567.89}""")));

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

    private static readonly string Hash = new('a', 64);

    private static readonly Guid ApprovalId = Guid.Parse("0193a1b2-0000-7000-8000-0000000000bb");

    private static EffectEvaluation Evaluation(
        ApprovalEvidence approval, IReadOnlyList<NamedCheck>? policies = null, IReadOnlyList<NamedCheck>? constraints = null,
        AgentControlDecision? controls = null, (HoldReason, Guid)? hold = null, bool unbindable = false)
        => new(
            "payments.refund", controls ?? AgentControlDecision.Proceed, hold, null, ["payments.refund"], ["payments.refund"],
            policies ?? [NeedsApproval], constraints ?? [], ExternalResult.NotConfigured, unbindable ? null : Hash, approval);

    public static TheoryData<string, GovernanceDecision, string> ApprovalRows => new()
    {
        { "no approval yet", GovernanceDecision.RequireApproval, "approval-required" },
        { "an approval of this hash", GovernanceDecision.Allow, "allowed" },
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
        { "an approval no check asked for", GovernanceDecision.Allow, "allowed" },
        { "a rejection no check asked for", GovernanceDecision.Deny, "approval-rejected" },
    };

    [Theory]
    [MemberData(nameof(ApprovalRows))]
    public void AnApproval_IsMetOnlyByAnAnswerToThisHash_AndADenyOrAHoldComesFirst(string row, GovernanceDecision decision, string code)
    {
        var approved = new ApprovalEvidence.Approved(ApprovalId, Hash, "bob");
        var allow = new NamedCheck("any", () => PolicyDecision.Allow);
        var revoked = new AgentControlDecision(AgentControlMode.Proceed, ["payments.refund"], ["revoke"]);
        var disabled = new AgentControlDecision(AgentControlMode.Disable, [], ["disable"]);
        var input = row switch
        {
            "no approval yet" => Evaluation(new ApprovalEvidence.None()),
            "an approval of this hash" => Evaluation(approved),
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
            "an approval no check asked for" => Evaluation(approved, policies: [allow]),
            "a rejection no check asked for" => Evaluation(new ApprovalEvidence.Rejected(ApprovalId, Hash, "carol", "shipped"), policies: [allow]),
            _ => throw new ArgumentOutOfRangeException(nameof(row)),
        };

        var verdict = EffectRules.Evaluate(input);

        Assert.Equal((decision, code), (verdict.Decision, verdict.ReasonCode));
        Assert.Equal(row == "an approval of this hash" ? ApprovalId : null, verdict.ApprovalId);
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
    public void AnApprovalIsPending_UntilItsActionIsAllowedOrDenied()
    {
        var other = Guid.NewGuid();
        var request = Decision(Action, GovernanceDecision.RequireApproval, Hash);

        Assert.Equal(request, Approvals.Pending([request], Hash));
        Assert.Equal(request, Approvals.Pending([request, Decision(other, GovernanceDecision.Allow, new string('b', 64))], Hash));
        Assert.Equal(request, Approvals.Pending([Decision(Action, GovernanceDecision.Held, Hash), request], Hash));
        Assert.Equal(request, Approvals.Pending([request, Decision(Action, GovernanceDecision.Held, Hash)], Hash));
        Assert.Null(Approvals.Pending([request], new string('b', 64)));
        Assert.Null(Approvals.Pending([Decision(Action, GovernanceDecision.Allow, Hash)], Hash));
        Assert.Null(Approvals.Pending([request, Decision(Action, GovernanceDecision.Allow, Hash)], Hash));
        Assert.Null(Approvals.Pending([request, Decision(Action, GovernanceDecision.Deny, Hash)], Hash));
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
    public void AnAnswerThatAnySlotOfTheActionTook_IsTheActionsApproval()
    {
        var approve = Approvals.Answer(approved: true, "bob", reason: null);
        var reject = Approvals.Answer(approved: false, "carol", "shipped");
        var key = Approvals.WaitKey(Hash);

        Assert.Equal(new ApprovalEvidence.Approved(ApprovalId, Hash, "bob"), Approvals.Taken([Signal(key, approve, Guid.NewGuid())], Hash));
        Assert.Equal(new ApprovalEvidence.Rejected(ApprovalId, Hash, "carol", "shipped"), Approvals.Taken([Signal(key, reject, Guid.NewGuid())], Hash));
        Assert.IsType<ApprovalEvidence.None>(Approvals.Taken([Signal(key, approve, consumedBy: null)], Hash));
        Assert.IsType<ApprovalEvidence.None>(Approvals.Taken([Signal(Approvals.WaitKey(new string('b', 64)), approve, Guid.NewGuid())], Hash));
        Assert.IsType<ApprovalEvidence.None>(Approvals.Taken([Signal(key, approve, Guid.NewGuid(), SignalDisposition.Denied)], Hash));
        Assert.IsType<ApprovalEvidence.Rejected>(Approvals.Of(Signal(key, "not json"u8.ToArray(), Guid.NewGuid()), Hash));
    }
}
