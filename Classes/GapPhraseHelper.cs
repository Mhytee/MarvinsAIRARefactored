
namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Converts numeric gap values into human-friendly phrases for spoken commentary.
/// </summary>
public static class GapPhraseHelper
{
	// Simple rotating counter for phrase variety across consecutive calls.
	private static int _phraseCounter;

	/// <summary>
	/// Returns a human-style approximate phrase for a gap in seconds.
	/// Rotates between several alternatives per bucket for variety.
	/// Returns <c>null</c> if the gap is not meaningful.
	/// </summary>
	public static string? Humanize( float gapSeconds )
	{
		var counter = _phraseCounter++;

		if ( gapSeconds < 0.10f )
		{
			string[] options = [ "just a hair behind", "right on the bumper", "practically side by side" ];
			return options[ counter % options.Length ];
		}

		if ( gapSeconds < 0.20f )
		{
			string[] options = [ "about a tenth back", "barely a car length behind", "just a tenth off" ];
			return options[ counter % options.Length ];
		}

		if ( gapSeconds < 0.35f )
		{
			string[] options = [ "about a quarter of a second back", "within a few tenths", "a quarter second adrift" ];
			return options[ counter % options.Length ];
		}

		if ( gapSeconds < 0.65f )
		{
			string[] options = [ "about half a second back", "half a tick behind", "within striking distance" ];
			return options[ counter % options.Length ];
		}

		if ( gapSeconds < 0.90f )
		{
			string[] options = [ "under a second back", "less than a second behind", "closing to under a second" ];
			return options[ counter % options.Length ];
		}

		if ( gapSeconds < 1.25f )
		{
			string[] options = [ "about a second back", "hovering around a second behind", "roughly a second adrift" ];
			return options[ counter % options.Length ];
		}

		if ( gapSeconds < 1.75f )
		{
			string[] options = [ "about a second and a half back", "a second and change behind", "around one and a half seconds off" ];
			return options[ counter % options.Length ];
		}

		if ( gapSeconds < 2.50f )
		{
			string[] options = [ "a couple of seconds back", "roughly two seconds behind", "about two ticks adrift" ];
			return options[ counter % options.Length ];
		}

		if ( gapSeconds < 3.50f )
		{
			string[] options = [ "about three seconds back", "around three seconds adrift", "three seconds or so behind" ];
			return options[ counter % options.Length ];
		}

		if ( gapSeconds < 5.00f )
		{
			string[] options = [ "a few seconds back", "several seconds behind", "a handful of seconds off" ];
			return options[ counter % options.Length ];
		}

			return $"around {gapSeconds:F0} seconds back";
			}

			/// <summary>
			/// Returns a human-style proximity phrase based on a gap in meters.
			/// Designed for close-racing / battle commentary where physical distance
			/// is more meaningful than lap-time gaps.
			/// Returns <c>null</c> if the gap is too large for meaningful phrasing.
			/// </summary>
			public static string? HumanizeMeters( double gapMeters )
			{
				var counter = _phraseCounter++;

				if ( gapMeters <= 5.0 )
				{
					string[] options = [ "side by side", "door to door", "wheel to wheel" ];
					return options[ counter % options.Length ];
				}

				if ( gapMeters <= 10.0 )
				{
					string[] options = [ "right on the rear bumper", "within a car length", "tucked right behind" ];
					return options[ counter % options.Length ];
				}

				if ( gapMeters <= 20.0 )
				{
					string[] options = [ "just a few car lengths back", "right in the tow", "closing right up" ];
					return options[ counter % options.Length ];
				}

				if ( gapMeters <= 30.0 )
				{
					string[] options = [ "within striking distance", "lurking right behind", "keeping the pressure on" ];
					return options[ counter % options.Length ];
				}

				return null;
			}
		}
