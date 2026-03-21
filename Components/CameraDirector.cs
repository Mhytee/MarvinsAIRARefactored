
using IRSDKSharper;

namespace MarvinsAIRARefactored.Components;

/// <summary>
/// Lightweight first-pass camera director. While commentary TTS is actively
/// speaking, switches the iRacing camera to the broadcast focus primary driver.
/// Does not manage camera groups, shot timing, or scenic cameras.
/// </summary>
public sealed class CameraDirector
{
	private int? _lastSwitchedCarNumberRaw;

	public void Initialize()
	{
	}

	public void Update()
	{
		var app = App.Instance!;

		if ( !app.Simulator.IsConnected )
		{
			return;
		}

		// only drive camera while TTS is actively speaking

		if ( !app.TextToSpeech.IsBusy )
		{
			// TTS went idle — clear last target so the next speech triggers a fresh switch

			if ( _lastSwitchedCarNumberRaw != null )
			{
				app.Logger.WriteLine( "[CameraDirector] TTS idle, clearing last camera target" );

				_lastSwitchedCarNumberRaw = null;
			}

			return;
		}

		// get the current broadcast focus target

		var focusTarget = app.BroadcastDirector.GetCurrentFocusTarget();

		if ( focusTarget?.PrimaryCarIdx == null )
		{
			return;
		}

		// resolve carIdx to carNumberRaw via the SDK session info driver model

		var carNumberRaw = ResolveCarNumberRaw( app, focusTarget.PrimaryCarIdx.Value );

		if ( carNumberRaw == null )
		{
			return;
		}

		// anti-spam: only issue a switch when the target actually changed

		if ( carNumberRaw == _lastSwitchedCarNumberRaw )
		{
			return;
		}

		// switch camera to the commentary primary driver

		app.Simulator.IRSDK.CamSwitchNum( IRacingSdkEnum.CamSwitchMode.FocusAtDriver, carNumberRaw.Value, 0, 0 );

		app.Logger.WriteLine( $"[CameraDirector] Camera switch to carNumberRaw={carNumberRaw.Value} (carIdx={focusTarget.PrimaryCarIdx.Value}, driver={focusTarget.PrimaryDriverName})" );

		_lastSwitchedCarNumberRaw = carNumberRaw;
	}

	public void Reset()
	{
		_lastSwitchedCarNumberRaw = null;
	}

	/// <summary>
	/// Resolves a CarIdx to the iRacing carNumberRaw (int) needed by CamSwitchNum.
	/// Uses the SDK session info DriverModel directly.
	/// </summary>
	private static int? ResolveCarNumberRaw( App app, int carIdx )
	{
		var driverModel = app.Simulator.GetDriver( carIdx );

		if ( driverModel == null )
		{
			app.Logger.WriteLine( $"[CameraDirector] Could not resolve carIdx={carIdx} to a driver" );
			return null;
		}

		return driverModel.CarNumberRaw;
	}
}
