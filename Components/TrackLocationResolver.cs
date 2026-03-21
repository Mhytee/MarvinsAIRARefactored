
using MarvinsAIRARefactored.Classes;

namespace MarvinsAIRARefactored.Components;

/// <summary>
/// Resolves a normalised lap-distance percentage to a human-readable location
/// label using a <see cref="TrackSegmentMap"/>.
/// </summary>
/// <remarks>
/// Placeholder — currently returns <c>null</c> because no track-segment data
/// is loaded yet.  Future work:
/// <list type="bullet">
///   <item><description>Load segment maps from SVG / JSON track data on session start.</description></item>
///   <item><description>Wire into <see cref="Commentary.BuildRequestContext"/> to tag each
///     <see cref="CommentaryRequestContext.LocationLabel"/> with the resolved name.</description></item>
///   <item><description>Expose the active map so the UI can render segment highlights.</description></item>
/// </list>
/// </remarks>
public sealed class TrackLocationResolver
{
	private TrackSegmentMap? _activeMap;

	/// <summary>
	/// Replaces the active segment map (call when a new session / track is loaded).
	/// </summary>
	public void SetActiveMap( TrackSegmentMap? map )
	{
		_activeMap = map;
	}

	/// <summary>
	/// Returns the segment name for the given normalised lap-distance, or
	/// <c>null</c> if no map is loaded or the value is out of range.
	/// </summary>
	/// <param name="lapDistancePercent">
	/// Normalised lap-distance in the range [0, 1]. Obtain this from
	/// <c>Simulator</c> or <c>Telemetry</c> data.
	/// </param>
	public string? ResolveLocationLabel( float lapDistancePercent )
	{
		if ( _activeMap is null || _activeMap.Segments.Count == 0 )
		{
			return null;
		}

		var clamped = Math.Clamp( lapDistancePercent, 0f, 1f );

		foreach ( var segment in _activeMap.Segments )
		{
			if ( clamped >= segment.StartPercent && clamped < segment.EndPercent )
			{
				return segment.Name;
			}
		}

		// Edge case: exactly 1.0 — return last segment.
		return _activeMap.Segments[ ^1 ].Name;
	}
}
