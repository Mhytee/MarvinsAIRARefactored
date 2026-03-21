
namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Tracks recently spoken commentary lines and narrated event fingerprints
/// to prevent duplicate or repetitive narration.
/// </summary>
public sealed class CommentaryMemory
{
	private const int MaxRecentLines = 20;
	private const int MaxRecentFingerprints = 100;
	private const int MaxRecentEventTypes = 30;
	private static readonly TimeSpan FingerprintTtl = TimeSpan.FromSeconds( 30 );
	private static readonly TimeSpan DuplicateLineCooldown = TimeSpan.FromSeconds( 60 );

	private readonly List<SpokenLine> _recentLines = [];
	private readonly List<EventFingerprint> _recentFingerprints = [];
	private readonly List<RecentEventTypeEntry> _recentEventTypes = [];
	private readonly object _lock = new();

	public IReadOnlyList<string> RecentLines
	{
		get
		{
			lock ( _lock )
			{
				return _recentLines.Select( line => line.Text ).ToList();
			}
		}
	}

	/// <summary>
	/// Returns the UTC timestamp of the most recently spoken line, or null if none recorded.
	/// </summary>
	public DateTime? GetLastSpokenUtc()
	{
		lock ( _lock )
		{
			return _recentLines.Count > 0 ? _recentLines[ ^1 ].SpokenUtc : null;
		}
	}

	/// <summary>
	/// Returns the most recent event types (newest first) within the last 60 seconds.
	/// </summary>
	public IReadOnlyList<RaceEventType> GetRecentEventTypes( int maxCount = 10 )
	{
		var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds( 60 );

		lock ( _lock )
		{
			return _recentEventTypes
				.Where( entry => entry.RecordedUtc > cutoff )
				.OrderByDescending( entry => entry.RecordedUtc )
				.Take( maxCount )
				.Select( entry => entry.EventType )
				.ToList();
		}
	}

	/// <summary>
	/// Records a spoken line and the source events that produced it.
	/// </summary>
	public void RecordSpokenLine( string line, IEnumerable<RaceEvent> sourceEvents )
	{
		var utcNow = DateTime.UtcNow;

		lock ( _lock )
		{
			_recentLines.Add( new SpokenLine { Text = line, SpokenUtc = utcNow } );

			if ( _recentLines.Count > MaxRecentLines )
			{
				_recentLines.RemoveAt( 0 );
			}

			foreach ( var raceEvent in sourceEvents )
			{
				var fingerprint = raceEvent.GetFingerprint();

				_recentFingerprints.Add( new EventFingerprint { Fingerprint = fingerprint, RecordedUtc = utcNow } );
				_recentEventTypes.Add( new RecentEventTypeEntry { EventType = raceEvent.EventType, RecordedUtc = utcNow } );
			}

			if ( _recentFingerprints.Count > MaxRecentFingerprints )
			{
				_recentFingerprints.RemoveRange( 0, _recentFingerprints.Count - MaxRecentFingerprints );
			}

			if ( _recentEventTypes.Count > MaxRecentEventTypes )
			{
				_recentEventTypes.RemoveRange( 0, _recentEventTypes.Count - MaxRecentEventTypes );
			}
		}
	}

	/// <summary>
	/// Returns <c>true</c> if the event has already been narrated recently.
	/// </summary>
	public bool HasRecentlyNarrated( RaceEvent raceEvent )
	{
		var fingerprint = raceEvent.GetFingerprint();
		var cutoff = DateTime.UtcNow - FingerprintTtl;

		lock ( _lock )
		{
			return _recentFingerprints.Any( entry => entry.Fingerprint == fingerprint && entry.RecordedUtc > cutoff );
		}
	}

	/// <summary>
	/// Returns <c>true</c> if the given line is too similar to a recently spoken line.
	/// Uses normalized comparison to catch near-identical phrasing.
	/// </summary>
	public bool IsDuplicateLine( string line )
	{
		var cutoff = DateTime.UtcNow - DuplicateLineCooldown;
		var normalizedLine = NormalizeLine( line );

		lock ( _lock )
		{
			return _recentLines.Any( entry =>
				entry.SpokenUtc > cutoff &&
				string.Equals( NormalizeLine( entry.Text ), normalizedLine, StringComparison.OrdinalIgnoreCase ) );
		}
	}

	/// <summary>
	/// Removes expired fingerprints and old spoken lines to keep memory compact.
	/// </summary>
	public void PurgeExpired()
	{
		var fingerprintCutoff = DateTime.UtcNow - FingerprintTtl;
		var lineCutoff = DateTime.UtcNow - DuplicateLineCooldown;
		var eventTypeCutoff = DateTime.UtcNow - TimeSpan.FromSeconds( 60 );

		lock ( _lock )
		{
			_recentFingerprints.RemoveAll( entry => entry.RecordedUtc < fingerprintCutoff );
			_recentLines.RemoveAll( entry => entry.SpokenUtc < lineCutoff );
			_recentEventTypes.RemoveAll( entry => entry.RecordedUtc < eventTypeCutoff );
		}
	}

	public void Clear()
	{
		lock ( _lock )
		{
			_recentLines.Clear();
			_recentFingerprints.Clear();
			_recentEventTypes.Clear();
		}
	}

	/// <summary>
	/// Normalizes a line for duplicate comparison by removing punctuation,
	/// collapsing whitespace, and lowercasing.
	/// </summary>
	private static string NormalizeLine( string line )
	{
		var chars = line.Where( c => char.IsLetterOrDigit( c ) || c == ' ' ).ToArray();
		var joined = new string( chars ).ToLowerInvariant();

		// Collapse multiple spaces
		while ( joined.Contains( "  " ) )
		{
			joined = joined.Replace( "  ", " " );
		}

		return joined.Trim();
	}

	private sealed class SpokenLine
	{
		public required string Text { get; init; }
		public required DateTime SpokenUtc { get; init; }
	}

	private sealed class EventFingerprint
	{
		public required string Fingerprint { get; init; }
		public required DateTime RecordedUtc { get; init; }
	}

	private sealed class RecentEventTypeEntry
	{
		public required RaceEventType EventType { get; init; }
		public required DateTime RecordedUtc { get; init; }
	}
}
