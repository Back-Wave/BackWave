namespace BackWave.Pro.Agents;

/// <summary>
/// The call that adds a position, such as <c>Then&lt;PlanNode&gt;()</c> or <c>Branch&lt;SearchWebNode&gt;("web")</c>:
/// the id it gives the position, and how a message names the call and the fix that renames it.
/// </summary>
internal sealed record PositionCall(string Method, Type Type, string? Name)
{
    public string Id => Name ?? PositionIds.Of(Type);

    public string Rename => $".{Method}<{Type.Name}>(name: \"...\")";

    public override string ToString() => Name is null ? $"{Method}<{Type.Name}>()" : $"{Method}<{Type.Name}>(\"{Name}\")";
}
