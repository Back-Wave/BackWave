using BackWave.Pro.Agents;

namespace BackWave.Sample.Api;

public sealed record ShipmentState(string Parcel, int Checks, int MaxChecks, int EverySeconds, string? Status, string? Note);

/// <summary>
/// Watches a parcel: each check asks a scripted carrier for its status and, while the parcel is not delivered and
/// checks remain, delays the next check. A watch with many checks rolls over into new segments.
/// </summary>
[Agent("shipment-watch")]
public sealed partial class ShipmentWatchAgent
{
    /// <summary>How many node executions one segment of a watch holds, kept small so a long watch rolls over.</summary>
    public const int NodesPerSegment = 10;

    /// <summary>The most checks one watch makes.</summary>
    public const int MaxChecks = 100;

    [AgentNode(Start = true)]
    public NodeResult<ShipmentState> Check(ShipmentState state)
    {
        var checks = state.Checks + 1;
        state = state with { Checks = checks, Status = Carrier(checks, state.MaxChecks) };
        return state.Status != "delivered" && checks < state.MaxChecks
            ? Delay(TimeSpan.FromSeconds(state.EverySeconds), Next.Check(state))
            : Next.Notify(state);
    }

    [AgentNode]
    public NodeResult<ShipmentState> Notify(ShipmentState state)
        => Complete(state with { Note = $"{state.Parcel} is {state.Status} after {state.Checks} checks" });

    // A scripted carrier with no network: the parcel is delivered on the last check the watch allows.
    private static string Carrier(int check, int maxChecks) => check >= maxChecks ? "delivered"
        : check == maxChecks - 1 ? "out for delivery"
        : check == 1 ? "label created"
        : "in transit";
}
