
namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Provides simple template-based commentary lines as a fallback
/// when AI commentary is unavailable or disabled.
/// </summary>
public static class TemplateCommentaryHelper
{
	private static readonly Random _random = new();

	public static CommentaryResult Generate( CommentaryOpportunity opportunity )
	{
		if ( opportunity.Events.Count == 0 )
		{
			return CommentaryResult.Failed( "No events in opportunity." );
		}

		var primaryEvent = opportunity.Events[ 0 ];
		var line = BuildLine( primaryEvent );

		if ( string.IsNullOrWhiteSpace( line ) )
		{
			return CommentaryResult.Failed( $"No template for event type {primaryEvent.EventType}." );
		}

		return CommentaryResult.Ok( line, opportunity.Mode, opportunity.Priority );
	}

	private static string? BuildLine( RaceEvent raceEvent )
	{
		var driver = string.IsNullOrWhiteSpace( raceEvent.PrimaryDriverName ) ? "A driver" : raceEvent.PrimaryDriverName;
		var secondaryDriver = string.IsNullOrWhiteSpace( raceEvent.SecondaryDriverName ) ? "another driver" : raceEvent.SecondaryDriverName;

		return raceEvent.EventType switch
		{
			RaceEventType.YellowFlag => Pick(
				"Yellow flag is out.",
				"Caution on track. Yellow flag.",
				"We have a yellow flag situation." ),

			RaceEventType.GreenFlag => Pick(
				"Back to green.",
				"Green flag! We're racing again.",
				"The green flag waves." ),

			RaceEventType.WhiteFlag => Pick(
				"White flag. One lap to go.",
				"Last lap! White flag is out.",
				"One more lap to settle this." ),

			RaceEventType.CheckeredFlag => Pick(
				"Checkered flag! That's the race.",
				"And that's it! Checkered flag is out.",
				"The checkered flag waves. Race over." ),

			RaceEventType.Overtake => Pick(
				$"{driver} takes the position.",
				$"{driver} makes the pass on {secondaryDriver}.",
				$"Position change! {driver} moves ahead." ),

			RaceEventType.BattleStarted => Pick(
				$"{driver} and {secondaryDriver} are battling it out.",
				$"A battle is brewing between {driver} and {secondaryDriver}." ),

			RaceEventType.BattleIntensified => Pick(
				$"{driver} is applying the pressure.",
				$"The battle is heating up! {driver} is right there.",
				$"{driver} won't back down from this fight." ),

			RaceEventType.GapClosing => Pick(
				$"{driver} is closing in.",
				$"The gap is shrinking. {driver} is reeling them in." ),

			RaceEventType.PitIn => Pick(
				$"{driver} dives into the pits.",
				$"Pit stop for {driver}." ),

			RaceEventType.PitOut => Pick(
				$"{driver} is back on track.",
				$"{driver} exits the pits." ),

			RaceEventType.FastestLap => Pick(
				$"Fastest lap! {driver} sets the pace.",
				$"{driver} with the fastest lap of the race." ),

			RaceEventType.PersonalBest => Pick(
				$"Personal best for {driver}.",
				$"{driver} improves their time." ),

			RaceEventType.Incident => Pick(
				"Incident on track!",
				"We have contact!" ),

			RaceEventType.OffTrack => Pick(
				$"{driver} goes off track!",
				$"{driver} runs wide." ),

			RaceEventType.Spin => Pick(
				$"{driver} spins!",
				$"Spin for {driver}!" ),

			RaceEventType.LeaderChange => Pick(
				$"New leader! {driver} takes the lead.",
				$"{driver} is your new race leader." ),

			RaceEventType.StrategyNote => Pick(
				$"Interesting strategy call for {driver}.",
				$"Something to watch with {driver}'s strategy." ),

			RaceEventType.SessionStart => Pick(
				"And we are underway!",
				"The session is green. Let's go racing." ),

			_ => null
		};
	}

	private static string Pick( params string[] options )
	{
		return options[ _random.Next( options.Length ) ];
	}
}
