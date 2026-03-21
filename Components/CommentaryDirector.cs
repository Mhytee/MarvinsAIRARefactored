
using MarvinsAIRARefactored.Classes;

namespace MarvinsAIRARefactored.Components;

/// <summary>
/// Accepts race events, maintains pending commentary opportunities, handles
/// TTS busy state, drops expired items, merges compatible events, and
/// suppresses duplicates. No fixed timer — purely event-driven.
/// </summary>
public sealed class CommentaryDirector
{
	private const int CriticalTtlMs = 10000;
	private const int ImportantTtlMs = 5000;
	private const int FlavorTtlMs = 2500;

	private const int MaxPendingOpportunities = 20;

	private readonly List<CommentaryOpportunity> _pendingOpportunities = [];
	private readonly CommentaryMemory _memory;
	private readonly object _lock = new();

	private bool _ttsBusy;

	public CommentaryDirector( CommentaryMemory memory )
	{
		_memory = memory;
	}

	public void ReportEvent( RaceEvent raceEvent )
	{
		var app = App.Instance!;

		if ( _memory.HasRecentlyNarrated( raceEvent ) )
		{
			app.Logger.WriteLine( $"[CommentaryDirector] Suppressed duplicate event: {raceEvent.EventType} ({raceEvent.PrimaryDriverName})" );
			return;
		}

		lock ( _lock )
		{
			var merged = TryMergeIntoExisting( raceEvent );

			if ( merged )
			{
				app.Logger.WriteLine( $"[CommentaryDirector] Merged event {raceEvent.EventType} into existing opportunity." );
				return;
			}

			var ttlMs = GetTtlForPriority( raceEvent.Priority );

			var opportunity = new CommentaryOpportunity
			{
				Priority = raceEvent.Priority,
				Mode = DetermineMode( raceEvent ),
				Events = [raceEvent],
				SuggestedLocationLabel = raceEvent.LocationLabel,
				TtlMilliseconds = ttlMs,
				AllowWhileTtsBusy = raceEvent.Priority == CommentaryPriority.Critical
			};

			_pendingOpportunities.Add( opportunity );

			// Critical events evict pending flavor opportunities for the same driver
			if ( raceEvent.Priority == CommentaryPriority.Critical && !string.IsNullOrEmpty( raceEvent.PrimaryDriverName ) )
			{
				var evicted = _pendingOpportunities.RemoveAll( existing =>
					existing != opportunity &&
					existing.Priority == CommentaryPriority.Flavor &&
					existing.Events.Count > 0 &&
					string.Equals( existing.Events[ 0 ].PrimaryDriverName, raceEvent.PrimaryDriverName, StringComparison.OrdinalIgnoreCase ) );

				if ( evicted > 0 )
				{
					app.Logger.WriteLine( $"[CommentaryDirector] Evicted {evicted} flavor opportunity(s) for {raceEvent.PrimaryDriverName} due to critical event." );
				}
			}

			if ( _pendingOpportunities.Count > MaxPendingOpportunities )
			{
				_pendingOpportunities.RemoveAt( 0 );
			}

			app.Logger.WriteLine( $"[CommentaryDirector] Queued opportunity: {raceEvent.EventType} ({raceEvent.Priority}, TTL={ttlMs}ms)" );
		}
	}

	public void SetTtsBusy( bool isBusy )
	{
		_ttsBusy = isBusy;
	}

	/// <summary>
	/// Returns the number of non-expired pending opportunities.
	/// </summary>
	public int PendingOpportunityCount
	{
		get
		{
			var utcNow = DateTime.UtcNow;

			lock ( _lock )
			{
				return _pendingOpportunities.Count( opportunity => !opportunity.IsExpired( utcNow ) );
			}
		}
	}

	/// <summary>
	/// Returns <c>true</c> if there are any non-expired pending opportunities.
	/// Used by quiet-period fill to avoid competing with real events.
	/// </summary>
	public bool HasPendingOpportunities()
	{
		var utcNow = DateTime.UtcNow;

		lock ( _lock )
		{
			return _pendingOpportunities.Any( opportunity => !opportunity.IsExpired( utcNow ) );
		}
	}

	public CommentaryOpportunity? TryDequeueOpportunity()
	{
		var utcNow = DateTime.UtcNow;

		lock ( _lock )
		{
			// Remove expired opportunities.
			_pendingOpportunities.RemoveAll( opportunity =>
			{
				var expired = opportunity.IsExpired( utcNow );

				if ( expired )
				{
					App.Instance!.Logger.WriteLine( $"[CommentaryDirector] Expired opportunity: {opportunity.Events[ 0 ].EventType}" );
				}

				return expired;
			} );

			if ( _pendingOpportunities.Count == 0 )
			{
				return null;
			}

			// If TTS is busy, only allow critical items through.
			CommentaryOpportunity? bestOpportunity = null;
			var bestIndex = -1;

			for ( var opportunityIndex = 0; opportunityIndex < _pendingOpportunities.Count; opportunityIndex++ )
			{
				var candidate = _pendingOpportunities[ opportunityIndex ];

				if ( _ttsBusy && !candidate.AllowWhileTtsBusy )
				{
					continue;
				}

				if ( bestOpportunity == null || candidate.Priority < bestOpportunity.Priority )
				{
					bestOpportunity = candidate;
					bestIndex = opportunityIndex;
				}
			}

			if ( bestOpportunity != null )
			{
				_pendingOpportunities.RemoveAt( bestIndex );
			}

			return bestOpportunity;
		}
	}

