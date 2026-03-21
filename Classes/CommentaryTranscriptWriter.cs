
using System.IO;

namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Writes commentary output to a dedicated transcript file separate from the main log.
/// Appends lines safely using a simple line-oriented text format.
/// File is stored alongside the main MAIRA log in the user's Documents folder.
/// </summary>
public sealed class CommentaryTranscriptWriter
{
	private readonly object _lock = new();
	private readonly string _filePath;

	public CommentaryTranscriptWriter()
	{
		_filePath = Path.Combine( App.DocumentsFolder, "CommentaryTranscript.log" );
	}

	/// <summary>
	/// Records a commentary line that was successfully spoken.
	/// </summary>
	public void RecordSpoken( string generatedLine, string spokenLine, string? focusSummary = null )
	{
		var timestamp = DateTime.Now.ToString( "yyyy-MM-dd HH:mm:ss.fff" );
		var sanitizedDiffers = !string.Equals( generatedLine, spokenLine, StringComparison.Ordinal );

		var line = $"[{timestamp}] SPOKEN: {generatedLine}";

		if ( sanitizedDiffers )
		{
			line += $" | SANITIZED: {spokenLine}";
		}

		if ( !string.IsNullOrWhiteSpace( focusSummary ) )
		{
			line += $" | FOCUS: {focusSummary}";
		}

		AppendLine( line );
	}

	/// <summary>
	/// Records a commentary line that was suppressed/skipped.
	/// </summary>
	public void RecordSuppressed( string generatedLine, string reason )
	{
		var timestamp = DateTime.Now.ToString( "yyyy-MM-dd HH:mm:ss.fff" );
		var line = $"[{timestamp}] SUPPRESSED ({reason}): {generatedLine}";

		AppendLine( line );
	}

	/// <summary>
	/// Records that no line was generated, with a reason.
	/// </summary>
	public void RecordSkipped( string reason )
	{
		var timestamp = DateTime.Now.ToString( "yyyy-MM-dd HH:mm:ss.fff" );
		var line = $"[{timestamp}] SKIPPED: {reason}";

		AppendLine( line );
	}

	/// <summary>
	/// Writes a separator/header when a new session begins.
	/// </summary>
	public void RecordSessionStart( string trackName, string sessionPhase )
	{
		var timestamp = DateTime.Now.ToString( "yyyy-MM-dd HH:mm:ss.fff" );

		AppendLine( string.Empty );
		AppendLine( $"══════════════════════════════════════════════════════════════" );
		AppendLine( $"[{timestamp}] SESSION: {trackName} — {sessionPhase}" );
		AppendLine( $"══════════════════════════════════════════════════════════════" );
	}

	private void AppendLine( string line )
	{
		lock ( _lock )
		{
			try
			{
				File.AppendAllText( _filePath, line + Environment.NewLine );
			}
			catch
			{
				// Don't crash the app over transcript file I/O.
			}
		}
	}
}
