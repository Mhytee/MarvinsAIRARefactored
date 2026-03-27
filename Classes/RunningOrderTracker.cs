
namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Lightweight real-time running-order helper. Computes per-car progress
/// from <c>CarIdxLap</c> + <c>CarIdxLapDistPct</c> and measures physical
/// distance in meters between adjacent cars using <c>TrackLength</c>.
/// </summary>
public static class RunningOrderTracker
{
	/// <summary>
	/// Progress snapshot for a single active car.
	/// </summary>
	public readonly record struct CarRaceProgress(
		int CarIdx,
		int Position,
		int Lap,
		float LapDistPct,
		double ProgressLaps,
		double DistanceMeters );

	/// <summary>
	/// Builds a sorted list of active cars ordered by descending progress (leader first).
	/// Returns an empty list if track length is unavailable.
	/// </summary>
	public static List<CarRaceProgress> BuildRunningOrder( Components.Simulator sim, Components.Drivers drivers )
	{
		var trackLengthMeters = sim.TrackLength * 1000.0;

		if ( trackLengthMeters <= 0.0 )
		{
			return [];
		}

		var entries = new List<CarRaceProgress>();

		for ( var carIdx = 0; carIdx < IRSDKSharper.IRacingSdkConst.MaxNumCars; carIdx++ )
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

			var lap = sim.CarIdxLap[ carIdx ];
			var lapDistPct = sim.CarIdxLapDistPct[ carIdx ];

			if ( lap < 0 || lapDistPct < 0f )
			{
				continue;
			}

			var progressLaps = lap + (double) lapDistPct;
			var distanceMeters = progressLaps * trackLengthMeters;

			entries.Add( new CarRaceProgress( carIdx, position, lap, lapDistPct, progressLaps, distanceMeters ) );
		}

		entries.Sort( ( a, b ) => b.ProgressLaps.CompareTo( a.ProgressLaps ) );

		return entries;
	}

	/// <summary>
	/// Returns the physical gap in meters between two adjacent cars in the
	/// running order (ahead minus behind). Returns <c>null</c> if the gap
	/// is negative or nonsensical.
	/// </summary>
	public static double? GapMeters( CarRaceProgress ahead, CarRaceProgress behind )
	{
		var gap = ahead.DistanceMeters - behind.DistanceMeters;

		return gap >= 0.0 ? gap : null;
	}
}
