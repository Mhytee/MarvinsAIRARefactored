
namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Represents the current broadcast focus recommendation — which car(s) the broadcast
/// should be showing and why. Consumed by future camera control, overlay, and
/// broadcast-direction systems.
/// </summary>
public sealed class BroadcastFocusTarget
{
	public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
	public BroadcastFocusReason Reason { get; init; } = BroadcastFocusReason.Unknown;
	public BroadcastFocusPriority Priority { get; init; } = BroadcastFocusPriority.Low;
	public int? PrimaryCarIdx { get; init; }
	public int? SecondaryCarIdx { get; init; }
	public string PrimaryDriverName { get; init; } = string.Empty;
	public string SecondaryDriverName { get; init; } = string.Empty;
	public string Summary { get; init; } = string.Empty;
	public int HoldMilliseconds { get; init; } = 3000;

	public bool IsExpired( DateTime utcNow )
	{
		return ( utcNow - CreatedUtc ).TotalMilliseconds > HoldMilliseconds;
	}
}
