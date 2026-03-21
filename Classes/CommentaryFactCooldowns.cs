using System.Text.RegularExpressions;

using IRSDKSharper;

namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Tracks cooldowns for specific commentary fact categories to prevent
/// repetitive mentions of weather, track conditions, and similar topics.
/// Also tracks pre-race intro topics to avoid repeating the same intro.
/// </summary>
public sealed class CommentaryFactCooldowns
{
	private static readonly TimeSpan WeatherCooldown = TimeSpan.FromSeconds( 90 );
	private const int MaxPreRaceIntroTopics = 4;

	// Laps-remaining cooldown rules
	private const int LapsRemainingMinInterval = 5;
	private const int LapsRemainingFinalLaps = 3;

	// Weather / track-condition keywords — includes word variants so that
	// whole-word matching (via \b) catches "raining" without false-positiving on "Rainville".
	private static readonly string[] WeatherKeywords = [ "wet", "damp", "rain", "raining", "rainy", "drizzle", "dry", "humidity", "precipitation" ];
	private static readonly string[] TrackConditionKeywords = [ "track condition", "track surface", "grip", "slippery", "greasy", "drying", "standing water" ];
	private static readonly string[] LapsRemainingKeywords = [ "lap remaining", "laps remaining", "laps to go", "laps left", "lap to go", "lap left", "final lap" ];

	// Pre-compiled regex patterns using word boundaries (\b) to avoid false-positive
	// matches inside driver names (e.g. "rain" inside "Rainville").
	private static readonly Regex WeatherPattern = BuildWordBoundaryPattern( WeatherKeywords );
	private static readonly Regex TrackConditionPattern = BuildWordBoundaryPattern( TrackConditionKeywords );

	private DateTime? _lastWeatherMentionUtc;

	// Laps-remaining state
	private int _lastSpokenLapsRemaining = -1;

	// Weather milestone state — weather allowed at start, halfway, 5 to go, or on significant change
	private int _initialLapsRemaining = -1;
	private bool _startWeatherMentionUsed;
	private bool _halfwayWeatherMentionUsed;
	private bool _fiveToGoWeatherMentionUsed;

	// Track/location milestone state — mirrors weather milestones
	private bool _startTrackMentionUsed;
	private bool _halfwayTrackMentionUsed;
	private bool _fiveToGoTrackMentionUsed;
	private bool _checkeredTrackMentionUsed;

	// Weather snapshot for significant-change detection
	private bool? _lastSnapshotDeclaredWet;
	private int _lastSnapshotTrackWetness = -1;
	private float _lastSnapshotPrecipitation = -1f;
	private float _lastSnapshotAirTemp = -1f;
	private float _lastSnapshotTrackTemp = -1f;

	private readonly HashSet<string> _usedPreRaceIntroTopics = [];
	private bool _sessionReset = true;

	/// <summary>
	/// Records that a line was spoken. Marks weather milestones as used
	/// and updates the weather snapshot for significant-change detection.
	/// </summary>
	public void RecordSpokenLine( string line, int currentLapsRemaining, IRacingSdkEnum.SessionState sessionState, WeatherSnapshot weather )
	{
		if ( ContainsWeatherReference( line ) )
		{
			_lastWeatherMentionUtc = DateTime.UtcNow;
		}

		if ( ContainsWeatherReference( line ) || ContainsTrackConditionReference( line ) )
		{
			MarkWeatherMilestoneUsed( sessionState, currentLapsRemaining );
			UpdateWeatherSnapshot( weather );
		}

		if ( currentLapsRemaining >= 0 && ContainsLapsRemainingReference( line ) )
		{
			_lastSpokenLapsRemaining = currentLapsRemaining;
		}
	}

	/// <summary>
	/// Returns <c>true</c> if weather was mentioned recently (for prompt guidance).
	/// </summary>
	public bool WasWeatherMentionedRecently()
	{
		if ( _lastWeatherMentionUtc == null )
		{
			return false;
		}

		return ( DateTime.UtcNow - _lastWeatherMentionUtc.Value ) < WeatherCooldown;
	}

