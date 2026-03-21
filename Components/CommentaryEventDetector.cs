
using IRSDKSharper;

using MarvinsAIRARefactored.Classes;

namespace MarvinsAIRARefactored.Components;

/// <summary>
/// Inspects simulator state each tick to detect meaningful race events and
/// feed them into the commentary pipeline via <see cref="Commentary.ReportRaceEvent"/>.
/// Field-centric — works for spectators and broadcasters, not just the local driver.
/// </summary>
public sealed class CommentaryEventDetector
{
	// ── thresholds ──────────────────────────────────────────────────────

	private const float BattleGapThresholdSeconds = 1.5f;
	private const float BattleIntensifiedThresholdSeconds = 0.6f;
	private const float MinimumMeaningfulGapSeconds = 0.10f;
	private const float OffTrackCooldownSeconds = 5f;
	private const float OvertakeCooldownSeconds = 3f;
	private const float FlagCooldownSeconds = 8f;
	private const float FastestLapCooldownSeconds = 5f;
	private const float PitCooldownSeconds = 4f;
	private const int PositionSettleFrames = 3;
	private const double RaceStartGracePeriodSeconds = 15.0;
	private const int MinimumBattleLap = 3;

	// ── per-car previous-frame snapshots ────────────────────────────────

	private readonly int[] _prevPosition = new int[ IRacingSdkConst.MaxNumCars ];
	private readonly int[] _prevClassPosition = new int[ IRacingSdkConst.MaxNumCars ];
	private readonly bool[] _prevOnPitRoad = new bool[ IRacingSdkConst.MaxNumCars ];
	private readonly int[] _prevTrackSurface = new int[ IRacingSdkConst.MaxNumCars ];
	private readonly float[] _prevBestLapTime = new float[ IRacingSdkConst.MaxNumCars ];
	private readonly int[] _prevBestLapNum = new int[ IRacingSdkConst.MaxNumCars ];

	// per-car stability counters for overall position changes
	private readonly int[] _positionHoldFrames = new int[ IRacingSdkConst.MaxNumCars ];
	private readonly int[] _pendingPosition = new int[ IRacingSdkConst.MaxNumCars ];

	// per-car stability counters for class position changes
	private readonly int[] _classPositionHoldFrames = new int[ IRacingSdkConst.MaxNumCars ];
	private readonly int[] _pendingClassPosition = new int[ IRacingSdkConst.MaxNumCars ];

	// per-car cooldown timestamps (SessionTime when last event fired)
	private readonly double[] _lastOvertakeTime = new double[ IRacingSdkConst.MaxNumCars ];
	private readonly double[] _lastClassOvertakeTime = new double[ IRacingSdkConst.MaxNumCars ];
	private readonly double[] _lastOffTrackTime = new double[ IRacingSdkConst.MaxNumCars ];
	private readonly double[] _lastPitEventTime = new double[ IRacingSdkConst.MaxNumCars ];
	private readonly double[] _lastFastestLapTime = new double[ IRacingSdkConst.MaxNumCars ];

	// ── session-level previous-frame state ──────────────────────────────

	private IRacingSdkEnum.Flags _prevSessionFlags;
	private IRacingSdkEnum.SessionState _prevSessionState;
	private float _sessionBestLapTime = float.MaxValue;
	private int _sessionBestLapCarIdx = -1;
	private double _lastFlagEventTime;
	private bool _snapshotInitialized;

	// ── race-phase gating ───────────────────────────────────────────────

	private double _greenFlagSessionTime = -1;

	// ── battle tracking ─────────────────────────────────────────────────

	private readonly Dictionary<(int, int), double> _activeBattles = [];

	public void Initialize()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[CommentaryEventDetector] Initialize" );

