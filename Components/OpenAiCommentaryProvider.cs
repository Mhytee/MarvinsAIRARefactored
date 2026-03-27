
using System.Net.Http;
using System.Text;
using System.Text.Json;

using MarvinsAIRARefactored.Classes;

namespace MarvinsAIRARefactored.Components;

/// <summary>
/// Calls the OpenAI API to generate commentary lines from race event context.
/// Uses the user's own API key (BYOK). Falls back cleanly when AI is disabled
/// or the API key is missing.
/// </summary>
public sealed class OpenAiCommentaryProvider : IDisposable
{
	private const string OpenAiEndpoint = "https://api.openai.com/v1/responses";

	private readonly HttpClient _httpClient = new()
	{
		Timeout = TimeSpan.FromSeconds( 15 )
	};

	private static readonly JsonSerializerOptions _jsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true
	};

	public void Dispose()
	{
		_httpClient.Dispose();
	}

	// TODO: Consider switching to structured JSON output (response_format / json_schema) for more
	// reliable parsing, emotion tags, and multi-line responses once the prompt stabilises.

	public async Task<CommentaryResult> GenerateAsync( CommentaryRequestContext context, CancellationToken cancellationToken = default )
	{
		var app = App.Instance!;
		var settings = DataContext.DataContext.Instance.Settings;

		if ( !settings.CommentaryAiEnabled )
		{
			return CommentaryResult.Failed( "AI commentary is disabled.", context.Mode );
		}

		var apiKey = settings.CommentaryOpenAiApiKey;

		if ( string.IsNullOrWhiteSpace( apiKey ) )
		{
			return CommentaryResult.Failed( "OpenAI API key is not configured.", context.Mode );
		}

		var model = string.IsNullOrWhiteSpace( settings.CommentaryModel ) ? "gpt-5-nano" : settings.CommentaryModel;
		var systemPrompt = string.IsNullOrWhiteSpace( settings.CommentarySystemPrompt )
			? "You are a live TV motorsport commentator. Respond with one short factual line. Do not invent facts not present in the input."
			: settings.CommentarySystemPrompt;

		var maxWords = (int) Math.Clamp( settings.CommentaryMaxWords, 5, 100 );

		var userPrompt = BuildUserPrompt( context, maxWords );

		app.Logger.WriteLine( $"[OpenAiCommentaryProvider] Sending request to model '{model}'..." );

		try
		{
			var requestBody = new
			{
				model,
				input = new object[]
				{
					new { role = "system", content = systemPrompt },
					new { role = "user", content = userPrompt }
				},
				text = new
				{
					format = new { type = "text" }
				}
			};

			var jsonPayload = JsonSerializer.Serialize( requestBody, _jsonOptions );

			using var request = new HttpRequestMessage( HttpMethod.Post, OpenAiEndpoint );
			request.Headers.Add( "Authorization", $"Bearer {apiKey}" );
			request.Content = new StringContent( jsonPayload, Encoding.UTF8, "application/json" );

			using var response = await _httpClient.SendAsync( request, cancellationToken );

			var responseBody = await response.Content.ReadAsStringAsync( cancellationToken );

			if ( !response.IsSuccessStatusCode )
			{
				var statusCode = (int) response.StatusCode;
				app.Logger.WriteLine( $"[OpenAiCommentaryProvider] API returned HTTP {statusCode}." );

				return CommentaryResult.Failed( $"OpenAI API error: HTTP {statusCode}", context.Mode );
			}

			var line = ParseResponseLine( responseBody );

			if ( string.IsNullOrWhiteSpace( line ) )
			{
				app.Logger.WriteLine( "[OpenAiCommentaryProvider] Empty or unparseable response." );
				return CommentaryResult.Failed( "Empty response from OpenAI.", context.Mode );
			}

			app.Logger.WriteLine( $"[OpenAiCommentaryProvider] Generated line: {line}" );

			var priority = context.Events.Count > 0 ? context.Events[ 0 ].Priority : CommentaryPriority.Flavor;

			return CommentaryResult.Ok( line, context.Mode, priority );
		}
		catch ( OperationCanceledException )
		{
			return CommentaryResult.Failed( "Request was cancelled.", context.Mode );
		}
		catch ( HttpRequestException httpException )
		{
			app.Logger.WriteLine( $"[OpenAiCommentaryProvider] HTTP error: {httpException.Message}" );
			return CommentaryResult.Failed( $"HTTP error: {httpException.Message}", context.Mode );
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[OpenAiCommentaryProvider] Unexpected error: {exception.Message}" );
			return CommentaryResult.Failed( $"Unexpected error: {exception.Message}", context.Mode );
		}
	}

	private static string BuildUserPrompt( CommentaryRequestContext context, int maxWords )
	{
		var promptBuilder = new StringBuilder();

		promptBuilder.AppendLine( $"Mode: {context.Mode}" );

		if ( context.AllowTrackMention && !string.IsNullOrWhiteSpace( context.TrackName ) )
		{
			var trackLine = context.TrackName;

			if ( !string.IsNullOrWhiteSpace( context.TrackConfig ) )
			{
				trackLine += $" ({context.TrackConfig})";
			}

			promptBuilder.AppendLine( $"Track: {trackLine}" );
		}

		if ( !string.IsNullOrWhiteSpace( context.SessionPhase ) )
		{
			promptBuilder.AppendLine( $"Session phase: {context.SessionPhase}" );
		}

		if ( !string.IsNullOrWhiteSpace( context.FlagState ) )
		{
			promptBuilder.AppendLine( $"Flag: {context.FlagState}" );
		}

		if ( context.SessionLapsRemain.HasValue )
		{
			promptBuilder.AppendLine( $"Laps remaining: {context.SessionLapsRemain.Value}" );

			if ( context.LapsRemainingMentionedRecently )
			{
				promptBuilder.AppendLine( "Laps remaining was mentioned recently — avoid repeating it unless this is the final 3 laps." );
			}
		}
		else if ( context.SessionTimeRemain.HasValue && context.SessionTimeRemain.Value < 86400 )
		{
			var remainMinutes = (int) ( context.SessionTimeRemain.Value / 60.0 );
			promptBuilder.AppendLine( $"Time remaining: ~{remainMinutes} min" );
		}

		if ( context.AllowWeatherMention && !string.IsNullOrWhiteSpace( context.WeatherSummary ) )
		{
			promptBuilder.AppendLine( $"Weather: {context.WeatherSummary}" );

			if ( context.WeatherMentionedRecently )
			{
				promptBuilder.AppendLine( "Weather was mentioned recently — avoid repeating weather or track conditions unless something changed." );
			}
		}

		if ( context.CurrentLap.HasValue )
		{
			promptBuilder.AppendLine( $"Lap: {context.CurrentLap.Value}" );
		}

		if ( !string.IsNullOrWhiteSpace( context.FocusDriverName ) )
		{
			promptBuilder.AppendLine( $"Focus driver: {context.FocusDriverName}" );
		}

		if ( !string.IsNullOrWhiteSpace( context.LocationLabel ) )
		{
			promptBuilder.AppendLine( $"Location: {context.LocationLabel}" );
		}

		// Broadcast focus hint
		if ( !string.IsNullOrWhiteSpace( context.BroadcastFocusSummary ) )
		{
			var focusLine = $"Broadcast focus: {context.BroadcastFocusSummary}";

			if ( context.FocusMatchesEvent )
			{
				focusLine += " (matches current event)";
			}

			promptBuilder.AppendLine( focusLine );
		}

		if ( context.Events.Count > 0 )
		{
			promptBuilder.AppendLine( "Events:" );

			foreach ( var raceEvent in context.Events )
			{
				var eventLine = $"  - {raceEvent.EventType}: {raceEvent.Summary}";

				if ( !string.IsNullOrWhiteSpace( raceEvent.PrimaryDriverName ) )
				{
					eventLine += $" (driver: {raceEvent.PrimaryDriverName})";
				}

				eventLine += FormatEventMetadata( raceEvent );

				promptBuilder.AppendLine( eventLine );
			}
		}

		if ( context.RecentSpokenLines.Count > 0 )
		{
			promptBuilder.AppendLine( "Recent commentary (avoid repeating wording or structure):" );

			foreach ( var spokenLine in context.RecentSpokenLines )
			{
				promptBuilder.AppendLine( $"  - \"{spokenLine}\"" );
			}

			promptBuilder.AppendLine( "Use fresh phrasing. Do not repeat wording or sentence structure from the lines above." );
		}

		if ( context.StyleHints.Count > 0 )
		{
			promptBuilder.AppendLine( $"Style hints: {string.Join( ", ", context.StyleHints )}" );
		}

		// Quiet-period fill instructions
		if ( context.IsQuietPeriodFill )
		{
			promptBuilder.AppendLine( "This is a quiet moment — provide a short color-commentary observation, not breaking news." );
			promptBuilder.AppendLine( "Keep it brief and factual. Do not invent drama." );
		}

		// Pre-race intro scene-setting instructions
		if ( context.IsPreRaceIntro )
		{
			promptBuilder.AppendLine( "This is a pre-race scene-setting moment during pace laps. Set the scene like a TV motorsport broadcast." );
			promptBuilder.AppendLine( "Keep it short and broadcast-style. Do not invent results or predictions." );

			if ( !string.IsNullOrWhiteSpace( context.GridSummary ) )
			{
				promptBuilder.AppendLine( $"Grid: {context.GridSummary}" );
			}
		}

		if ( context.SecondsSinceLastCommentary.HasValue && context.SecondsSinceLastCommentary.Value > 10.0 )
		{
			promptBuilder.AppendLine( $"Seconds since last commentary: {context.SecondsSinceLastCommentary.Value:F0}" );
		}

		promptBuilder.AppendLine( $"Max words: {maxWords}" );
		promptBuilder.AppendLine( "Respond with exactly one short commentary line. No quotes. No explanation." );

		return promptBuilder.ToString();
	}

	/// <summary>
	/// Renders compact metadata annotations for a race event in the AI prompt.
	/// </summary>
	private static string FormatEventMetadata( RaceEvent raceEvent )
	{
		if ( raceEvent.Metadata == null || raceEvent.Metadata.Count == 0 )
		{
			return string.Empty;
		}

		var meta = raceEvent.Metadata;
		var parts = new List<string>();

		// Position change: "P7 → P6" or "class P3 → class P2"
		if ( meta.TryGetValue( "OldPosition", out var oldPos ) && meta.TryGetValue( "NewPosition", out var newPos ) )
		{
			var isClass = meta.TryGetValue( "PositionType", out var posType ) && posType == "Class";
			var prefix = isClass ? "class " : "";
			parts.Add( $"{prefix}P{oldPos} → {prefix}P{newPos}" );
		}
		else if ( meta.TryGetValue( "PositionType", out var posTypeOnly ) && posTypeOnly == "Class" )
		{
			parts.Add( "class position" );
		}

		// Lap time
		if ( meta.TryGetValue( "LapTime", out var lapTime ) )
		{
			var lapTag = lapTime;

			if ( meta.TryGetValue( "LapNumber", out var lapNum ) )
			{
				lapTag += $" on lap {lapNum}";
			}

			parts.Add( lapTag );
		}

		// Battle gap — prefer human-friendly phrase
		if ( meta.TryGetValue( "GapPhrase", out var gapPhrase ) )
		{
			parts.Add( gapPhrase );
		}
		else if ( meta.TryGetValue( "GapMeters", out var gapM ) )
		{
			parts.Add( $"gap {gapM}m" );
		}
		else if ( meta.TryGetValue( "GapSeconds", out var gap ) )
		{
			parts.Add( $"gap {gap}s" );
		}

		return parts.Count > 0 ? $" [{string.Join( ", ", parts )}]" : string.Empty;
	}

	/// <summary>
	/// Parses the OpenAI Responses API response to extract the generated text.
	/// Structured to handle the Responses-style response format, with fallback
	/// to plain text extraction for resilience.
	/// </summary>
	private static string? ParseResponseLine( string responseBody )
	{
		try
		{
			using var document = JsonDocument.Parse( responseBody );
			var root = document.RootElement;

			// Responses API format: output[0].content[0].text
			if ( root.TryGetProperty( "output", out var outputArray ) && outputArray.ValueKind == JsonValueKind.Array )
			{
				foreach ( var outputItem in outputArray.EnumerateArray() )
				{
					if ( outputItem.TryGetProperty( "content", out var contentArray ) && contentArray.ValueKind == JsonValueKind.Array )
					{
						foreach ( var contentItem in contentArray.EnumerateArray() )
						{
							if ( contentItem.TryGetProperty( "text", out var textElement ) )
							{
								var text = textElement.GetString()?.Trim();

								if ( !string.IsNullOrWhiteSpace( text ) )
								{
									return CleanLine( text );
								}
							}
						}
					}
				}
			}

			// Fallback: Chat Completions format — choices[0].message.content
			if ( root.TryGetProperty( "choices", out var choicesArray ) && choicesArray.ValueKind == JsonValueKind.Array )
			{
				foreach ( var choice in choicesArray.EnumerateArray() )
				{
					if ( choice.TryGetProperty( "message", out var messageElement ) &&
						 messageElement.TryGetProperty( "content", out var contentElement ) )
					{
						var text = contentElement.GetString()?.Trim();

						if ( !string.IsNullOrWhiteSpace( text ) )
						{
							return CleanLine( text );
						}
					}
				}
			}
		}
		catch
		{
			// If JSON parsing fails entirely, return null.
		}

		return null;
	}

	/// <summary>
	/// Strips surrounding quotes and trims whitespace from the AI response line.
	/// </summary>
	private static string CleanLine( string line )
	{
		line = line.Trim();

		if ( line.Length >= 2 && line[ 0 ] == '"' && line[ ^1 ] == '"' )
		{
			line = line[ 1..^1 ].Trim();
		}

		return line;
	}
}