	/// <summary>
	/// Returns <c>true</c> if the given line mentions laps remaining and it
	/// is too soon to announce laps remaining again.
	/// </summary>
	public bool ShouldSuppressLapsRemainingMention( string line, int currentLapsRemaining )
	{
		if ( !ContainsLapsRemainingReference( line ) )
		{
			return false;
		}

		// First mention is always allowed
		if ( _lastSpokenLapsRemaining < 0 )
		{
			return false;
		}

		// In the final laps, allow once per lap
		if ( currentLapsRemaining <= LapsRemainingFinalLaps )
		{
			return currentLapsRemaining >= _lastSpokenLapsRemaining;
		}

		// Before the final laps, require at least 5 laps between mentions
		var lapsSinceLast = _lastSpokenLapsRemaining - currentLapsRemaining;

		return lapsSinceLast < LapsRemainingMinInterval;
	}

	/// <summary>
	/// Returns <c>true</c> if laps-remaining content was recently spoken (for prompt guidance).
	/// </summary>
	public bool WasLapsRemainingMentionedRecently( int currentLapsRemaining )
	{
		if ( _lastSpokenLapsRemaining < 0 )
		{
			return false;
		}

		if ( currentLapsRemaining <= LapsRemainingFinalLaps )
		{
			return currentLapsRemaining >= _lastSpokenLapsRemaining;
		}

		var lapsSinceLast = _lastSpokenLapsRemaining - currentLapsRemaining;

		return lapsSinceLast < LapsRemainingMinInterval;
	}

	/// <summary>
	/// Records that a pre-race intro topic was used. Returns <c>false</c> if the
	/// topic was already used or the max intro count is reached.
	/// </summary>
	public bool TryUsePreRaceIntroTopic( string topic )
	{
		if ( _usedPreRaceIntroTopics.Count >= MaxPreRaceIntroTopics )
		{
			return false;
		}

		return _usedPreRaceIntroTopics.Add( topic );
	}

	/// <summary>
	/// Returns <c>true</c> if more pre-race intro topics are still allowed this session.
	/// </summary>
	public bool CanDoMorePreRaceIntros => _usedPreRaceIntroTopics.Count < MaxPreRaceIntroTopics;

	/// <summary>
	/// Returns the set of pre-race intro topics already used (for logging).
	/// </summary>
	public int PreRaceIntroTopicsUsed => _usedPreRaceIntroTopics.Count;

	public void Clear()
	{
		_lastWeatherMentionUtc = null;
		_lastSpokenLapsRemaining = -1;
		_usedPreRaceIntroTopics.Clear();
		_sessionReset = true;
		_initialLapsRemaining = -1;
		_startWeatherMentionUsed = false;
		_halfwayWeatherMentionUsed = false;
		_fiveToGoWeatherMentionUsed = false;
		_startTrackMentionUsed = false;
		_halfwayTrackMentionUsed = false;
		_fiveToGoTrackMentionUsed = false;
		_checkeredTrackMentionUsed = false;
		_lastSnapshotDeclaredWet = null;
		_lastSnapshotTrackWetness = -1;
		_lastSnapshotPrecipitation = -1f;
		_lastSnapshotAirTemp = -1f;
		_lastSnapshotTrackTemp = -1f;
	}

	// ══════════════════════════════════════════════════════════════════
	// Track/location milestone logic
	// ══════════════════════════════════════════════════════════════════

	/// <summary>
	/// Returns <c>true</c> if a track/location mention is currently eligible based on milestones.
	/// Allowed at: pre-race/early race, green flag, halfway, 5 to go, checkered.
	/// Does not mutate state.
	/// </summary>
	public bool IsTrackMilestoneEligible( IRacingSdkEnum.SessionState sessionState, int lapsRemaining )
	{
		return IsTrackMilestoneOpen( sessionState, lapsRemaining );
	}

