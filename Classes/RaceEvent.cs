
namespace MarvinsAIRARefactored.Classes;

public sealed class RaceEvent
{
	public RaceEventType EventType { get; init; }
	public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
	public CommentaryPriority Priority { get; init; } = CommentaryPriority.Flavor;
	public string PrimaryDriverName { get; init; } = string.Empty;
	public string SecondaryDriverName { get; init; } = string.Empty;
	public int? Position { get; init; }
	public string LocationLabel { get; init; } = string.Empty;
	public string Summary { get; init; } = string.Empty;
	public Dictionary<string, string>? Metadata { get; init; }

	/// <summary>
	/// iRacing CarIdx of the primary car involved in this event.
	/// Intended for future camera control, overlays, and broadcast-direction features.
	/// </summary>
	public int? PrimaryCarIdx { get; init; }

	/// <summary>
	/// iRacing CarIdx of the secondary car involved (e.g. the overtaken car, battle opponent).
	/// Intended for future camera control, overlays, and broadcast-direction features.
	/// </summary>
	public int? SecondaryCarIdx { get; init; }

	/// <summary>
	/// Returns a compact fingerprint used by <see cref="CommentaryMemory"/> for duplicate suppression.
	/// Events with the same fingerprint within a time window are considered duplicates.
	/// Falls back to CarIdx when driver names are absent.
	/// </summary>
	public string GetFingerprint()
	{
		var primaryId = !string.IsNullOrEmpty( PrimaryDriverName ) ? PrimaryDriverName : PrimaryCarIdx?.ToString() ?? "";
		var secondaryId = !string.IsNullOrEmpty( SecondaryDriverName ) ? SecondaryDriverName : SecondaryCarIdx?.ToString() ?? "";

		return $"{EventType}|{primaryId}|{secondaryId}|{Position}|{LocationLabel}";
	}
}
