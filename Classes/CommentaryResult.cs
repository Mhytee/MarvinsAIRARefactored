
namespace MarvinsAIRARefactored.Classes;

public sealed class CommentaryResult
{
	public bool Success { get; init; }
	public string? Line { get; init; }
	public CommentaryMode Mode { get; init; }
	public CommentaryPriority Priority { get; init; }
	public string? FailureReason { get; init; }

	public static CommentaryResult Failed( string reason, CommentaryMode mode = CommentaryMode.PlayByPlay, CommentaryPriority priority = CommentaryPriority.Flavor )
	{
		return new CommentaryResult
		{
			Success = false,
			Line = null,
			Mode = mode,
			Priority = priority,
			FailureReason = reason
		};
	}

	public static CommentaryResult Ok( string line, CommentaryMode mode, CommentaryPriority priority )
	{
		return new CommentaryResult
		{
			Success = true,
			Line = line,
			Mode = mode,
			Priority = priority
		};
	}
}