	private bool IsTrackMilestoneOpen( IRacingSdkEnum.SessionState sessionState, int lapsRemaining )
	{
		// A) Pre-race / early race
		if ( !_startTrackMentionUsed )
		{
			if ( sessionState is IRacingSdkEnum.SessionState.ParadeLaps or IRacingSdkEnum.SessionState.GetInCar or IRacingSdkEnum.SessionState.Warmup )
			{
				return true;
			}

			if ( sessionState == IRacingSdkEnum.SessionState.Racing && _initialLapsRemaining > 0 && _initialLapsRemaining - lapsRemaining <= 2 )
			{
				return true;
			}
		}

		// B) Halfway
		if ( !_halfwayTrackMentionUsed && _initialLapsRemaining > 0 && lapsRemaining > 0 )
		{
			var halfwayLaps = _initialLapsRemaining / 2;

			if ( lapsRemaining <= halfwayLaps )
			{
				return true;
			}
		}

		// C) Five laps to go
		if ( !_fiveToGoTrackMentionUsed && lapsRemaining > 0 && lapsRemaining <= 5 )
		{
			return true;
		}

		// D) Checkered / finish
		if ( !_checkeredTrackMentionUsed && sessionState is IRacingSdkEnum.SessionState.Checkered or IRacingSdkEnum.SessionState.CoolDown )
		{
			return true;
		}

		return false;
	}

	/// <summary>
	/// Marks the current track milestone as used so it won't trigger again.
	/// Call after a line mentioning track/location is spoken.
	/// </summary>
	public void MarkTrackMilestoneUsed( IRacingSdkEnum.SessionState sessionState, int lapsRemaining )
	{
		if ( sessionState is IRacingSdkEnum.SessionState.ParadeLaps or IRacingSdkEnum.SessionState.GetInCar or IRacingSdkEnum.SessionState.Warmup ||
			 ( sessionState == IRacingSdkEnum.SessionState.Racing && _initialLapsRemaining > 0 && _initialLapsRemaining - lapsRemaining <= 2 ) )
		{
			_startTrackMentionUsed = true;
		}

		if ( _initialLapsRemaining > 0 && lapsRemaining > 0 && lapsRemaining <= _initialLapsRemaining / 2 )
		{
			_halfwayTrackMentionUsed = true;
		}

		if ( lapsRemaining > 0 && lapsRemaining <= 5 )
		{
			_fiveToGoTrackMentionUsed = true;
		}

		if ( sessionState is IRacingSdkEnum.SessionState.Checkered or IRacingSdkEnum.SessionState.CoolDown )
		{
			_checkeredTrackMentionUsed = true;
		}
	}

	// ══════════════════════════════════════════════════════════════════
	// Weather milestone logic
	// ══════════════════════════════════════════════════════════════════

	/// <summary>
	/// Returns <c>true</c> if a weather mention is currently eligible based on milestones.
	/// Used at prompt-build time to decide whether to include weather context at all.
	/// Does not mutate state.
	/// </summary>
	public bool IsWeatherMilestoneEligible( IRacingSdkEnum.SessionState sessionState, int lapsRemaining, WeatherSnapshot weather )
	{
		return IsWeatherMilestoneOpen( sessionState, lapsRemaining, weather );
	}

	private bool IsWeatherMilestoneOpen( IRacingSdkEnum.SessionState sessionState, int lapsRemaining, WeatherSnapshot weather )
	{
		// Track initial laps for halfway calculation
		if ( _initialLapsRemaining < 0 && lapsRemaining > 0 && sessionState == IRacingSdkEnum.SessionState.Racing )
		{
			_initialLapsRemaining = lapsRemaining;
		}

		// A) Pre-race / early race
		if ( !_startWeatherMentionUsed )
		{
			if ( sessionState == IRacingSdkEnum.SessionState.ParadeLaps || sessionState == IRacingSdkEnum.SessionState.GetInCar )
			{
				return true;
			}

			if ( sessionState == IRacingSdkEnum.SessionState.Racing && _initialLapsRemaining > 0 && _initialLapsRemaining - lapsRemaining <= 2 )
			{
				return true;
			}
		}

		// B) Halfway
		if ( !_halfwayWeatherMentionUsed && _initialLapsRemaining > 0 && lapsRemaining > 0 )
		{
			var halfwayLaps = _initialLapsRemaining / 2;

			if ( lapsRemaining <= halfwayLaps )
			{
				return true;
			}
		}

		// C) Five laps to go
		if ( !_fiveToGoWeatherMentionUsed && lapsRemaining > 0 && lapsRemaining <= 5 )
		{
			return true;
		}

		// D) Significant weather change
		if ( HasWeatherChangedSignificantly( weather ) )
		{
			return true;
		}

		return false;
	}