		Reset();
	}

	public void Reset()
	{
		Array.Clear( _prevPosition );
		Array.Clear( _prevClassPosition );
		Array.Clear( _prevOnPitRoad );
		Array.Clear( _prevTrackSurface );
		Array.Clear( _prevBestLapTime );
		Array.Clear( _prevBestLapNum );
		Array.Clear( _positionHoldFrames );
		Array.Clear( _pendingPosition );
		Array.Clear( _classPositionHoldFrames );
		Array.Clear( _pendingClassPosition );
		Array.Clear( _lastOvertakeTime );
		Array.Clear( _lastClassOvertakeTime );
		Array.Clear( _lastOffTrackTime );
		Array.Clear( _lastPitEventTime );
		Array.Clear( _lastFastestLapTime );

		_prevSessionFlags = 0;
		_prevSessionState = 0;
		_sessionBestLapTime = float.MaxValue;
		_sessionBestLapCarIdx = -1;
		_lastFlagEventTime = 0;
		_snapshotInitialized = false;

		_greenFlagSessionTime = -1;

		_activeBattles.Clear();
	}

	/// <summary>
	/// Called from the worker thread tick. Scans the current simulator state,
	/// compares with previous-frame snapshots, and emits race events.
	/// </summary>
	public void Update()
	{
		var app = App.Instance!;
		var sim = app.Simulator;

		if ( !sim.IsConnected )
		{
			return;
		}

		var settings = DataContext.DataContext.Instance.Settings;

		if ( !settings.CommentaryEnabled )
		{
			return;
		}

		var sessionTime = sim.SessionTime;

		// First frame after connect / reset: snapshot current state, don't fire events
		if ( !_snapshotInitialized )
		{
			TakeSnapshot( sim );
			_snapshotInitialized = true;
			return;
		}

		DetectFlagEvents( app, sim, sessionTime );

		// Track when the race actually began for phase gating
		if ( sim.SessionState == IRacingSdkEnum.SessionState.Racing && _greenFlagSessionTime < 0 )
		{
			_greenFlagSessionTime = sessionTime;
			app.Logger.WriteLine( $"[CommentaryEventDetector] Race phase started at session time {sessionTime:F1}" );
		}

		var racingUnderway = IsRacingUnderway( sim, sessionTime );

		DetectPositionChanges( app, sim, sessionTime );
		DetectClassPositionChanges( app, sim, sessionTime );

		// Gate pre-race noise: pits, fastest laps, battles only after racing is properly underway
		if ( racingUnderway )
		{
			DetectPitEvents( app, sim, sessionTime );
			DetectFastestLap( app, sim, sessionTime );
			DetectBattles( app, sim, sessionTime );
		}

		DetectOffTrackIncident( app, sim, sessionTime );

		// Save current frame as previous for next tick
		TakeSnapshot( sim );
	}

	// ════════════════════════════════════════════════════════════════════
	// Flag events
	// ════════════════════════════════════════════════════════════════════

	private void DetectFlagEvents( App app, Simulator sim, double sessionTime )
	{
		var flags = sim.SessionFlags;
		var state = sim.SessionState;

		if ( sessionTime - _lastFlagEventTime < FlagCooldownSeconds )
		{
			_prevSessionFlags = flags;
			_prevSessionState = state;
			return;
		}

		// Yellow / caution
		var yellowNow = ( flags & ( IRacingSdkEnum.Flags.Caution | IRacingSdkEnum.Flags.CautionWaving ) ) != 0;
		var yellowPrev = ( _prevSessionFlags & ( IRacingSdkEnum.Flags.Caution | IRacingSdkEnum.Flags.CautionWaving ) ) != 0;

		if ( yellowNow && !yellowPrev )
		{
			Emit( app, RaceEventType.YellowFlag, CommentaryPriority.Critical, summary: "Caution flag is out." );
			_lastFlagEventTime = sessionTime;
		}

		// Green
		var greenNow = ( flags & ( IRacingSdkEnum.Flags.Green | IRacingSdkEnum.Flags.StartGo ) ) != 0;
		var greenPrev = ( _prevSessionFlags & ( IRacingSdkEnum.Flags.Green | IRacingSdkEnum.Flags.StartGo ) ) != 0;

		if ( greenNow && !greenPrev && yellowPrev )
		{
			Emit( app, RaceEventType.GreenFlag, CommentaryPriority.Critical, summary: "Green flag, racing resumes!" );
			_lastFlagEventTime = sessionTime;
		}

		// White
		var whiteNow = ( flags & IRacingSdkEnum.Flags.White ) != 0;
		var whitePrev = ( _prevSessionFlags & IRacingSdkEnum.Flags.White ) != 0;

		if ( whiteNow && !whitePrev )
		{
			Emit( app, RaceEventType.WhiteFlag, CommentaryPriority.Important, summary: "White flag — last lap!" );
			_lastFlagEventTime = sessionTime;
		}

		// Checkered
		var checkeredNow = ( flags & IRacingSdkEnum.Flags.Checkered ) != 0;
		var checkeredPrev = ( _prevSessionFlags & IRacingSdkEnum.Flags.Checkered ) != 0;

		if ( checkeredNow && !checkeredPrev )
		{
			Emit( app, RaceEventType.CheckeredFlag, CommentaryPriority.Critical, summary: "Checkered flag!" );
			_lastFlagEventTime = sessionTime;
		}

		// Session state transition to racing
		if ( state == IRacingSdkEnum.SessionState.Racing && _prevSessionState != IRacingSdkEnum.SessionState.Racing )
		{
			Emit( app, RaceEventType.SessionStart, CommentaryPriority.Important, summary: "The session is now green." );
			_lastFlagEventTime = sessionTime;
		}

		_prevSessionFlags = flags;
		_prevSessionState = state;
	}

	// ════════════════════════════════════════════════════════════════════
	// Position changes (overtakes, leader changes)
	// ════════════════════════════════════════════════════════════════════

	private void DetectPositionChanges( App app, Simulator sim, double sessionTime )
	{
		var drivers = app.Drivers;

		for ( var carIdx = 0; carIdx < IRacingSdkConst.MaxNumCars; carIdx++ )
		{
			var currentPos = sim.CarIdxPosition[ carIdx ];

			if ( currentPos <= 0 )
			{
				continue;
			}

			if ( carIdx == sim.PaceCarIdx )
			{
				continue;
			}

			if ( !drivers.TryGetDriverByCarIdx( carIdx, out var driver ) || driver == null || driver.IsSpectator || driver.CarIsPaceCar )
			{
				continue;
			}

			var prevPos = _prevPosition[ carIdx ];

			if ( prevPos <= 0 )
			{
				continue;
			}

			if ( currentPos != prevPos )
			{
				if ( currentPos == _pendingPosition[ carIdx ] )
				{
					_positionHoldFrames[ carIdx ]++;
				}
				else
				{
					_pendingPosition[ carIdx ] = currentPos;
					_positionHoldFrames[ carIdx ] = 1;
				}

				if ( _positionHoldFrames[ carIdx ] < PositionSettleFrames )
				{
					continue;
				}

				_positionHoldFrames[ carIdx ] = 0;

				if ( sessionTime - _lastOvertakeTime[ carIdx ] < OvertakeCooldownSeconds )
				{
					continue;
				}

				var gained = currentPos < prevPos;

				if ( gained )
				{
					var victim = FindDisplacedDriver( drivers, sim.CarIdxPosition, _prevPosition, carIdx, prevPos, currentPos );

					var metadata = new Dictionary<string, string>
					{
						[ "PositionType" ] = "Overall",
						[ "OldPosition" ] = prevPos.ToString(),
						[ "NewPosition" ] = currentPos.ToString()
					};

					if ( currentPos == 1 )
					{
						Emit( app, RaceEventType.LeaderChange, CommentaryPriority.Critical,
							primaryDriver: driver.UserName,
							secondaryDriver: victim.DriverName,
							primaryCarIdx: carIdx,
							secondaryCarIdx: victim.IsKnown ? victim.CarIdx : null,
							position: 1,
							summary: $"{driver.UserName} takes the lead!",
							metadata: metadata );
					}
					else
					{
						Emit( app, RaceEventType.Overtake, CommentaryPriority.Important,
							primaryDriver: driver.UserName,
							secondaryDriver: victim.DriverName,
							primaryCarIdx: carIdx,
							secondaryCarIdx: victim.IsKnown ? victim.CarIdx : null,
							position: currentPos,
							summary: $"{driver.UserName} moves up to P{currentPos}.",
							metadata: metadata );
					}

					_lastOvertakeTime[ carIdx ] = sessionTime;
				}
			}
			else
			{
				_positionHoldFrames[ carIdx ] = 0;
			}
		}
	}

	// ════════════════════════════════════════════════════════════════════
	// Class-position changes
	// ════════════════════════════════════════════════════════════════════

	private void DetectClassPositionChanges( App app, Simulator sim, double sessionTime )
	{
		var drivers = app.Drivers;

		for ( var carIdx = 0; carIdx < IRacingSdkConst.MaxNumCars; carIdx++ )
		{
			var currentClassPos = sim.CarIdxClassPosition[ carIdx ];

			if ( currentClassPos <= 0 )
			{
				continue;
			}

			if ( carIdx == sim.PaceCarIdx )
			{
				continue;
			}

			if ( !drivers.TryGetDriverByCarIdx( carIdx, out var driver ) || driver == null || driver.IsSpectator || driver.CarIsPaceCar )
			{
				continue;
			}

			var prevClassPos = _prevClassPosition[ carIdx ];

			if ( prevClassPos <= 0 )
			{
				continue;
			}

			// Skip if overall position already changed this frame — avoid double-firing
			if ( sim.CarIdxPosition[ carIdx ] != _prevPosition[ carIdx ] && _prevPosition[ carIdx ] > 0 )
			{
				continue;
			}

			if ( currentClassPos != prevClassPos )
			{
				if ( currentClassPos == _pendingClassPosition[ carIdx ] )
				{
					_classPositionHoldFrames[ carIdx ]++;
				}
				else
				{
					_pendingClassPosition[ carIdx ] = currentClassPos;
					_classPositionHoldFrames[ carIdx ] = 1;
				}

				if ( _classPositionHoldFrames[ carIdx ] < PositionSettleFrames )
				{
					continue;
				}

				_classPositionHoldFrames[ carIdx ] = 0;

				if ( sessionTime - _lastClassOvertakeTime[ carIdx ] < OvertakeCooldownSeconds )
				{
					continue;
				}

				var gained = currentClassPos < prevClassPos;

				if ( gained )
				{
					var victim = FindDisplacedDriver( drivers, sim.CarIdxClassPosition, _prevClassPosition, carIdx, prevClassPos, currentClassPos );

					var metadata = new Dictionary<string, string>
					{
						[ "PositionType" ] = "Class",
						[ "OldPosition" ] = prevClassPos.ToString(),
						[ "NewPosition" ] = currentClassPos.ToString()
					};

					Emit( app, RaceEventType.Overtake, CommentaryPriority.Important,
						primaryDriver: driver.UserName,
						secondaryDriver: victim.DriverName,
						primaryCarIdx: carIdx,
						secondaryCarIdx: victim.IsKnown ? victim.CarIdx : null,
						position: currentClassPos,
						summary: $"{driver.UserName} moves to class P{currentClassPos}.",
						metadata: metadata );

					_lastClassOvertakeTime[ carIdx ] = sessionTime;

					app.Logger.WriteLine( $"[CommentaryEventDetector] Class-position overtake: {driver.UserName} P{prevClassPos} → P{currentClassPos}" );
				}
			}
			else
			{
				_classPositionHoldFrames[ carIdx ] = 0;
			}
		}
	}

	// ════════════════════════════════════════════════════════════════════
	// Pit events
	// ════════════════════════════════════════════════════════════════════

	private void DetectPitEvents( App app, Simulator sim, double sessionTime )
	{
		var drivers = app.Drivers;

		for ( var carIdx = 0; carIdx < IRacingSdkConst.MaxNumCars; carIdx++ )
		{
			var onPit = sim.CarIdxOnPitRoad[ carIdx ];
			var wasOnPit = _prevOnPitRoad[ carIdx ];

			if ( onPit == wasOnPit )
			{
				continue;
			}

			if ( sessionTime - _lastPitEventTime[ carIdx ] < PitCooldownSeconds )
			{
				continue;
			}

			if ( !drivers.TryGetDriverByCarIdx( carIdx, out var driver ) || driver == null || driver.IsSpectator || driver.CarIsPaceCar )
			{
				continue;
			}

			var position = sim.CarIdxPosition[ carIdx ];

			if ( onPit && !wasOnPit )
			{
				var priority = position <= 3 ? CommentaryPriority.Important : CommentaryPriority.Flavor;

				var pitMetadata = new Dictionary<string, string>
				{
					[ "Position" ] = position.ToString()
				};

				Emit( app, RaceEventType.PitIn, priority,
					primaryDriver: driver.UserName,
					primaryCarIdx: carIdx,
					position: position,
					summary: $"{driver.UserName} (P{position}) pits.",
					metadata: pitMetadata );
				_lastPitEventTime[ carIdx ] = sessionTime;
			}
			else if ( !onPit && wasOnPit )
			{
				var pitMetadata = new Dictionary<string, string>
				{
					[ "Position" ] = position.ToString()
				};

				Emit( app, RaceEventType.PitOut, CommentaryPriority.Flavor,
					primaryDriver: driver.UserName,
					primaryCarIdx: carIdx,
					position: position,
					summary: $"{driver.UserName} returns to the track in P{position}.",
					metadata: pitMetadata );
				_lastPitEventTime[ carIdx ] = sessionTime;
			}
		}
	}

	// ════════════════════════════════════════════════════════════════════
	// Fastest lap / personal best
	// ════════════════════════════════════════════════════════════════════

	private void DetectFastestLap( App app, Simulator sim, double sessionTime )
	{
		var drivers = app.Drivers;

		for ( var carIdx = 0; carIdx < IRacingSdkConst.MaxNumCars; carIdx++ )
		{
			var bestLapTime = sim.CarIdxBestLapTime[ carIdx ];
			var bestLapNum = sim.CarIdxBestLapNum[ carIdx ];

			if ( bestLapTime <= 0f || bestLapNum <= 0 )
			{
				continue;
			}

			// Only fire when the best lap number changes (new PB set this frame)
			if ( bestLapNum == _prevBestLapNum[ carIdx ] )
			{
				continue;
			}

			if ( _prevBestLapNum[ carIdx ] <= 0 )
			{
				continue;
			}

			if ( sessionTime - _lastFastestLapTime[ carIdx ] < FastestLapCooldownSeconds )
			{
				continue;
			}

			if ( !drivers.TryGetDriverByCarIdx( carIdx, out var driver ) || driver == null || driver.IsSpectator || driver.CarIsPaceCar )
			{
				continue;
			}

			var timeStr = FormatLapTime( bestLapTime );

			var lapMetadata = new Dictionary<string, string>
			{
				[ "LapTime" ] = timeStr,
				[ "LapNumber" ] = bestLapNum.ToString()
			};

			if ( bestLapTime < _sessionBestLapTime )
			{
				_sessionBestLapTime = bestLapTime;
				_sessionBestLapCarIdx = carIdx;

				Emit( app, RaceEventType.FastestLap, CommentaryPriority.Important,
					primaryDriver: driver.UserName,
					primaryCarIdx: carIdx,
					summary: $"{driver.UserName} sets the fastest lap: {timeStr}!",
					metadata: lapMetadata );
				_lastFastestLapTime[ carIdx ] = sessionTime;
			}
			else
			{
				Emit( app, RaceEventType.PersonalBest, CommentaryPriority.Flavor,
					primaryDriver: driver.UserName,
					primaryCarIdx: carIdx,
					summary: $"{driver.UserName} sets a personal best: {timeStr}.",
					metadata: lapMetadata );
				_lastFastestLapTime[ carIdx ] = sessionTime;
			}
		}
	}

	// ════════════════════════════════════════════════════════════════════
	// Off-track / incident
	// ════════════════════════════════════════════════════════════════════

	private void DetectOffTrackIncident( App app, Simulator sim, double sessionTime )
	{
		var drivers = app.Drivers;

		for ( var carIdx = 0; carIdx < IRacingSdkConst.MaxNumCars; carIdx++ )
		{
			var surface = sim.CarIdxTrackSurface[ carIdx ];
			var prevSurface = _prevTrackSurface[ carIdx ];

			// irsdk_TrkLoc: -1=NotInWorld, 0=OffTrack, 1=InPitStall, 2=AproachingPits, 3=OnTrack
			var isOffTrack = surface == 0;
			var wasOffTrack = prevSurface == 0;

			if ( !isOffTrack || wasOffTrack )
			{
				continue;
			}

			if ( sessionTime - _lastOffTrackTime[ carIdx ] < OffTrackCooldownSeconds )
			{
				continue;
			}

			if ( !drivers.TryGetDriverByCarIdx( carIdx, out var driver ) || driver == null || driver.IsSpectator || driver.CarIsPaceCar )
			{
				continue;
			}

			var position = sim.CarIdxPosition[ carIdx ];
			var priority = position <= 5 ? CommentaryPriority.Important : CommentaryPriority.Flavor;

			// Check per-car session flags for black flag or meatball if available
			var carFlags = sim.CarIdxSessionFlags[ carIdx ];
			var hasBlack = ( carFlags & (int) IRacingSdkEnum.Flags.Black ) != 0;

			if ( hasBlack )
			{
				Emit( app, RaceEventType.Incident, priority,
					primaryDriver: driver.UserName,
					primaryCarIdx: carIdx,
					position: position,
					summary: $"{driver.UserName} (P{position}) off track — black flag shown." );
			}
			else
			{
				Emit( app, RaceEventType.OffTrack, priority,
					primaryDriver: driver.UserName,
					primaryCarIdx: carIdx,
					position: position,
					summary: $"{driver.UserName} (P{position}) goes off track." );
			}

			_lastOffTrackTime[ carIdx ] = sessionTime;
		}
	}

	// ════════════════════════════════════════════════════════════════════
	// Battle detection
	// ════════════════════════════════════════════════════════════════════

	private void DetectBattles( App app, Simulator sim, double sessionTime )
	{
		var drivers = app.Drivers;

		// Gate: no battle commentary until at least lap 3 (leader lap)
		var leaderLap = GetLeaderLap( sim );

		if ( leaderLap < MinimumBattleLap )
		{
			return;
		}

		// Build a list of active cars sorted by position
		var activeCars = new List<(int CarIdx, int Position)>();

		for ( var carIdx = 0; carIdx < IRacingSdkConst.MaxNumCars; carIdx++ )
		{
			var position = sim.CarIdxPosition[ carIdx ];

			if ( position <= 0 )
			{
				continue;
			}

			if ( sim.CarIdxOnPitRoad[ carIdx ] )
			{
				continue;
			}

			if ( !drivers.TryGetDriverByCarIdx( carIdx, out var driver ) || driver == null || driver.IsSpectator || driver.CarIsPaceCar )
			{
				continue;
			}

			activeCars.Add( (carIdx, position) );
		}

		activeCars.Sort( ( a, b ) => a.Position.CompareTo( b.Position ) );

		// Expire old battles
		var expiredKeys = new List<(int, int)>();

		foreach ( var kvp in _activeBattles )
		{
			if ( sessionTime - kvp.Value > 15.0 )
			{
				expiredKeys.Add( kvp.Key );
			}
		}

		foreach ( var key in expiredKeys )
		{
			_activeBattles.Remove( key );
		}

		// Compare adjacent cars
		for ( var idx = 0; idx < activeCars.Count - 1; idx++ )
		{
			var ahead = activeCars[ idx ];
			var behind = activeCars[ idx + 1 ];

			// Use F2Time (time behind leader) gap if available, otherwise estimate from EstTime
			var gapSeconds = ComputeGap( sim, ahead.CarIdx, behind.CarIdx );

			if ( gapSeconds < 0f || gapSeconds > BattleGapThresholdSeconds )
			{
				continue;
			}

			var battleKey = ahead.CarIdx < behind.CarIdx
				? (ahead.CarIdx, behind.CarIdx)
				: (behind.CarIdx, ahead.CarIdx);

			if ( !drivers.TryGetDriverByCarIdx( ahead.CarIdx, out var aheadDriver ) || aheadDriver == null )
			{
				continue;
			}

			if ( !drivers.TryGetDriverByCarIdx( behind.CarIdx, out var behindDriver ) || behindDriver == null )
			{
				continue;
			}

			// Gap sanity: omit numeric gap from metadata when it is too small to be meaningful
			var gapIsMeaningful = gapSeconds >= MinimumMeaningfulGapSeconds;

			var battleMetadata = new Dictionary<string, string>();

			// Humanize the gap for spoken commentary
			var gapPhrase = GapPhraseHelper.Humanize( gapSeconds );

			if ( gapPhrase != null )
			{
				battleMetadata[ "GapPhrase" ] = gapPhrase;
			}

			if ( gapIsMeaningful )
			{
				battleMetadata[ "GapSeconds" ] = $"{gapSeconds:F2}";
			}

			if ( _activeBattles.TryGetValue( battleKey, out var lastBattleTime ) )
			{
				// Battle already known — check if intensified
				if ( gapSeconds <= BattleIntensifiedThresholdSeconds && sessionTime - lastBattleTime > 8.0 )
				{
					var intensifySummary = gapPhrase != null
						? $"The battle between {aheadDriver.UserName} and {behindDriver.UserName} intensifies — {gapPhrase}."
						: $"The battle between {aheadDriver.UserName} and {behindDriver.UserName} intensifies — they are nose to tail.";

					Emit( app, RaceEventType.BattleIntensified, CommentaryPriority.Flavor,
						primaryDriver: aheadDriver.UserName,
						secondaryDriver: behindDriver.UserName,
						primaryCarIdx: ahead.CarIdx,
						secondaryCarIdx: behind.CarIdx,
						position: ahead.Position,
						summary: intensifySummary,
						metadata: battleMetadata );

					_activeBattles[ battleKey ] = sessionTime;
				}
			}
			else
			{
				// New battle detected
				var battleSummary = gapPhrase != null
					? $"{behindDriver.UserName} is closing on {aheadDriver.UserName} for P{ahead.Position} — {gapPhrase}."
					: $"{behindDriver.UserName} is right behind {aheadDriver.UserName} for P{ahead.Position}.";

				Emit( app, RaceEventType.BattleStarted, CommentaryPriority.Flavor,
					primaryDriver: aheadDriver.UserName,
					secondaryDriver: behindDriver.UserName,
					primaryCarIdx: ahead.CarIdx,
					secondaryCarIdx: behind.CarIdx,
					position: ahead.Position,
					summary: battleSummary,
					metadata: battleMetadata );

				_activeBattles[ battleKey ] = sessionTime;
			}
		}
	}

	// ════════════════════════════════════════════════════════════════════
	// Race-phase gating
	// ════════════════════════════════════════════════════════════════════

	/// <summary>
	/// Returns true when the session is in Racing state and enough time has
	/// elapsed since green for positions/gaps to be meaningful.
	/// </summary>
	private bool IsRacingUnderway( Simulator sim, double sessionTime )
	{
		if ( sim.SessionState != IRacingSdkEnum.SessionState.Racing )
		{
			return false;
		}

		if ( _greenFlagSessionTime < 0 )
		{
			return false;
		}

		return sessionTime - _greenFlagSessionTime >= RaceStartGracePeriodSeconds;
	}

	// ════════════════════════════════════════════════════════════════════
	// Helpers
	// ════════════════════════════════════════════════════════════════════

	private void TakeSnapshot( Simulator sim )
	{
		Array.Copy( sim.CarIdxPosition, _prevPosition, IRacingSdkConst.MaxNumCars );
		Array.Copy( sim.CarIdxClassPosition, _prevClassPosition, IRacingSdkConst.MaxNumCars );
		Array.Copy( sim.CarIdxOnPitRoad, _prevOnPitRoad, IRacingSdkConst.MaxNumCars );
		Array.Copy( sim.CarIdxTrackSurface, _prevTrackSurface, IRacingSdkConst.MaxNumCars );
		Array.Copy( sim.CarIdxBestLapTime, _prevBestLapTime, IRacingSdkConst.MaxNumCars );
		Array.Copy( sim.CarIdxBestLapNum, _prevBestLapNum, IRacingSdkConst.MaxNumCars );

		_prevSessionFlags = sim.SessionFlags;
		_prevSessionState = sim.SessionState;
	}

	private static float ComputeGap( Simulator sim, int aheadCarIdx, int behindCarIdx )
	{
		var aheadF2 = sim.CarIdxF2Time[ aheadCarIdx ];
		var behindF2 = sim.CarIdxF2Time[ behindCarIdx ];

		if ( aheadF2 > 0f && behindF2 > 0f )
		{
			return behindF2 - aheadF2;
		}

		var aheadEst = sim.CarIdxEstTime[ aheadCarIdx ];
		var behindEst = sim.CarIdxEstTime[ behindCarIdx ];

		if ( aheadEst > 0f && behindEst > 0f )
		{
			var gap = behindEst - aheadEst;

			if ( gap < 0f )
			{
				gap += aheadEst + behindEst;
			}

			return gap;
		}

		return -1f;
	}

	/// <summary>
	/// Returns the lap number of the overall leader (car in P1), or 0 if unavailable.
	/// </summary>
	private static int GetLeaderLap( Simulator sim )
	{
		for ( var carIdx = 0; carIdx < IRacingSdkConst.MaxNumCars; carIdx++ )
		{
			if ( sim.CarIdxPosition[ carIdx ] == 1 )
			{
				return sim.CarIdxLap[ carIdx ];
			}
		}

		return 0;
	}

	/// <summary>
	/// Lightweight result from displaced-car lookup, carrying both CarIdx and DriverName.
	/// </summary>
	private readonly record struct DisplacedCarInfo( int CarIdx, string DriverName )
	{
		public static readonly DisplacedCarInfo Unknown = new( -1, string.Empty );
		public bool IsKnown => CarIdx >= 0 && !string.IsNullOrEmpty( DriverName );
	}

	/// <summary>
	/// Improved victim identification: looks for the car that was displaced
	/// from the position range the overtaker moved through. Scans for a car
	/// that held a position in [newPos, oldPos-1] last frame and now holds
	/// a worse position. Returns <see cref="DisplacedCarInfo.Unknown"/> if ambiguous.
	/// </summary>
	private static DisplacedCarInfo FindDisplacedDriver( Drivers drivers, int[] currentPositions, int[] prevPositions, int overtakerCarIdx, int oldPos, int newPos )
	{
		var bestCandidate = DisplacedCarInfo.Unknown;
		var bestDisplacement = 0;
		var candidateCount = 0;

		for ( var carIdx = 0; carIdx < IRacingSdkConst.MaxNumCars; carIdx++ )
		{
			if ( carIdx == overtakerCarIdx )
			{
				continue;
			}

			var theirPrev = prevPositions[ carIdx ];
			var theirCurrent = currentPositions[ carIdx ];

			if ( theirPrev <= 0 || theirCurrent <= 0 )
			{
				continue;
			}

			// The displaced car previously held a position in [newPos..oldPos-1]
			// and has now moved to a worse (higher) position number
			if ( theirPrev >= newPos && theirPrev < oldPos && theirCurrent > theirPrev )
			{
				var displacement = theirCurrent - theirPrev;

				candidateCount++;

				if ( displacement > bestDisplacement )
				{
					bestDisplacement = displacement;

					if ( drivers.TryGetDriverByCarIdx( carIdx, out var victimDriver ) && victimDriver != null )
					{
						bestCandidate = new DisplacedCarInfo( carIdx, victimDriver.UserName );
					}
				}
			}
		}

		// If multiple candidates were displaced, be conservative
		if ( candidateCount > 1 )
		{
			App.Instance!.Logger.WriteLine( $"[CommentaryEventDetector] Ambiguous victim: {candidateCount} candidates displaced, using best match." );
		}

		return bestCandidate;
	}

	private static string FormatLapTime( float seconds )
	{
		if ( seconds <= 0f )
		{
			return "-.--";
		}

		var minutes = (int) ( seconds / 60f );
		var remainder = seconds - minutes * 60f;

		return minutes > 0
			? $"{minutes}:{remainder:00.000}"
			: $"{remainder:0.000}";
	}

	private static void Emit(
		App app,
		RaceEventType eventType,
		CommentaryPriority priority,
		string primaryDriver = "",
		string secondaryDriver = "",
		int? primaryCarIdx = null,
		int? secondaryCarIdx = null,
		int? position = null,
		string summary = "",
		Dictionary<string, string>? metadata = null )
	{
		var raceEvent = new RaceEvent
		{
			EventType = eventType,
			Priority = priority,
			PrimaryDriverName = primaryDriver,
			SecondaryDriverName = secondaryDriver,
			PrimaryCarIdx = primaryCarIdx,
			SecondaryCarIdx = secondaryCarIdx,
			Position = position,
			Summary = summary,
			Metadata = metadata
		};

		app.Commentary.ReportRaceEvent( raceEvent );
		app.BroadcastDirector.ReportRaceEvent( raceEvent );
	}
}
