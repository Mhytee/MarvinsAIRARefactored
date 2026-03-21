
namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Holds the ordered list of <see cref="TrackSegmentDefinition"/> entries for a
/// single circuit layout. The track is identified by <see cref="TrackName"/>.
/// </summary>
/// <remarks>
/// Placeholder — will be built from SVG or JSON track-map data.  A future
/// loader can deserialise these from disk or generate them at runtime.
/// </remarks>
public sealed class TrackSegmentMap
{
	/// <summary>Display name of the circuit layout (e.g. "Daytona Road Course").</summary>
	public string TrackName { get; init; } = string.Empty;

	/// <summary>
	/// Ordered segments covering the full lap. Segments should be contiguous and
	/// non-overlapping, with the last segment ending at 1.0.
	/// </summary>
	public List<TrackSegmentDefinition> Segments { get; init; } = [];
}
