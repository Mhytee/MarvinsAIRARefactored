
using System.Windows;

using MarvinsAIRARefactored.Classes;

using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using UserControl = System.Windows.Controls.UserControl;

namespace MarvinsAIRARefactored.Pages;

public partial class TextToSpeechPage : UserControl
{
	public TextToSpeechPage()
	{
		InitializeComponent();

		Loaded += OnLoaded;
	}

	#region User Control Events

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		RefreshStatusDisplay();
	}

	private async void InstallRuntime_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var app = App.Instance!;

		var settings = MarvinsAIRARefactored.DataContext.DataContext.Instance.Settings;

		AppendDiagnostics( "Starting runtime install..." );

		SetInstallButtonsEnabled( false );

		var progress = new Progress<TtsInstallProgress>( report =>
		{
			Dispatcher.Invoke( () =>
			{
				InstallProgress_TextBlock.Text = $"[{report.Stage}] {report.Percent}% – {report.Message}";

				AppendDiagnostics( $"[{report.Stage}] {report.Percent}% - {report.Message}" );
			} );
		} );

		await app.TextToSpeech.InstallRuntimeAsync( progress );

		InstallProgress_TextBlock.Text = string.Empty;

		SetInstallButtonsEnabled( true );

		RefreshStatusDisplay();
	}

	private async void RepairRuntime_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var app = App.Instance!;

		var settings = MarvinsAIRARefactored.DataContext.DataContext.Instance.Settings;

		AppendDiagnostics( "Removing existing runtime for reinstall..." );

		SetInstallButtonsEnabled( false );

		await app.TextToSpeech.RemoveRuntimeAsync();

		AppendDiagnostics( "Starting fresh runtime install..." );

		var progress = new Progress<TtsInstallProgress>( report =>
		{
			Dispatcher.Invoke( () =>
			{
				InstallProgress_TextBlock.Text = $"[{report.Stage}] {report.Percent}% – {report.Message}";

				AppendDiagnostics( $"[{report.Stage}] {report.Percent}% - {report.Message}" );
			} );
		} );

		await app.TextToSpeech.InstallRuntimeAsync( progress );

		InstallProgress_TextBlock.Text = string.Empty;

		SetInstallButtonsEnabled( true );

		RefreshStatusDisplay();
	}

	private async void RemoveRuntime_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var app = App.Instance!;

		AppendDiagnostics( "Removing runtime..." );

		SetInstallButtonsEnabled( false );

		await app.TextToSpeech.RemoveRuntimeAsync();

		AppendDiagnostics( "Runtime removed." );

		SetInstallButtonsEnabled( true );

		RefreshStatusDisplay();
	}

	private async void StartService_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var app = App.Instance!;

		AppendDiagnostics( "Starting service..." );

		await app.TextToSpeech.StartServiceAsync();

		RefreshStatusDisplay();
	}

	private async void StopService_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var app = App.Instance!;

		AppendDiagnostics( "Stopping service..." );

		await app.TextToSpeech.StopServiceAsync();

		RefreshStatusDisplay();
	}

	private async void RestartService_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var app = App.Instance!;

		AppendDiagnostics( "Restarting service..." );

		await app.TextToSpeech.RestartServiceAsync();

		RefreshStatusDisplay();
	}

	private async void KillExistingService_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var app = App.Instance!;

		AppendDiagnostics( "Killing existing service..." );

		await app.TextToSpeech.KillExistingServiceAsync();

		RefreshStatusDisplay();
	}

	private void BrowseVoiceSample_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var dialog = new OpenFileDialog
		{
			Filter = "WAV files (*.wav)|*.wav|All files (*.*)|*.*",
			Title = "Select Voice Sample"
		};

		if ( dialog.ShowDialog() == true )
		{
			MarvinsAIRARefactored.DataContext.DataContext.Instance.Settings.TextToSpeechVoiceSamplePath = dialog.FileName;
		}
	}

	private async void TestSpeak_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var app = App.Instance!;

		var settings = MarvinsAIRARefactored.DataContext.DataContext.Instance.Settings;

		var testPhrase = settings.TextToSpeechTestPhrase;

		if ( string.IsNullOrWhiteSpace( testPhrase ) )
		{
			AppendDiagnostics( "No test phrase configured." );

			return;
		}

		var voiceSamplePath = string.IsNullOrWhiteSpace( settings.TextToSpeechVoiceSamplePath ) ? null : settings.TextToSpeechVoiceSamplePath;

		AppendDiagnostics( $"Sending test speak: \"{testPhrase}\"" );

		await app.TextToSpeech.TestSpeakAsync( testPhrase, voiceSamplePath, settings.TextToSpeechStreamChunkSize, settings.TextToSpeechTargetBufferAheadMs );

		RefreshStatusDisplay();
	}

	#endregion

	#region Logic

	public void RefreshStatusDisplay()
	{
		var app = App.Instance!;

		var tts = app.TextToSpeech;

		tts.RuntimeManager.RefreshStatus();

		RuntimeStatus_TextBlock.Text = tts.RuntimeStatus.ToString();
		ServiceStatus_TextBlock.Text = tts.ServiceStatus.ToString();
		ServiceUrl_TextBlock.Text = tts.RuntimeManager.LoadedManifest?.WebSocketUrl ?? "ws://localhost:18989";

		LastError_TextBlock.Text = tts.LastError;
	}

	private void AppendDiagnostics( string message )
	{
		var timestamp = DateTime.Now.ToString( "HH:mm:ss" );

		Diagnostics_TextBox.AppendText( $"[{timestamp}] {message}\r\n" );
		Diagnostics_TextBox.ScrollToEnd();
	}

	private void SetInstallButtonsEnabled( bool enabled )
	{
		InstallRuntime_MairaButton.IsEnabled = enabled;
		RepairRuntime_MairaButton.IsEnabled = enabled;
		RemoveRuntime_MairaButton.IsEnabled = enabled;
	}

	#endregion
}
