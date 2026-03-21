
using IRSDKSharper;

using MarvinsAIRARefactored.Classes;

namespace MarvinsAIRARefactored.Components;

/// <summary>
/// App-level commentary orchestrator. Owns the commentary director, memory,
/// and OpenAI provider. Receives race events from the rest of the app,
/// decides when to generate commentary, and returns lines for TTS.
/// </summary>
/// <remarks>
/// Future integration points:
/// <list type="bullet">
///   <item><description><see cref="Simulator"/> — session state, flag changes, lap counts.</description></item>
///   <item><description><see cref="Telemetry"/> — gap data, car telemetry for seat-of-pants commentary.</description></item>
///   <item><description><see cref="Drivers"/> — driver names, positions, incidents.</description></item>
///   <item><description><see cref="TrackLocationResolver"/> — map lap-distance % to human-readable turn/segment labels.</description></item>
/// </list>
/// </remarks>
public sealed class Commentary : IDisposable
{
	private readonly CommentaryMemory _memory = new();
	private readonly CommentaryDirector _director;
	private readonly OpenAiCommentaryProvider _aiProvider = new();
	private readonly CommentaryFactCooldowns _factCooldowns = new();
	private readonly CommentaryTranscriptWriter _transcript = new();

	private bool _ttsBusy;

	// pacing state
	private DateTime? _lastSpokenUtc;

	// live-pump in-flight state
	private Task? _generationTask;
	private CancellationTokenSource? _generationCts;
	private bool _wasActive;

	// last opportunity details for commentary focus hold
	private int? _lastOpportunityPrimaryCarIdx;
	private int? _lastOpportunitySecondaryCarIdx;
	private string _lastOpportunityPrimaryDriverName = string.Empty;
	private string _lastOpportunitySecondaryDriverName = string.Empty;
	private RaceEventType _lastOpportunityEventType = RaceEventType.Unknown;
	private string _lastOpportunitySummary = string.Empty;

	// track-milestone consumption tracking
	private bool _lastContextAllowedTrackMention;

	// debug / status state
	private string _lastSpokenLine = string.Empty;
	private string _lastGeneratedLine = string.Empty;
	private string _lastSkipReason = string.Empty;

	// ════════════════════════════════════════════════════════════════════
	// Debug / status properties
	// ════════════════════════════════════════════════════════════════════

	/// <summary>Whether an async commentary generation request is currently running.</summary>
	public bool IsGenerationInFlight => _generationTask != null && !_generationTask.IsCompleted;

	/// <summary>UTC timestamp of the most recent line dispatched to TTS.</summary>
	public DateTime? LastSpokenUtc => _lastSpokenUtc;

	/// <summary>The most recent line successfully dispatched to TTS.</summary>
	public string LastSpokenLine => _lastSpokenLine;

	/// <summary>The most recent line generated (may or may not have been spoken).</summary>
	public string LastGeneratedLine => _lastGeneratedLine;

	/// <summary>Reason the most recent generation/dispatch cycle was skipped.</summary>
	public string LastSkipReason => _lastSkipReason;

	/// <summary>Number of non-expired pending opportunities in the director queue.</summary>
	public int PendingOpportunityCount => _director.PendingOpportunityCount;

	public Commentary()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[Commentary] Constructor >>>" );

		_director = new CommentaryDirector( _memory );

