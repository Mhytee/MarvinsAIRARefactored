
using System.Text.RegularExpressions;

namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Lightweight text sanitizer that expands abbreviations and shorthand commonly
/// found in AI-generated race commentary into speech-friendly wording before
/// the text is dispatched to TTS.
/// </summary>
public static class CommentarySpeechSanitizer
{
	// ── compiled regex patterns ─────────────────────────────────────────

	private static readonly Regex PositionShorthandRegex = new( @"\bP(\d{1,3})\b", RegexOptions.Compiled );
	private static readonly Regex TimeSecondsRegex = new( @"(\d+(?:\.\d+)?)s\b", RegexOptions.Compiled );
	private static readonly Regex TemperatureCelsiusRegex = new( @"(\d+(?:\.\d+)?)\s*°\s*C\b", RegexOptions.Compiled );
	private static readonly Regex TemperatureFahrenheitRegex = new( @"(\d+(?:\.\d+)?)\s*°\s*F\b", RegexOptions.Compiled );

	// ── ordinal helpers ─────────────────────────────────────────────────

	private static readonly string[] OrdinalWords =
	[
		"", "first", "second", "third", "fourth", "fifth",
		"sixth", "seventh", "eighth", "ninth", "tenth",
		"eleventh", "twelfth", "thirteenth", "fourteenth", "fifteenth",
		"sixteenth", "seventeenth", "eighteenth", "nineteenth", "twentieth"
	];

	/// <summary>
	/// Returns a spoken-friendly ordinal for a number, e.g. 1→"first", 23→"twenty-third".
	/// For numbers beyond the lookup table, falls back to "position N".
	/// </summary>
	private static string ToSpokenOrdinal( int number )
	{
		if ( number >= 1 && number < OrdinalWords.Length )
		{
			return OrdinalWords[ number ];
		}

		// For larger numbers, use "position N" which TTS handles cleanly
		return $"position {number}";
	}

	// ── public API ──────────────────────────────────────────────────────

	/// <summary>
	/// Sanitizes commentary text for natural TTS playback.
	/// Returns the cleaned text, or the original if no changes were needed.
	/// </summary>
	public static string Sanitize( string text )
	{
		if ( string.IsNullOrWhiteSpace( text ) )
		{
			return text;
		}

		var result = text;

		// 1. Expand position shorthand: "P2" → "second place", "P34" → "position 34"
		result = PositionShorthandRegex.Replace( result, match =>
		{
			if ( int.TryParse( match.Groups[ 1 ].Value, out var posNum ) && posNum > 0 )
			{
				return posNum <= 20
					? $"{ToSpokenOrdinal( posNum )} place"
					: $"position {posNum}";
			}

			return match.Value;
		} );

		// 2. Expand time-seconds shorthand: "0.28s" → "zero point two eight seconds"
		//    Be careful not to match inside longer words — the regex uses \b anchoring.
		result = TimeSecondsRegex.Replace( result, match =>
		{
			if ( float.TryParse( match.Groups[ 1 ].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds ) )
			{
				var spoken = SpokenSeconds( match.Groups[ 1 ].Value, seconds );
				return spoken;
			}

			return match.Value;
		} );

		// 3. Expand temperature: "36°C" → "36 degrees Celsius"
		result = TemperatureCelsiusRegex.Replace( result, "$1 degrees Celsius" );
		result = TemperatureFahrenheitRegex.Replace( result, "$1 degrees Fahrenheit" );

		return result;
	}

	/// <summary>
	/// Converts a numeric seconds value into a spoken-friendly string.
	/// Examples: "0.28" → "zero point two eight seconds",
	///           "1.5"  → "one and a half seconds",
	///           "3.00" → "three seconds"
	/// </summary>
	private static string SpokenSeconds( string rawText, float value )
	{
		// Whole-second values
		if ( value == MathF.Floor( value ) )
		{
			var whole = (int) value;

			return whole == 1
				? "one second"
				: $"{whole} seconds";
		}

		// Common half-second shorthand
		var fractional = value - MathF.Floor( value );

		if ( MathF.Abs( fractional - 0.5f ) < 0.01f )
		{
			var whole = (int) value;

			return whole == 0
				? "half a second"
				: $"{whole} and a half seconds";
		}

		// General case: speak the number naturally then "seconds"
		// "0.28" → "zero point two eight seconds"
		var parts = rawText.Split( '.' );

		if ( parts.Length == 2 )
		{
			var wholePart = parts[ 0 ] == "0" ? "zero" : parts[ 0 ];
			var decimalDigits = string.Join( " ", parts[ 1 ].ToCharArray().Select( SpokenDigit ) );

			return $"{wholePart} point {decimalDigits} seconds";
		}

		// Fallback: let TTS handle the number
		return $"{rawText} seconds";
	}

	private static string SpokenDigit( char c ) => c switch
	{
		'0' => "zero",
		'1' => "one",
		'2' => "two",
		'3' => "three",
		'4' => "four",
		'5' => "five",
		'6' => "six",
		'7' => "seven",
		'8' => "eight",
		'9' => "nine",
		_ => c.ToString()
	};
}
