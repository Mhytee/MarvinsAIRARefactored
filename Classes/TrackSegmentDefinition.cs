
namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Describes a single named segment of a circuit (e.g. a corner, straight, or
/// chicane). <see cref="StartPercent"/> and <see cref="EndPercent"/> are
/// normalised lap-distance values in the range [0, 1].
/// </summary>
/// <remarks>
/// Placeholder — will be populated from SVG or JSON track-map data once the
/// data pipeline is in place.
/// </remarks>
public sealed class TrackSegmentDefinition
{
	/// <summary>Human-readable label (e.g. "Turn 1", "Back Straight").</summary>
	public string Name { get; init; } = string.Empty;

	/// <summary>Normalised lap-distance where this segment begins (0–1).</summary>
	public float StartPercent { get; init; }

	/// <summary>Normalised lap-distance where this segment ends (0–1).</summary>
	public float EndPercent { get; init; }
}