	private void MarkWeatherMilestoneUsed( IRacingSdkEnum.SessionState sessionState, int lapsRemaining )
	{
		if ( sessionState == IRacingSdkEnum.SessionState.ParadeLaps ||
			 sessionState == IRacingSdkEnum.SessionState.GetInCar ||
			 ( sessionState == IRacingSdkEnum.SessionState.Racing && _initialLapsRemaining > 0 && _initialLapsRemaining - lapsRemaining <= 2 ) )
		{
			_startWeatherMentionUsed = true;
		}

		if ( _initialLapsRemaining > 0 && lapsRemaining > 0 && lapsRemaining <= _initialLapsRemaining / 2 )
		{
			_halfwayWeatherMentionUsed = true;
		}

		if ( lapsRemaining > 0 && lapsRemaining <= 5 )
		{
			_fiveToGoWeatherMentionUsed = true;
		}
	}

	private bool HasWeatherChangedSignificantly( WeatherSnapshot weather )
	{
		// No previous snapshot — first mention handled by the start milestone
		if ( _lastSnapshotDeclaredWet == null )
		{
			return false;
		}

		if ( weather.DeclaredWet != _lastSnapshotDeclaredWet.Value )
		{
			return true;
		}

		// Track wetness category crossed (e.g. 0→1 or 2→1)
		if ( Math.Abs( weather.TrackWetness - _lastSnapshotTrackWetness ) >= 1 )
		{
			return true;
		}

		// Precipitation changed from none to some or vice versa
		if ( ( _lastSnapshotPrecipitation <= 0f && weather.Precipitation > 0f ) ||
			 ( _lastSnapshotPrecipitation > 0f && weather.Precipitation <= 0f ) )
		{
			return true;
		}

		if ( Math.Abs( weather.AirTemp - _lastSnapshotAirTemp ) >= 5f )
		{
			return true;
		}

		if ( Math.Abs( weather.TrackTemp - _lastSnapshotTrackTemp ) >= 5f )
		{
			return true;
		}

		return false;
	}

	private void UpdateWeatherSnapshot( WeatherSnapshot weather )
	{
		_lastSnapshotDeclaredWet = weather.DeclaredWet;
		_lastSnapshotTrackWetness = weather.TrackWetness;
		_lastSnapshotPrecipitation = weather.Precipitation;
		_lastSnapshotAirTemp = weather.AirTemp;
		_lastSnapshotTrackTemp = weather.TrackTemp;
	}

	private static bool ContainsWeatherReference( string line )
	{
		return WeatherPattern.IsMatch( line );
	}

	private static bool ContainsTrackConditionReference( string line )
	{
		return TrackConditionPattern.IsMatch( line );
	}

	private static bool ContainsLapsRemainingReference( string line )
	{
		var lower = line.ToLowerInvariant();

		foreach ( var keyword in LapsRemainingKeywords )
		{
			if ( lower.Contains( keyword ) )
			{
				return true;
			}
		}

		return false;
	}

	private static Regex BuildWordBoundaryPattern( string[] keywords )
	{
		var escapedKeywords = new string[ keywords.Length ];

		for ( var keywordIndex = 0; keywordIndex < keywords.Length; keywordIndex++ )
		{
			escapedKeywords[ keywordIndex ] = Regex.Escape( keywords[ keywordIndex ] );
		}

		var pattern = @"\b(" + string.Join( "|", escapedKeywords ) + @")\b";

		return new Regex( pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled );
	}

	/// <summary>
	/// Compact snapshot of current weather/track conditions for milestone comparison.
	/// </summary>
	public readonly struct WeatherSnapshot
	{
		public bool DeclaredWet { get; init; }
		public int TrackWetness { get; init; }
		public float Precipitation { get; init; }
		public float AirTemp { get; init; }
		public float TrackTemp { get; init; }
	}
}