	public void NotifyLineSpoken( string spokenLine, IEnumerable<RaceEvent> sourceEvents )
	{
		_memory.RecordSpokenLine( spokenLine, sourceEvents );
		_memory.PurgeExpired();
	}

	/// <summary>
	/// Re-inserts a dequeued opportunity back into the pending list so it can be
	/// retried on a subsequent tick. Used when pacing suppresses an Important
	/// opportunity that should not be discarded immediately.
	/// If the opportunity has already expired, it is silently dropped.
	/// </summary>
	public void RequeueOpportunity( CommentaryOpportunity opportunity )
	{
		if ( opportunity.IsExpired( DateTime.UtcNow ) )
		{
			return;
		}

		lock ( _lock )
		{
			_pendingOpportunities.Add( opportunity );

			if ( _pendingOpportunities.Count > MaxPendingOpportunities )
			{
				_pendingOpportunities.RemoveAt( 0 );
			}
		}
	}

	/// <summary>
	/// Clears all pending opportunities and resets TTS busy state.
	/// Called by <see cref="Commentary.Reset"/> on disconnect or disable.
	/// </summary>
	public void Reset()
	{
		lock ( _lock )
		{
			_pendingOpportunities.Clear();
		}

		_ttsBusy = false;
	}

	private bool TryMergeIntoExisting( RaceEvent raceEvent )
	{
		foreach ( var opportunity in _pendingOpportunities )
		{
			if ( opportunity.IsExpired( DateTime.UtcNow ) )
			{
				continue;
			}

			if ( !CanMerge( opportunity, raceEvent ) )
			{
				continue;
			}

			opportunity.MergeEvent( raceEvent );
			return true;
		}

		return false;
	}

	private static bool CanMerge( CommentaryOpportunity opportunity, RaceEvent incoming )
	{
		if ( opportunity.Events.Count == 0 )
		{
			return false;
		}

		var existingType = opportunity.Events[ 0 ].EventType;
		var incomingType = incoming.EventType;

		// All battle-type events merge for the same driver pair
		if ( IsBattleType( existingType ) && IsBattleType( incomingType ) )
		{
			return DriverNamesMatch( opportunity.Events[ 0 ], incoming );
		}

		// Overtake + position-related summary (LeaderChange, StrategyNote)
		if ( existingType == RaceEventType.Overtake && ( incomingType == RaceEventType.LeaderChange || incomingType == RaceEventType.StrategyNote ) )
		{
			return true;
		}

		// FastestLap + StrategyNote
		if ( existingType == RaceEventType.FastestLap && incomingType == RaceEventType.StrategyNote )
		{
			return true;
		}

		if ( existingType == RaceEventType.StrategyNote && incomingType == RaceEventType.FastestLap )
		{
			return true;
		}

		// Same-driver flavor events merge to reduce chatter
		if ( opportunity.Priority == CommentaryPriority.Flavor && incoming.Priority == CommentaryPriority.Flavor )
		{
			return DriverNamesMatch( opportunity.Events[ 0 ], incoming );
		}

		return false;
	}

	private static bool DriverNamesMatch( RaceEvent existing, RaceEvent incoming )
	{
		return string.Equals( existing.PrimaryDriverName, incoming.PrimaryDriverName, StringComparison.OrdinalIgnoreCase ) &&
			   string.Equals( existing.SecondaryDriverName, incoming.SecondaryDriverName, StringComparison.OrdinalIgnoreCase );
	}

	private static bool IsBattleType( RaceEventType eventType )
	{
		return eventType is RaceEventType.BattleStarted or RaceEventType.BattleIntensified or RaceEventType.GapClosing;
	}

	private static int GetTtlForPriority( CommentaryPriority priority )
	{
		return priority switch
		{
			CommentaryPriority.Critical => CriticalTtlMs,
			CommentaryPriority.Important => ImportantTtlMs,
			CommentaryPriority.Flavor => FlavorTtlMs,
			_ => ImportantTtlMs
		};
	}

	private static CommentaryMode DetermineMode( RaceEvent raceEvent )
	{
		return raceEvent.EventType switch
		{
			RaceEventType.Overtake => CommentaryMode.PlayByPlay,
			RaceEventType.BattleStarted => CommentaryMode.PlayByPlay,
			RaceEventType.BattleIntensified => CommentaryMode.PlayByPlay,
			RaceEventType.GapClosing => CommentaryMode.PlayByPlay,
			RaceEventType.YellowFlag => CommentaryMode.PlayByPlay,
			RaceEventType.GreenFlag => CommentaryMode.PlayByPlay,
			RaceEventType.WhiteFlag => CommentaryMode.PlayByPlay,
			RaceEventType.CheckeredFlag => CommentaryMode.PlayByPlay,
			RaceEventType.Incident => CommentaryMode.PlayByPlay,
			RaceEventType.OffTrack => CommentaryMode.PlayByPlay,
			RaceEventType.Spin => CommentaryMode.PlayByPlay,
			RaceEventType.LeaderChange => CommentaryMode.PlayByPlay,
			RaceEventType.SessionStart => CommentaryMode.PlayByPlay,
			RaceEventType.FastestLap => CommentaryMode.Color,
			RaceEventType.PersonalBest => CommentaryMode.Color,
			RaceEventType.StrategyNote => CommentaryMode.Color,
			RaceEventType.PitIn => CommentaryMode.Color,
			RaceEventType.PitOut => CommentaryMode.Color,
			_ => CommentaryMode.PlayByPlay
		};
	}
}
