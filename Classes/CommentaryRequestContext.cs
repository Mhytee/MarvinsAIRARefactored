
namespace MarvinsAIRARefactored.Classes;

public sealed class CommentaryRequestContext
{
	public CommentaryMode Mode { get; init; } = CommentaryMode.PlayByPlay;
	public string SessionPhase { get; init; } = string.Empty;
	public string FlagState { get; init; } = string.Empty;
	public int? CurrentLap { get; init; }
	public string FocusDriverName { get; init; } = string.Empty;
	public string LocationLabel { get; init; } = string.Empty;
	public IReadOnlyList<RaceEvent> Events { get; init; } = [];
	public IReadOnlyList<string> RecentLines { get; init; } = [];
	public IReadOnlyList<string> StyleHints { get; init; } = [];
	public int MaxWords { get; init; } = 22;
	public bool TtsBusy { get; init; }

	// session context
	public double? SessionTimeRemain { get; init; }
	public int? SessionLapsRemain { get; init; }
	public string TrackName { get; init; } = string.Empty;
	public string TrackConfig { get; init; } = string.Empty;
	public string WeatherSummary { get; init; } = string.Empty;

	// prompt-eligibility flags — control whether the AI is given track/weather context
	public bool AllowTrackMention { get; init; }
	public bool AllowWeatherMention { get; init; }

	// broadcast focus hints
	public string? BroadcastFocusSummary { get; init; }
	public string? BroadcastFocusReason { get; init; }
	public bool FocusMatchesEvent { get; init; }

	// pacing context
	public bool IsQuietPeriodFill { get; init; }
	public bool IsPreRaceIntro { get; init; }
	public double? SecondsSinceLastCommentary { get; init; }

	// fact-cooldown hints
	public bool WeatherMentionedRecently { get; init; }
	public bool LapsRemainingMentionedRecently { get; init; }
	public string GridSummary { get; init; } = string.Empty;

	// anti-repetition — the last few actual spoken lines
	public IReadOnlyList<string> RecentSpokenLines { get; init; } = [];
}
