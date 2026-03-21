
using MarvinsAIRARefactored.Classes;

namespace MarvinsAIRARefactored.Components;

/// <summary>
/// Decides what the broadcast should focus on based on incoming race events.
/// Maintains the current focus target and uses priority / hold-time rules to
/// prevent thrashing. Does NOT control the camera — future camera, overlay,
/// and broadcast-direction systems will consume the focus target.
/// </summary>
public sealed class BroadcastDirector
{
	// ── default hold durations per priority ─────────────────────────────

	private const int CriticalHoldMs = 6000;
	private const int HighHoldMs = 4500;
	private const int MediumHoldMs = 3000;
	private const int LowHoldMs = 2000;

	// ── state ───────────────────────────────────────────────────────────

	private readonly object _lock = new();
	private BroadcastFocusTarget? _currentTarget;
	private BroadcastFocusTarget? _commentaryHold;

	public void Initialize()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[BroadcastDirector] Initialize" );

		Reset();
	}

	public void Reset()
	{
		lock ( _lock )
		{
			_currentTarget = null;
			_commentaryHold = null;
		}
	}

	/// <summary>
	/// Called each worker-thread tick. Clears expired focus targets.
	/// </summary>
	public void Update()
	{
		lock ( _lock )
		{
			if ( _currentTarget != null && _currentTarget.IsExpired( DateTime.UtcNow ) )
			{
				_currentTarget = null;
			}
		}
	}

	/// <summary>
	/// Evaluates a race event and decides whether it should become the new focus target.
	/// </summary>
	public void ReportRaceEvent( RaceEvent raceEvent )
	{
		var candidate = MapEventToFocusTarget( raceEvent );

		if ( candidate == null )
		{
			return;
		}

		lock ( _lock )
		{
			if ( ShouldReplaceCurrent( candidate ) )
			{
				var previousReason = _currentTarget?.Reason.ToString() ?? "none";

				_currentTarget = candidate;

				App.Instance!.Logger.WriteLine( $"[BroadcastDirector] Focus → {candidate.Reason} ({candidate.Priority}) " +
					$"car={candidate.PrimaryCarIdx?.ToString() ?? "-"} \"{candidate.Summary}\" (was: {previousReason})" );
			}
		}
	}

	/// <summary>
	/// Returns the current focus target, or null if none is active.
	/// If a commentary focus hold is active, it takes precedence.
	/// </summary>
	public BroadcastFocusTarget? GetCurrentFocusTarget()
	{
		lock ( _lock )
		{
			// Commentary hold takes precedence while active
			if ( _commentaryHold != null )
			{
				return _commentaryHold;
			}

			if ( _currentTarget != null && _currentTarget.IsExpired( DateTime.UtcNow ) )
			{
				_currentTarget = null;
			}

			return _currentTarget;
		}
	}

	/// <summary>
	/// Sets a temporary commentary-driven focus hold. While active, this overrides
	/// the normal focus target so the broadcast stays on the cars being discussed.
	/// </summary>
	public void SetCommentaryFocusHold( BroadcastFocusTarget focusTarget )
	{
		lock ( _lock )
		{
			_commentaryHold = focusTarget;
		}

		App.Instance!.Logger.WriteLine( $"[BroadcastDirector] Commentary focus hold set: " +
			$"car={focusTarget.PrimaryCarIdx?.ToString() ?? "-"} \"{focusTarget.Summary}\"" );
	}

	/// <summary>
	/// Clears the commentary-driven focus hold, allowing normal focus logic to resume.
	/// </summary>
	public void ClearCommentaryFocusHold()
	{
		var hadHold = false;

		lock ( _lock )
		{
			hadHold = _commentaryHold != null;
			_commentaryHold = null;
		}

		if ( hadHold )
		{
			App.Instance!.Logger.WriteLine( "[BroadcastDirector] Commentary focus hold cleared." );
		}
	}

	// ════════════════════════════════════════════════════════════════════
	// Event → focus target mapping
	// ════════════════════════════════════════════════════════════════════

	private static BroadcastFocusTarget? MapEventToFocusTarget( RaceEvent raceEvent )
	{
		return raceEvent.EventType switch
		{
			RaceEventType.LeaderChange => BuildTarget( raceEvent, BroadcastFocusReason.LeaderChange, BroadcastFocusPriority.Critical,
				BuildSummary( "Leader change", raceEvent ) ),

			RaceEventType.CheckeredFlag => BuildTarget( raceEvent, BroadcastFocusReason.Checkered, BroadcastFocusPriority.Critical,
				"Checkered flag" ),

			RaceEventType.YellowFlag => BuildTarget( raceEvent, BroadcastFocusReason.Incident, BroadcastFocusPriority.High,
				"Caution flag" ),

			RaceEventType.WhiteFlag => BuildTarget( raceEvent, BroadcastFocusReason.WhiteFlag, BroadcastFocusPriority.High,
				"White flag — last lap" ),

			RaceEventType.GreenFlag => BuildTarget( raceEvent, BroadcastFocusReason.Restart, BroadcastFocusPriority.High,
				"Green flag — racing resumes" ),

			RaceEventType.SessionStart => BuildTarget( raceEvent, BroadcastFocusReason.Restart, BroadcastFocusPriority.High,
				"Session goes green" ),

			RaceEventType.Incident => BuildTarget( raceEvent, BroadcastFocusReason.Incident, BroadcastFocusPriority.High,
				BuildSummary( "Incident", raceEvent ) ),

			RaceEventType.OffTrack => BuildTarget( raceEvent, BroadcastFocusReason.Incident,
				raceEvent.Priority == CommentaryPriority.Important ? BroadcastFocusPriority.High : BroadcastFocusPriority.Medium,
				BuildSummary( "Off track", raceEvent ) ),

			RaceEventType.Overtake => MapOvertake( raceEvent ),

			RaceEventType.BattleStarted => MapBattle( raceEvent ),

			RaceEventType.BattleIntensified => MapBattle( raceEvent ),

			RaceEventType.PitIn => BuildTarget( raceEvent, BroadcastFocusReason.PitSequence, BroadcastFocusPriority.Medium,
				BuildSummary( "Pit entry", raceEvent ) ),

			RaceEventType.PitOut => BuildTarget( raceEvent, BroadcastFocusReason.PitSequence, BroadcastFocusPriority.Medium,
				BuildSummary( "Pit exit", raceEvent ) ),

			RaceEventType.FastestLap => BuildTarget( raceEvent, BroadcastFocusReason.FastestLap, BroadcastFocusPriority.Medium,
				BuildSummary( "Fastest lap", raceEvent ) ),

			RaceEventType.StrategyNote => BuildTarget( raceEvent, BroadcastFocusReason.Strategy, BroadcastFocusPriority.Medium,
				BuildSummary( "Strategy", raceEvent ) ),

			RaceEventType.PersonalBest => BuildTarget( raceEvent, BroadcastFocusReason.FastestLap, BroadcastFocusPriority.Low,
				BuildSummary( "Personal best", raceEvent ) ),

			_ => null
		};
	}

	private static BroadcastFocusTarget MapOvertake( RaceEvent raceEvent )
	{
		var isClass = raceEvent.Metadata != null &&
			raceEvent.Metadata.TryGetValue( "PositionType", out var posType ) &&
			posType == "Class";

		var reason = isClass ? BroadcastFocusReason.ClassBattle : BroadcastFocusReason.Overtake;
		var label = isClass ? "Class overtake" : "Overtake";

		return BuildTarget( raceEvent, reason, BroadcastFocusPriority.High,
			BuildSummary( label, raceEvent ) );
	}

	private static BroadcastFocusTarget MapBattle( RaceEvent raceEvent )
	{
		var isClass = raceEvent.Metadata != null &&
			raceEvent.Metadata.TryGetValue( "PositionType", out var posType ) &&
			posType == "Class";

		var isIntensified = raceEvent.EventType == RaceEventType.BattleIntensified;
		var reason = isClass ? BroadcastFocusReason.ClassBattle : BroadcastFocusReason.Battle;
		var priority = isIntensified ? BroadcastFocusPriority.High : BroadcastFocusPriority.Medium;
		var label = isClass ? "Class battle" : "Battle";

		return BuildTarget( raceEvent, reason, priority,
			BuildSummary( label, raceEvent ) );
	}

	// ════════════════════════════════════════════════════════════════════
	// Focus replacement logic
	// ════════════════════════════════════════════════════════════════════

	private bool ShouldReplaceCurrent( BroadcastFocusTarget candidate )
	{
		// No current target — always accept
		if ( _currentTarget == null )
		{
			return true;
		}

		// Current target expired — accept
		if ( _currentTarget.IsExpired( DateTime.UtcNow ) )
		{
			return true;
		}

		// Higher priority always wins
		if ( candidate.Priority > _currentTarget.Priority )
		{
			return true;
		}

		// Same priority, same primary car — allow refresh (extends hold without thrashing)
		if ( candidate.Priority == _currentTarget.Priority &&
			 candidate.PrimaryCarIdx.HasValue &&
			 candidate.PrimaryCarIdx == _currentTarget.PrimaryCarIdx )
		{
			return true;
		}

		return false;
	}

	// ════════════════════════════════════════════════════════════════════
	// Helpers
	// ════════════════════════════════════════════════════════════════════

	private static BroadcastFocusTarget BuildTarget( RaceEvent raceEvent, BroadcastFocusReason reason, BroadcastFocusPriority priority, string summary )
	{
		return new BroadcastFocusTarget
		{
			Reason = reason,
			Priority = priority,
			PrimaryCarIdx = raceEvent.PrimaryCarIdx,
			SecondaryCarIdx = raceEvent.SecondaryCarIdx,
			PrimaryDriverName = raceEvent.PrimaryDriverName,
			SecondaryDriverName = raceEvent.SecondaryDriverName,
			Summary = summary,
			HoldMilliseconds = GetHoldForPriority( priority )
		};
	}

	private static string BuildSummary( string label, RaceEvent raceEvent )
	{
		if ( !string.IsNullOrEmpty( raceEvent.SecondaryDriverName ) )
		{
			return $"{label}: {raceEvent.PrimaryDriverName} and {raceEvent.SecondaryDriverName}";
		}

		if ( !string.IsNullOrEmpty( raceEvent.PrimaryDriverName ) )
		{
			return $"{label}: {raceEvent.PrimaryDriverName}";
		}

		return label;
	}

	private static int GetHoldForPriority( BroadcastFocusPriority priority )
	{
		return priority switch
		{
			BroadcastFocusPriority.Critical => CriticalHoldMs,
			BroadcastFocusPriority.High => HighHoldMs,
			BroadcastFocusPriority.Medium => MediumHoldMs,
			BroadcastFocusPriority.Low => LowHoldMs,
			_ => MediumHoldMs
		};
	}
}