		app.Logger.WriteLine( "[Commentary] <<< Constructor" );
	}

	public void Initialize()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[Commentary] Initialize >>>" );
		app.Logger.WriteLine( "[Commentary] <<< Initialize" );
	}

	public void Dispose()
	{
		Reset();
		_aiProvider.Dispose();
	}

	// ════════════════════════════════════════════════════════════════════
	// Live runtime pump
	// ════════════════════════════════════════════════════════════════════

	/// <summary>
	/// Called once per worker tick. Checks if a new commentary generation request
	/// should be started and, if so, fires it asynchronously. When a request
	/// completes successfully the resulting line is dispatched to XTTS.
	/// Never blocks the caller; at most one request is in flight at a time.
	/// </summary>
	public void Update()
	{
		var app = App.Instance!;
		var settings = DataContext.DataContext.Instance.Settings;
		var isActive = settings.CommentaryEnabled && app.Simulator.IsConnected;

		// Transition from active → inactive: reset once, then stay quiet.
		if ( !isActive )
		{
			if ( _wasActive )
			{
				Reset();
				_wasActive = false;
			}

			return;
		}

		_wasActive = true;

		// Clear commentary focus hold when TTS is no longer busy
		if ( !app.TextToSpeech.IsBusy )
		{
			app.BroadcastDirector.ClearCommentaryFocusHold();
		}

		// If a generation task exists, check whether it has fully completed.
		if ( _generationTask != null )
		{
			if ( !_generationTask.IsCompleted )
			{
				return;
			}

			// Task finished — clean up so we can start a new one.
			_generationCts?.Dispose();
			_generationCts = null;
			_generationTask = null;
		}

		// Start a new generation request (fire-and-forget from the tick's perspective).
		var cts = new CancellationTokenSource();
		_generationCts = cts;

		_generationTask = RunGenerationAsync( app, cts.Token );
	}

	/// <summary>
	/// Async work started by <see cref="Update"/>. Generates commentary and
	/// dispatches the resulting line to XTTS on success.
	/// </summary>
	private async Task RunGenerationAsync( App app, CancellationToken cancellationToken )
	{
		try
		{
			var result = await TryGetNextCommentaryLineAsync( cancellationToken );

			if ( result == null || !result.Success || string.IsNullOrWhiteSpace( result.Line ) )
			{
				return;
			}

			_lastGeneratedLine = result.Line;

			// Build weather snapshot and session context for milestone tracking
			var sim = app.Simulator;
			var currentLapsRemaining = sim.SessionLapsRemainEx;
			var sessionState = sim.SessionState;
			var weatherSnapshot = new CommentaryFactCooldowns.WeatherSnapshot
			{
				DeclaredWet = sim.WeatherDeclaredWet,
				TrackWetness = sim.TrackWetness,
				Precipitation = sim.Precipitation,
				AirTemp = sim.AirTemp,
				TrackTemp = sim.TrackTempCrew
			};

			// Laps-remaining repetition suppression.
			if ( currentLapsRemaining > 0 && _factCooldowns.ShouldSuppressLapsRemainingMention( result.Line, currentLapsRemaining ) )
			{
				_lastSkipReason = $"Laps remaining mentioned too recently (current={currentLapsRemaining})";
				app.Logger.WriteLine( $"[Commentary] {_lastSkipReason} — suppressing: {result.Line}" );
				_transcript.RecordSuppressed( result.Line, _lastSkipReason );
				return;
			}

			// Pre-dispatch safety checks.
				if ( app.TextToSpeech.IsBusy )
				{
					_lastSkipReason = "TTS still busy (generation or playback)";
					app.Logger.WriteLine( $"[Commentary] {_lastSkipReason} — skipping line." );
					_transcript.RecordSuppressed( result.Line, _lastSkipReason );
					return;
				}

			// Dispatch to XTTS via production path.
				var spokenLine = CommentarySpeechSanitizer.Sanitize( result.Line );

				if ( spokenLine != result.Line )
				{
					app.Logger.WriteLine( $"[Commentary] Sanitized for TTS: \"{result.Line}\" → \"{spokenLine}\"" );
				}

				var dispatched = await app.TextToSpeech.SpeakCommentaryAsync( spokenLine );

				if ( dispatched )
				{
					_lastSpokenLine = spokenLine;
				_lastSkipReason = string.Empty;
				_factCooldowns.RecordSpokenLine( spokenLine, currentLapsRemaining, sessionState, weatherSnapshot );

				if ( _lastContextAllowedTrackMention )
				{
					_factCooldowns.MarkTrackMilestoneUsed( sessionState, currentLapsRemaining );
					_lastContextAllowedTrackMention = false;
				}

				app.Logger.WriteLine( $"[Commentary] Dispatched to TTS: {result.Line}" );

				// Transcript recording
				var focusSummary = app.BroadcastDirector.GetCurrentFocusTarget()?.Summary;
				_transcript.RecordSpoken( result.Line, spokenLine, focusSummary );

				// Commentary-driven broadcast focus hold
				SetCommentaryFocusHoldFromResult( app, result );
			}
			else
			{
				_lastSkipReason = "TTS dispatch returned failure";
				app.Logger.WriteLine( $"[Commentary] {_lastSkipReason}." );
				_transcript.RecordSuppressed( result.Line, _lastSkipReason );
			}
		}
		catch ( OperationCanceledException )
		{
			_lastSkipReason = "Generation cancelled";
			app.Logger.WriteLine( "[Commentary] Generation request cancelled." );
		}
		catch ( Exception exception )
		{
			_lastSkipReason = $"Generation failed: {exception.Message}";
			app.Logger.WriteLine( $"[Commentary] {_lastSkipReason}" );
		}
	}

	/// <summary>
	/// Cancels any in-flight generation request and clears runtime state.
	/// Called on simulator disconnect, when commentary is disabled, or during shutdown.
	/// </summary>
	public void Reset()
	{
		var app = App.Instance;

		// Cancel in-flight generation.
		try
		{
			_generationCts?.Cancel();
		}
		catch ( ObjectDisposedException )
		{
		}

		// Wait briefly for a cancelled task to finish so we don't leak it.
		if ( _generationTask != null && !_generationTask.IsCompleted )
		{
			try
			{
				_generationTask.Wait( TimeSpan.FromMilliseconds( 500 ) );
			}
			catch
			{
				// Task faulted or timed out — safe to proceed.
			}
		}

		_generationCts?.Dispose();
		_generationCts = null;
		_generationTask = null;

		// Clear pacing / session state.
		_lastSpokenUtc = null;
		_ttsBusy = false;
		_lastSpokenLine = string.Empty;
		_lastGeneratedLine = string.Empty;
		_lastSkipReason = string.Empty;
		_lastOpportunityPrimaryCarIdx = null;
		_lastOpportunitySecondaryCarIdx = null;
		_lastOpportunityPrimaryDriverName = string.Empty;
		_lastOpportunitySecondaryDriverName = string.Empty;
		_lastOpportunityEventType = RaceEventType.Unknown;
		_lastOpportunitySummary = string.Empty;
		_lastContextAllowedTrackMention = false;

		// Clear downstream state
		_director.Reset();
		_memory.Clear();
		_factCooldowns.Clear();

		app?.BroadcastDirector.ClearCommentaryFocusHold();

		app?.Logger.WriteLine( "[Commentary] Reset — all runtime state cleared." );
	}

	/// <summary>
	/// Called by external systems to report a race event for possible commentary.
	/// </summary>
	public void ReportRaceEvent( RaceEvent raceEvent )
	{
		var app = App.Instance!;
		var settings = DataContext.DataContext.Instance.Settings;

		if ( !settings.CommentaryEnabled )
		{
			return;
		}

		app.Logger.WriteLine( $"[Commentary] Event received: {raceEvent.EventType} ({raceEvent.Priority}) — {raceEvent.Summary}" );

		_director.ReportEvent( raceEvent );
	}

	/// <summary>
	/// Called by the TTS pipeline or external systems to update the busy state.
	/// </summary>
	public void UpdateTtsBusyState( bool isBusy )
	{
		_ttsBusy = isBusy;
		_director.SetTtsBusy( isBusy );
	}

	/// <summary>
	/// Attempts to produce the next commentary line. Dequeues the best pending
	/// opportunity from the director, generates text via AI or template fallback,
	/// and records the spoken line in memory for deduplication.
	/// Returns <c>null</c> if no commentary should be generated right now.
	/// </summary>
	public async Task<CommentaryResult?> TryGetNextCommentaryLineAsync( CancellationToken cancellationToken = default )
	{
		var app = App.Instance!;
		var settings = DataContext.DataContext.Instance.Settings;

		if ( !settings.CommentaryEnabled )
		{
			return null;
		}

		// Sync TTS busy state from the TextToSpeech component.
		UpdateTtsBusyState( app.TextToSpeech.IsBusy );

		var opportunity = _director.TryDequeueOpportunity();

		if ( opportunity != null )
		{
			// Apply pacing governor
			if ( !PassesPacingCheck( opportunity.Priority, settings ) )
			{
				// Defer Important opportunities so they get another chance; drop Flavor.
				if ( opportunity.Priority == CommentaryPriority.Important )
				{
					_director.RequeueOpportunity( opportunity );
					app.Logger.WriteLine( $"[Commentary] Important opportunity deferred (pacing): {opportunity.Events[ 0 ].EventType}" );
				}
				else
				{
					app.Logger.WriteLine( $"[Commentary] Pacing governor suppressed: {opportunity.Events[ 0 ].EventType} ({opportunity.Priority})" );
				}

				return null;
			}

			app.Logger.WriteLine( $"[Commentary] Processing opportunity: {opportunity.Events[ 0 ].EventType} ({opportunity.Priority})" );

			// Capture opportunity details for commentary focus hold
			var leadEvent = opportunity.Events[ 0 ];
			_lastOpportunityPrimaryCarIdx = leadEvent.PrimaryCarIdx;
			_lastOpportunitySecondaryCarIdx = leadEvent.SecondaryCarIdx;
			_lastOpportunityPrimaryDriverName = leadEvent.PrimaryDriverName;
			_lastOpportunitySecondaryDriverName = leadEvent.SecondaryDriverName;
			_lastOpportunityEventType = leadEvent.EventType;
			_lastOpportunitySummary = leadEvent.Summary;

			if ( _ttsBusy && !opportunity.AllowWhileTtsBusy )
			{
				app.Logger.WriteLine( "[Commentary] Suppressed — TTS is busy." );
				return null;
			}

			var result = await GenerateCommentaryAsync( opportunity, cancellationToken );

			if ( result.Success && !string.IsNullOrWhiteSpace( result.Line ) )
			{
				if ( _memory.IsDuplicateLine( result.Line ) )
				{
					app.Logger.WriteLine( $"[Commentary] Suppressed duplicate line: {result.Line}" );
					return null;
				}

				_director.NotifyLineSpoken( result.Line, opportunity.ReadOnlyEvents );
				_lastSpokenUtc = DateTime.UtcNow;

				app.Logger.WriteLine( $"[Commentary] Commentary line ready: {result.Line}" );
			}
			else
			{
				app.Logger.WriteLine( $"[Commentary] No line generated: {result.FailureReason}" );
			}

			return result;
		}

		// No event-driven opportunity — try pre-race intro fill, then quiet-period fill
		var preRaceResult = await TryPreRaceIntroFillAsync( app, settings, cancellationToken );

		if ( preRaceResult != null )
		{
			return preRaceResult;
		}

		return await TryQuietPeriodFillAsync( app, settings, cancellationToken );
	}

	// ════════════════════════════════════════════════════════════════════
	// Pacing governor
	// ════════════════════════════════════════════════════════════════════

	private bool PassesPacingCheck( CommentaryPriority priority, DataContext.Settings settings )
	{
		// Critical events always pass
		if ( priority == CommentaryPriority.Critical )
		{
			return true;
		}

		var secondsSinceLast = GetSecondsSinceLastCommentary();

		if ( secondsSinceLast == null )
		{
			return true;
		}

		var elapsed = secondsSinceLast.Value;

		if ( priority == CommentaryPriority.Flavor )
		{
			return elapsed >= settings.CommentaryFlavorSpacingSeconds;
		}

		// Important / default
		return elapsed >= settings.CommentaryMinimumSpacingSeconds;
	}

	private double? GetSecondsSinceLastCommentary()
	{
		var lastSpoken = _lastSpokenUtc ?? _memory.GetLastSpokenUtc();

		if ( lastSpoken == null )
		{
			return null;
		}

		return ( DateTime.UtcNow - lastSpoken.Value ).TotalSeconds;
	}

	// ════════════════════════════════════════════════════════════════════
	// Pre-race intro fill
	// ════════════════════════════════════════════════════════════════════

	private async Task<CommentaryResult?> TryPreRaceIntroFillAsync( App app, DataContext.Settings settings, CancellationToken cancellationToken )
	{
		// Only during pace laps / pre-race
		var sessionState = app.Simulator.SessionState;

		if ( sessionState != IRacingSdkEnum.SessionState.ParadeLaps && sessionState != IRacingSdkEnum.SessionState.GetInCar )
		{
			return null;
		}

		if ( !_factCooldowns.CanDoMorePreRaceIntros )
		{
			app.Logger.WriteLine( $"[Commentary] Pre-race intro skipped: all {_factCooldowns.PreRaceIntroTopicsUsed} intro topics already used." );
			return null;
		}

		if ( !settings.CommentaryAiEnabled )
		{
			app.Logger.WriteLine( "[Commentary] Pre-race intro skipped: AI commentary is disabled." );
			return null;
		}

		if ( _ttsBusy )
		{
			app.Logger.WriteLine( "[Commentary] Pre-race intro skipped: TTS is busy." );
			return null;
		}

		// Don't fill if real events are waiting
		if ( _director.HasPendingOpportunities() )
		{
			app.Logger.WriteLine( "[Commentary] Pre-race intro skipped: real event opportunities are pending." );
			return null;
		}

		// Use quiet-fill pacing — need sufficient silence before an intro
		var secondsSinceLast = GetSecondsSinceLastCommentary();

		if ( secondsSinceLast != null && secondsSinceLast.Value < settings.CommentaryQuietFillDelaySeconds )
		{
			app.Logger.WriteLine( $"[Commentary] Pre-race intro skipped: only {secondsSinceLast.Value:F1}s since last commentary (need {settings.CommentaryQuietFillDelaySeconds:F1}s)." );
			return null;
		}

		// Pick a topic based on what hasn't been used yet
		var topic = PickNextPreRaceIntroTopic();

		if ( topic == null )
		{
			app.Logger.WriteLine( "[Commentary] Pre-race intro skipped: no unused topics available." );
			return null;
		}

		app.Logger.WriteLine( $"[Commentary] Pre-race intro: topic=\"{topic}\" ({_factCooldowns.PreRaceIntroTopicsUsed} used)" );

		var context = BuildPreRaceIntroContext( topic, settings, secondsSinceLast ?? 0.0 );
		var aiResult = await _aiProvider.GenerateAsync( context, cancellationToken );

		if ( aiResult.Success && !string.IsNullOrWhiteSpace( aiResult.Line ) )
		{
			if ( _memory.IsDuplicateLine( aiResult.Line ) )
			{
				app.Logger.WriteLine( "[Commentary] Pre-race intro suppressed — duplicate line." );
				return null;
			}

			var syntheticEvent = new RaceEvent
			{
				EventType = RaceEventType.SessionStart,
				Priority = CommentaryPriority.Flavor,
				Summary = $"Pre-race intro: {topic}"
			};

			_director.NotifyLineSpoken( aiResult.Line, [syntheticEvent] );
			_lastSpokenUtc = DateTime.UtcNow;

			app.Logger.WriteLine( $"[Commentary] Pre-race intro line ready: {aiResult.Line}" );
		}
		else
		{
			app.Logger.WriteLine( $"[Commentary] Pre-race intro skipped: {aiResult.FailureReason}" );
		}

		return aiResult;
	}

	private string? PickNextPreRaceIntroTopic()
	{
		// Topics in order of priority — pick the first unused one
		string[] topics = [ "grid", "weather", "track", "field" ];

		foreach ( var topic in topics )
		{
			if ( _factCooldowns.TryUsePreRaceIntroTopic( topic ) )
			{
				return topic;
			}
		}

		return null;
	}

	private CommentaryRequestContext BuildPreRaceIntroContext( string topic, DataContext.Settings settings, double secondsSinceLast )
	{
		var app = App.Instance!;
		var sim = app.Simulator;
		var maxWords = (int) Math.Clamp( settings.CommentaryMaxWords, 5, 100 );

		var sessionPhase = BuildSessionPhase( sim );
		var flagState = BuildFlagState( sim );
		var weatherSummary = BuildWeatherSummary( sim );
		var gridSummary = BuildGridSummary( app );

		_lastContextAllowedTrackMention = true;

		return new CommentaryRequestContext
		{
			Mode = CommentaryMode.Color,
			SessionPhase = sessionPhase,
			FlagState = flagState,
			Events = [],
			RecentLines = _memory.RecentLines,
			MaxWords = Math.Min( maxWords, 22 ),
			TtsBusy = _ttsBusy,
			TrackName = sim.TrackDisplayName,
			TrackConfig = sim.TrackConfigName,
			WeatherSummary = weatherSummary,
			AllowTrackMention = true,
			AllowWeatherMention = true,
			IsQuietPeriodFill = false,
			IsPreRaceIntro = true,
			GridSummary = gridSummary,
			WeatherMentionedRecently = _factCooldowns.WasWeatherMentionedRecently(),
			RecentSpokenLines = _memory.RecentLines.TakeLast( 3 ).ToList(),
			SecondsSinceLastCommentary = secondsSinceLast,
			StyleHints = [$"Pre-race intro topic: {topic}"]
		};
	}

	private static string BuildGridSummary( App app )
	{
		var sim = app.Simulator;
		var drivers = app.Drivers;
		var parts = new List<string>();

		// Find drivers at positions 1, 2, 3 using CarIdxPosition[]
		for ( var pos = 1; pos <= 3; pos++ )
		{
			for ( var carIdx = 0; carIdx < sim.CarIdxPosition.Length; carIdx++ )
			{
				if ( sim.CarIdxPosition[ carIdx ] != pos )
				{
					continue;
				}

				if ( !drivers.TryGetDriverByCarIdx( carIdx, out var driver ) || driver == null )
				{
					continue;
				}

				if ( driver.CarIsPaceCar || driver.IsSpectator )
				{
					continue;
				}

				var entry = $"P{pos}: {driver.UserName} (#{driver.CarNumber})";

				var bestLap = sim.CarIdxBestLapTime[ carIdx ];

				if ( bestLap > 0f )
				{
					var lapTime = TimeSpan.FromSeconds( bestLap );
					entry += $" — {lapTime.Minutes}:{lapTime.Seconds:D2}.{lapTime.Milliseconds:D3}";
				}

				parts.Add( entry );
				break;
			}
		}

		if ( parts.Count == 0 )
		{
			return string.Empty;
		}

		return string.Join( "; ", parts );
	}

	// ════════════════════════════════════════════════════════════════════
	// Quiet-period fill
	// ════════════════════════════════════════════════════════════════════

	private async Task<CommentaryResult?> TryQuietPeriodFillAsync( App app, DataContext.Settings settings, CancellationToken cancellationToken )
	{
		if ( !settings.CommentaryEnableQuietFill )
		{
			return null;
		}

		if ( _ttsBusy )
		{
			return null;
		}

		// Don't fill if real events are waiting
		if ( _director.HasPendingOpportunities() )
		{
			return null;
		}

		var secondsSinceLast = GetSecondsSinceLastCommentary();

		if ( secondsSinceLast == null || secondsSinceLast.Value < settings.CommentaryQuietFillDelaySeconds )
		{
			return null;
		}

		// Need a current broadcast focus target to build context from
		var focusTarget = app.BroadcastDirector.GetCurrentFocusTarget();

		if ( focusTarget == null )
		{
			return null;
		}

		if ( !settings.CommentaryAiEnabled )
		{
			return null;
		}

		app.Logger.WriteLine( $"[Commentary] Quiet-period fill: focus={focusTarget.Reason} \"{focusTarget.Summary}\"" );

		var context = BuildQuietFillContext( focusTarget, settings, secondsSinceLast.Value );
		var aiResult = await _aiProvider.GenerateAsync( context, cancellationToken );

		if ( aiResult.Success && !string.IsNullOrWhiteSpace( aiResult.Line ) )
		{
			if ( _memory.IsDuplicateLine( aiResult.Line ) )
			{
				app.Logger.WriteLine( "[Commentary] Quiet-fill suppressed — duplicate line." );
				return null;
			}

			// Record as spoken with a synthetic event for memory tracking
			var syntheticEvent = new RaceEvent
			{
				EventType = RaceEventType.StrategyNote,
				Priority = CommentaryPriority.Flavor,
				PrimaryDriverName = focusTarget.PrimaryDriverName,
				Summary = $"Quiet fill: {focusTarget.Summary}"
			};

			_director.NotifyLineSpoken( aiResult.Line, [syntheticEvent] );
			_lastSpokenUtc = DateTime.UtcNow;

			app.Logger.WriteLine( $"[Commentary] Quiet-fill line ready: {aiResult.Line}" );
		}
		else
		{
			app.Logger.WriteLine( $"[Commentary] Quiet-fill skipped: {aiResult.FailureReason}" );
		}

		return aiResult;
	}

	private CommentaryRequestContext BuildQuietFillContext( BroadcastFocusTarget focusTarget, DataContext.Settings settings, double secondsSinceLast )
	{
		var app = App.Instance!;
		var sim = app.Simulator;
		var maxWords = (int) Math.Clamp( settings.CommentaryMaxWords, 5, 100 );

		var sessionPhase = BuildSessionPhase( sim );
		var flagState = BuildFlagState( sim );
		var weatherSummary = BuildWeatherSummary( sim );
		var sessionTimeRemain = sim.SessionTimeRemain > 0 ? (double?) sim.SessionTimeRemain : null;
		var sessionLapsRemain = sim.SessionLapsRemainEx > 0 ? (int?) sim.SessionLapsRemainEx : null;

		var allowWeather = ShouldAllowWeatherMention( sim );
		var allowTrack = ShouldAllowTrackMention( sim );

		_lastContextAllowedTrackMention = allowTrack;

		return new CommentaryRequestContext
		{
			Mode = CommentaryMode.Color,
			SessionPhase = sessionPhase,
			FlagState = flagState,
			FocusDriverName = focusTarget.PrimaryDriverName,
			Events = [],
			RecentLines = _memory.RecentLines,
			MaxWords = Math.Min( maxWords, 18 ),
			TtsBusy = _ttsBusy,
			SessionTimeRemain = sessionTimeRemain,
			SessionLapsRemain = sessionLapsRemain,
			TrackName = sim.TrackDisplayName,
			TrackConfig = sim.TrackConfigName,
			WeatherSummary = weatherSummary,
			AllowTrackMention = allowTrack,
			AllowWeatherMention = allowWeather,
			BroadcastFocusSummary = focusTarget.Summary,
			BroadcastFocusReason = focusTarget.Reason.ToString(),
			FocusMatchesEvent = false,
			IsQuietPeriodFill = true,
			WeatherMentionedRecently = _factCooldowns.WasWeatherMentionedRecently(),
			LapsRemainingMentionedRecently = sessionLapsRemain.HasValue && _factCooldowns.WasLapsRemainingMentionedRecently( sessionLapsRemain.Value ),
			RecentSpokenLines = _memory.RecentLines.TakeLast( 3 ).ToList(),
			SecondsSinceLastCommentary = secondsSinceLast
		};
	}

	// ════════════════════════════════════════════════════════════════════
	// Commentary generation
	// ════════════════════════════════════════════════════════════════════

	private async Task<CommentaryResult> GenerateCommentaryAsync( CommentaryOpportunity opportunity, CancellationToken cancellationToken )
	{
		var app = App.Instance!;
		var settings = DataContext.DataContext.Instance.Settings;

		var useAi = settings.CommentaryAiEnabled;

		// For flavor events, check the dedicated flavor toggle.
		if ( opportunity.Priority == CommentaryPriority.Flavor && !settings.CommentaryUseAiForFlavor )
		{
			useAi = false;
		}

		if ( useAi )
		{
			var context = BuildRequestContext( opportunity );
			var aiResult = await _aiProvider.GenerateAsync( context, cancellationToken );

			if ( aiResult.Success )
			{
				return aiResult;
			}

			app.Logger.WriteLine( $"[Commentary] AI failed ({aiResult.FailureReason}), falling back to template." );
		}

		// Template fallback.
		var templateResult = TemplateCommentaryHelper.Generate( opportunity );

		if ( templateResult.Success )
		{
			app.Logger.WriteLine( "[Commentary] Template fallback used." );
		}

		return templateResult;
	}

	private CommentaryRequestContext BuildRequestContext( CommentaryOpportunity opportunity )
	{
		var app = App.Instance!;
		var sim = app.Simulator;
		var settings = DataContext.DataContext.Instance.Settings;
		var maxWords = (int) Math.Clamp( settings.CommentaryMaxWords, 5, 100 );
		var focusDriver = opportunity.Events.Count > 0 ? opportunity.Events[ 0 ].PrimaryDriverName : string.Empty;

		var sessionPhase = BuildSessionPhase( sim );
		var flagState = BuildFlagState( sim );
		var weatherSummary = BuildWeatherSummary( sim );

		// Session remaining
		var sessionTimeRemain = sim.SessionTimeRemain > 0 ? (double?) sim.SessionTimeRemain : null;
		var sessionLapsRemain = sim.SessionLapsRemainEx > 0 ? (int?) sim.SessionLapsRemainEx : null;

		// Broadcast focus hints
		string? broadcastFocusSummary = null;
		string? broadcastFocusReason = null;
		var focusMatchesEvent = false;

		if ( settings.CommentaryUseBroadcastFocusHints )
		{
			var focusTarget = app.BroadcastDirector.GetCurrentFocusTarget();

			if ( focusTarget != null )
			{
				broadcastFocusSummary = focusTarget.Summary;
				broadcastFocusReason = focusTarget.Reason.ToString();
				focusMatchesEvent = DoCarSetsOverlap( opportunity, focusTarget );
			}
		}

		var secondsSinceLast = GetSecondsSinceLastCommentary();

		var allowTrack = ShouldAllowTrackMention( sim, opportunity );
		var allowWeather = ShouldAllowWeatherMention( sim );

		_lastContextAllowedTrackMention = allowTrack;

		// TODO: Use TrackLocationResolver
		// from Simulator/Telemetry into a human-readable turn or segment name.
		return new CommentaryRequestContext
		{
			Mode = opportunity.Mode,
			SessionPhase = sessionPhase,
			FlagState = flagState,
			FocusDriverName = focusDriver,
			LocationLabel = opportunity.SuggestedLocationLabel,
			Events = opportunity.ReadOnlyEvents,
			RecentLines = _memory.RecentLines,
			MaxWords = maxWords,
			TtsBusy = _ttsBusy,
			SessionTimeRemain = sessionTimeRemain,
			SessionLapsRemain = sessionLapsRemain,
			TrackName = sim.TrackDisplayName,
			TrackConfig = sim.TrackConfigName,
			WeatherSummary = weatherSummary,
			AllowTrackMention = allowTrack,
			AllowWeatherMention = allowWeather,
			BroadcastFocusSummary = broadcastFocusSummary,
			BroadcastFocusReason = broadcastFocusReason,
			FocusMatchesEvent = focusMatchesEvent,
			IsQuietPeriodFill = false,
			WeatherMentionedRecently = _factCooldowns.WasWeatherMentionedRecently(),
			LapsRemainingMentionedRecently = sessionLapsRemain.HasValue && _factCooldowns.WasLapsRemainingMentionedRecently( sessionLapsRemain.Value ),
			RecentSpokenLines = _memory.RecentLines.TakeLast( 3 ).ToList(),
			SecondsSinceLastCommentary = secondsSinceLast
		};
	}

	// ════════════════════════════════════════════════════════════════════
	// Prompt-eligibility helpers
	// ════════════════════════════════════════════════════════════════════

	/// <summary>
	/// Returns <c>true</c> if the current moment is appropriate for track/location
	/// context in the AI prompt. Milestone-based: pre-race, green-flag scene setting,
	/// halfway, five to go, checkered. Ordinary race-action commentary does not get track context.
	/// </summary>
	private bool ShouldAllowTrackMention( Simulator sim, CommentaryOpportunity? opportunity = null )
	{
		var sessionState = sim.SessionState;
		var lapsRemaining = sim.SessionLapsRemainEx;

		// Green flag / race start events bypass milestone tracking
		if ( opportunity != null )
		{
			var leadEventType = opportunity.Events.Count > 0 ? opportunity.Events[ 0 ].EventType : RaceEventType.Unknown;

			if ( leadEventType is RaceEventType.GreenFlag or RaceEventType.SessionStart )
			{
				return true;
			}
		}

		return _factCooldowns.IsTrackMilestoneEligible( sessionState, lapsRemaining );
	}

	/// <summary>
	/// Returns <c>true</c> if the current moment is appropriate for weather/track-condition
	/// context in the AI prompt. Delegates to the milestone-based eligibility check.
	/// </summary>
	private bool ShouldAllowWeatherMention( Simulator sim )
	{
		var sessionState = sim.SessionState;
		var lapsRemaining = sim.SessionLapsRemainEx;

		var weatherSnapshot = new CommentaryFactCooldowns.WeatherSnapshot
		{
			DeclaredWet = sim.WeatherDeclaredWet,
			TrackWetness = sim.TrackWetness,
			Precipitation = sim.Precipitation,
			AirTemp = sim.AirTemp,
			TrackTemp = sim.TrackTempCrew
		};

		return _factCooldowns.IsWeatherMilestoneEligible( sessionState, lapsRemaining, weatherSnapshot );
	}

	// ════════════════════════════════════════════════════════════════════
	// Session-context helpers
	// ════════════════════════════════════════════════════════════════════

	private static string BuildSessionPhase( Simulator sim )
	{
		return sim.SessionState switch
		{
			IRacingSdkEnum.SessionState.Racing => "Racing",
			IRacingSdkEnum.SessionState.GetInCar => "Pre-race",
			IRacingSdkEnum.SessionState.Warmup => "Warmup",
			IRacingSdkEnum.SessionState.ParadeLaps => "Pace laps",
			IRacingSdkEnum.SessionState.CoolDown => "Cooldown",
			IRacingSdkEnum.SessionState.Checkered => "Checkered",
			_ => string.Empty
		};
	}

	private static string BuildFlagState( Simulator sim )
	{
		var flags = sim.SessionFlags;

		if ( ( flags & ( IRacingSdkEnum.Flags.Caution | IRacingSdkEnum.Flags.CautionWaving ) ) != 0 )
		{
			return "Yellow";
		}

		if ( ( flags & IRacingSdkEnum.Flags.Checkered ) != 0 )
		{
			return "Checkered";
		}

		if ( ( flags & IRacingSdkEnum.Flags.White ) != 0 )
		{
			return "White";
		}

		if ( ( flags & ( IRacingSdkEnum.Flags.Green | IRacingSdkEnum.Flags.StartGo ) ) != 0 )
		{
			return "Green";
		}

		return string.Empty;
	}

	private static string BuildWeatherSummary( Simulator sim )
	{
		var weatherParts = new List<string>();

		if ( sim.WeatherDeclaredWet )
		{
			weatherParts.Add( "Wet" );
		}
		else if ( sim.TrackWetness > 0 )
		{
			weatherParts.Add( "Damp" );
		}

		if ( sim.AirTemp > 0f )
		{
			weatherParts.Add( $"Air {sim.AirTemp:F0}°C" );
		}

		if ( sim.TrackTempCrew > 0f )
		{
			weatherParts.Add( $"Track {sim.TrackTempCrew:F0}°C" );
		}

		return weatherParts.Count > 0 ? string.Join( ", ", weatherParts ) : string.Empty;
	}

	/// <summary>
	/// Returns <c>true</c> if any car involved in the opportunity overlaps with the focus target's cars.
	/// </summary>
	private static bool DoCarSetsOverlap( CommentaryOpportunity opportunity, BroadcastFocusTarget focusTarget )
	{
		foreach ( var raceEvent in opportunity.Events )
		{
			if ( raceEvent.PrimaryCarIdx.HasValue && raceEvent.PrimaryCarIdx == focusTarget.PrimaryCarIdx )
			{
				return true;
			}

			if ( raceEvent.PrimaryCarIdx.HasValue && raceEvent.PrimaryCarIdx == focusTarget.SecondaryCarIdx )
			{
				return true;
			}

			if ( raceEvent.SecondaryCarIdx.HasValue && raceEvent.SecondaryCarIdx == focusTarget.PrimaryCarIdx )
			{
				return true;
			}

			if ( raceEvent.SecondaryCarIdx.HasValue && raceEvent.SecondaryCarIdx == focusTarget.SecondaryCarIdx )
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Generates a synthetic race event for testing the commentary pipeline.
	/// </summary>
	public static RaceEvent CreateTestEvent( RaceEventType eventType, string driverName = "Test Driver", string summary = "" )
	{
		return new RaceEvent
		{
			EventType = eventType,
			Priority = eventType switch
			{
				RaceEventType.YellowFlag => CommentaryPriority.Critical,
				RaceEventType.CheckeredFlag => CommentaryPriority.Critical,
				RaceEventType.WhiteFlag => CommentaryPriority.Important,
				RaceEventType.Overtake => CommentaryPriority.Important,
				RaceEventType.BattleIntensified => CommentaryPriority.Flavor,
				_ => CommentaryPriority.Flavor
			},
			PrimaryDriverName = driverName,
			Summary = string.IsNullOrWhiteSpace( summary ) ? $"{eventType} event for {driverName}" : summary
		};
	}

	/// <summary>
	/// Creates a commentary-driven broadcast focus hold based on the last dispatched opportunity.
	/// </summary>
	private void SetCommentaryFocusHoldFromResult( App app, CommentaryResult result )
	{
		if ( !_lastOpportunityPrimaryCarIdx.HasValue )
		{
			return;
		}

		var reason = MapEventTypeToFocusReason( _lastOpportunityEventType );

		var focusTarget = new BroadcastFocusTarget
		{
			Reason = reason,
			Priority = BroadcastFocusPriority.High,
			PrimaryCarIdx = _lastOpportunityPrimaryCarIdx,
			SecondaryCarIdx = _lastOpportunitySecondaryCarIdx,
			PrimaryDriverName = _lastOpportunityPrimaryDriverName,
			SecondaryDriverName = _lastOpportunitySecondaryDriverName,
			Summary = $"Commentary hold: {_lastOpportunitySummary}",
			HoldMilliseconds = 30000
		};

		app.BroadcastDirector.SetCommentaryFocusHold( focusTarget );

		app.Logger.WriteLine( $"[Commentary] Focus hold set: reason={reason}, primary={_lastOpportunityPrimaryDriverName}, secondary={_lastOpportunitySecondaryDriverName}" );
	}

	private static BroadcastFocusReason MapEventTypeToFocusReason( RaceEventType eventType )
	{
		return eventType switch
		{
			RaceEventType.Overtake => BroadcastFocusReason.Overtake,
			RaceEventType.BattleStarted => BroadcastFocusReason.Battle,
			RaceEventType.BattleIntensified => BroadcastFocusReason.Battle,
			RaceEventType.GapClosing => BroadcastFocusReason.Battle,
			RaceEventType.LeaderChange => BroadcastFocusReason.LeaderChange,
			RaceEventType.YellowFlag => BroadcastFocusReason.Incident,
			RaceEventType.Incident => BroadcastFocusReason.Incident,
			RaceEventType.OffTrack => BroadcastFocusReason.Incident,
			RaceEventType.Spin => BroadcastFocusReason.Incident,
			RaceEventType.WhiteFlag => BroadcastFocusReason.WhiteFlag,
			RaceEventType.CheckeredFlag => BroadcastFocusReason.Checkered,
			RaceEventType.PitIn => BroadcastFocusReason.PitSequence,
			RaceEventType.PitOut => BroadcastFocusReason.PitSequence,
			RaceEventType.FastestLap => BroadcastFocusReason.FastestLap,
			RaceEventType.PersonalBest => BroadcastFocusReason.FastestLap,
			RaceEventType.GreenFlag => BroadcastFocusReason.Restart,
			RaceEventType.StrategyNote => BroadcastFocusReason.Strategy,
			_ => BroadcastFocusReason.Unknown
		};
	}
}
