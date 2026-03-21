
namespace MarvinsAIRARefactored.Classes;

public sealed class CommentaryOpportunity
{
	public Guid OpportunityId { get; init; } = Guid.NewGuid();
	public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
	public CommentaryPriority Priority { get; init; } = CommentaryPriority.Flavor;
	public CommentaryMode Mode { get; init; } = CommentaryMode.PlayByPlay;
	public List<RaceEvent> Events { get; init; } = [];
	public string SuggestedLocationLabel { get; init; } = string.Empty;
	public int TtlMilliseconds { get; init; } = 5000;
	public bool AllowWhileTtsBusy { get; init; }

	public IReadOnlyList<RaceEvent> ReadOnlyEvents => Events;

	public bool IsExpired( DateTime utcNow )
	{
		return ( utcNow - CreatedUtc ).TotalMilliseconds > TtlMilliseconds;
	}

	/// <summary>
	/// Merges another event into this opportunity if they share compatible context.
	/// </summary>
	public void MergeEvent( RaceEvent raceEvent )
	{
		Events.Add( raceEvent );

		if ( raceEvent.Priority < Priority )
		{
			// Intentionally left empty — priority is init-only.
			// The opportunity keeps its original priority. The caller
			// should create a new opportunity if escalation is needed.
		}
	}
}
