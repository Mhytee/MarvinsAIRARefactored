
using System.Windows;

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

		AppendDiagnostics( "Starting runtime install..." );

		SetInstallButtonsEnabled( false );

		var progress = new Progress<Classes.TtsInstallProgress>( report =>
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

		var startTask = app.TextToSpeech.StartServiceAsync();

		RefreshStatusDisplay();

		await System.Windows.Threading.Dispatcher.Yield( System.Windows.Threading.DispatcherPriority.Render );

		await startTask;

		RefreshStatusDisplay();
	}

	private async void StopService_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var app = App.Instance!;

		AppendDiagnostics( "Stopping service..." );

		await app.TextToSpeech.StopServiceAsync();

		RefreshStatusDisplay();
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

		AppendDiagnostics( $"Sending test speak: \"{testPhrase}\"" );

		await app.TextToSpeech.TestSpeakAsync( testPhrase );

		RefreshStatusDisplay();
	}

	#endregion

	#region Logic

	public void RefreshStatusDisplay()
	{
		var app = App.Instance!;

		var tts = app.TextToSpeech;

		tts.RuntimeManager.RefreshStatus();

		ServiceStatus_TextBlock.Text = tts.DisplayedServiceStatus.ToString();

		LastError_TextBlock.Text = tts.LastError;

		var lastHealthCheck = tts.LastHealthCheckTime;
		Watchdog_TextBlock.Text = lastHealthCheck.HasValue ? $"Last OK: {lastHealthCheck.Value:HH:mm:ss}" : "Idle";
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
		RemoveRuntime_MairaButton.IsEnabled = enabled;
	}

	#endregion
}
