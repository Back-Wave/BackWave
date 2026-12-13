using System.Text.Json.Serialization;

namespace BackWave.Pro.Agents;

/// <summary>
/// What a slot committed as its Job Output: the node it ran and that node's decision. The state goes by
/// address. The successor and the run status are read only from this committed output.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Continued), "continued")]
[JsonDerivedType(typeof(Completed), "completed")]
[JsonDerivedType(typeof(Failed), "failed")]
internal abstract record SlotOutput(string Node)
{
    /// <summary>The run goes on at <paramref name="Next"/> with the state at <paramref name="State"/>.</summary>
    public sealed record Continued(string Node, string Next, StateAddress State) : SlotOutput(Node);

    /// <summary>The run ended with the state at <paramref name="State"/>.</summary>
    public sealed record Completed(string Node, StateAddress State) : SlotOutput(Node);

    /// <summary>The run failed for <paramref name="Reason"/>. <paramref name="State"/> is the state the node received.</summary>
    public sealed record Failed(string Node, StateAddress State, string Reason) : SlotOutput(Node);
}
