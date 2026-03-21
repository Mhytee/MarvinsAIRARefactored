
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;

using MarvinsAIRARefactored.Classes;

namespace MarvinsAIRARefactored.Components;

/// <summary>
/// App-level TTS orchestrator. Manages the XTTS runtime lifecycle:
///   1. Runtime install/validate/remove via <see cref="TtsRuntimeManager"/>
///   2. Service process start/stop (launches python/python.exe service/tts_service.py)
///   3. WebSocket communication via <see cref="TtsServiceClient"/>
///
/// The service process is started with:
///   FileName  = {RuntimeRoot}\python\python.exe
///   Arguments = "{RuntimeRoot}\service\tts_service.py"
///   WorkDir   = {RuntimeRoot}
/// </summary>
public sealed class TextToSpeech : IDisposable
{
	private const string DownloadURL = "https://mairapp.com/xtts/maira-xtts-bootstrap-v1.zip";
	private const int StreamChunkSize = 8;
	private const int TargetBufferAheadMs = 500;
	private const string DefaultVoiceSampleFileName = "announcer.wav";
	private const string CustomVoiceSampleFileName = "announcer_custom.wav";
	private const int WatchdogIntervalMs = 5000;
	private const int PingTimeoutMs = 3000;
	private const int ActiveSpeakStallTimeoutMs = 15000;

	private Process? _serviceProcess;
	private bool _isIntentionalDisconnect;
	private CancellationTokenSource? _watchdogCts;
	private Task? _watchdogTask;
	private bool _isAutoRestartInProgress;
	private bool _hasAttemptedAutoRestart;
	private bool _isSpeakActive;
	private DateTime _lastServiceActivityTime;

	public TtsRuntimeManager RuntimeManager { get; } = new();
	public TtsServiceClient ServiceClient { get; } = new();

	/// <summary>
	/// Indicates whether the XTTS service is actively generating/streaming audio.
	/// This clears when the service reports completion, even if audio playback
	/// is still in progress.
	/// </summary>
	public bool IsSpeakActive => _isSpeakActive;

	/// <summary>
	/// Broad busy signal: true while XTTS is generating <em>or</em> while
	/// XAudio2 is still playing queued TTS audio buffers. Use this to gate
	/// commentary dispatch and prevent self-interruption.
	/// </summary>
	public bool IsBusy => _isSpeakActive || App.Instance!.AudioManager.IsTtsAudioPlaying;

	public TtsServiceStatus ServiceStatus { get; private set; } = TtsServiceStatus.Installed;

	public TtsServiceStatus DisplayedServiceStatus
	{
		get
		{
			var runtimeStatus = RuntimeManager.RuntimeStatus;

			return runtimeStatus switch
			{
				TtsRuntimeStatus.NotInstalled => TtsServiceStatus.NotInstalled,
				TtsRuntimeStatus.Installing => TtsServiceStatus.Installing,
				TtsRuntimeStatus.Broken => TtsServiceStatus.Broken,
				TtsRuntimeStatus.Removing => TtsServiceStatus.Removing,
				TtsRuntimeStatus.Installed => ServiceStatus switch
				{
					TtsServiceStatus.Starting => TtsServiceStatus.Starting,
					TtsServiceStatus.Running => TtsServiceStatus.Running,
					TtsServiceStatus.Faulted => TtsServiceStatus.Faulted,
					TtsServiceStatus.Stopping => TtsServiceStatus.Stopping,
					TtsServiceStatus.Stopped => TtsServiceStatus.Stopped,
					_ => TtsServiceStatus.Installed,
				},
				_ => TtsServiceStatus.NotInstalled,
			};
		}
	}

	public string LastError { get; private set; } = string.Empty;
	public DateTime? LastHealthCheckTime { get; private set; }

	public TextToSpeech()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] Constructor >>>" );

		ServiceClient.Connected += () =>
		{
			ServiceStatus = TtsServiceStatus.Running;
			app.Logger.WriteLine( "[TextToSpeech] Service WebSocket connected." );
		};

		ServiceClient.Disconnected += () =>
		{
			_isSpeakActive = false;

			if ( _isIntentionalDisconnect || ServiceStatus == TtsServiceStatus.Stopping || ServiceStatus == TtsServiceStatus.Starting )
			{
				if ( ServiceStatus == TtsServiceStatus.Stopping )
				{
					ServiceStatus = TtsServiceStatus.Stopped;
					app.Logger.WriteLine( "[TextToSpeech] Service WebSocket disconnected intentionally during stop." );
				}
				else
				{
					app.Logger.WriteLine( "[TextToSpeech] Service WebSocket disconnected intentionally." );
				}

				return;
			}

			ServiceStatus = TtsServiceStatus.Faulted;
			app.Logger.WriteLine( "[TextToSpeech] Service WebSocket disconnected unexpectedly." );
		};

		ServiceClient.ErrorReceived += error =>
		{
			_isSpeakActive = false;
			_lastServiceActivityTime = DateTime.UtcNow;
			LastError = error;
			app.Logger.WriteLine( $"[TextToSpeech] Error received: {error}" );
		};

		ServiceClient.AudioChunkReceived += audioChunk =>
		{
			_lastServiceActivityTime = DateTime.UtcNow;

			try
			{
				app.AudioManager.PlayTtsAudio( audioChunk );
			}
			catch ( Exception exception )
			{
				app.Logger.WriteLine( $"[TextToSpeech] TTS chunk playback error: {exception.Message}" );
			}
		};

		ServiceClient.Completed += requestId =>
		{
			_isSpeakActive = false;
			_lastServiceActivityTime = DateTime.UtcNow;
			app.Logger.WriteLine( $"[TextToSpeech] Speak request completed: {requestId}" );
		};

		ServiceClient.StatusReceived += _ =>
		{
			_lastServiceActivityTime = DateTime.UtcNow;
		};

		ServiceClient.PongReceived += () =>
		{
			_lastServiceActivityTime = DateTime.UtcNow;
		};

		app.Logger.WriteLine( "[TextToSpeech] <<< Constructor" );
	}

	public void Dispose()
	{
		ShutdownForAppExit();
	}

	/// <summary>
	/// Synchronous best-effort shutdown for app-exit. Kills the service process,
	/// aborts the WebSocket connection, and cleans up without awaiting async operations.
	/// Designed to be called from <c>App_Exit</c> where reliability trumps grace.
	/// </summary>
	public void ShutdownForAppExit()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] ShutdownForAppExit >>>" );

		ServiceStatus = TtsServiceStatus.Stopping;
		_isIntentionalDisconnect = true;
		_isSpeakActive = false;

		StopWatchdog();

		ServiceClient.AbortAndDisposeConnection();

		if ( _serviceProcess != null )
		{
			try
			{
				if ( !_serviceProcess.HasExited )
				{
					app.Logger.WriteLine( $"[TextToSpeech] Killing service process (PID {_serviceProcess.Id}) for app exit..." );

					_serviceProcess.Kill( entireProcessTree: true );
					_serviceProcess.WaitForExit( 3000 );
				}
			}
			catch ( Exception exception )
			{
				app.Logger.WriteLine( $"[TextToSpeech] Error killing service process on exit: {exception.Message}" );
			}

			try { _serviceProcess.Dispose(); } catch { }
			_serviceProcess = null;
		}

		ServiceStatus = TtsServiceStatus.Stopped;
		LastError = string.Empty;

		app.Logger.WriteLine( "[TextToSpeech] <<< ShutdownForAppExit" );
	}

	public void Initialize()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] Initialize >>>" );

		RuntimeManager.RefreshStatus();

		app.Logger.WriteLine( $"[TextToSpeech] Runtime status: {RuntimeManager.RuntimeStatus}" );

		var settings = DataContext.DataContext.Instance.Settings;

		if ( settings.TextToSpeechAutoStartService && RuntimeManager.RuntimeStatus == TtsRuntimeStatus.Installed )
		{
			app.Logger.WriteLine( "[TextToSpeech] Auto-start is enabled. Starting service in background..." );

			_ = Task.Run( async () =>
			{
				try
				{
					await StartServiceAsync();

					app.Logger.WriteLine( $"[TextToSpeech] Auto-start completed (status: {ServiceStatus})." );
				}
				catch ( Exception exception )
				{
					app.Logger.WriteLine( $"[TextToSpeech] Auto-start failed: {exception.Message}" );
				}
			} );
		}
		else if ( settings.TextToSpeechAutoStartService )
		{
			app.Logger.WriteLine( "[TextToSpeech] Auto-start is enabled but runtime is not installed. Skipping." );
		}

		app.Logger.WriteLine( "[TextToSpeech] <<< Initialize" );
	}

	public async Task InstallRuntimeAsync( IProgress<TtsInstallProgress>? progress = null, CancellationToken cancellationToken = default )
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] InstallRuntimeAsync >>>" );

		try
		{
			await RuntimeManager.InstallRuntimeAsync( DownloadURL, progress, cancellationToken );

			LastError = string.Empty;

			app.Logger.WriteLine( "[TextToSpeech] Runtime install succeeded." );
		}
		catch ( Exception exception )
		{
			LastError = exception.Message;
			app.Logger.WriteLine( $"[TextToSpeech] Runtime install failed: {exception.Message}" );
		}

		app.Logger.WriteLine( "[TextToSpeech] <<< InstallRuntimeAsync" );
	}

	public async Task RemoveRuntimeAsync()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] RemoveRuntimeAsync >>>" );

		try
		{
			await StopServiceAsync();
			await KillOrphanedPythonProcessesAsync();
			await RuntimeManager.RemoveRuntimeAsync();

			app.Logger.WriteLine( "[TextToSpeech] Runtime removed." );
		}
		catch ( Exception exception )
		{
			LastError = exception.Message;
			app.Logger.WriteLine( $"[TextToSpeech] Runtime removal failed: {exception.Message}" );
		}

		app.Logger.WriteLine( "[TextToSpeech] <<< RemoveRuntimeAsync" );
	}

	/// <summary>
	/// Finds and kills any python.exe processes whose main module path
	/// starts with the runtime root directory. Waits briefly for Windows
	/// to release file handles after termination.
	/// </summary>
	private async Task KillOrphanedPythonProcessesAsync()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] KillOrphanedPythonProcessesAsync >>>" );

		var runtimeRoot = RuntimeManager.RuntimeRoot;
		var killed = false;

		foreach ( var process in Process.GetProcessesByName( "python" ) )
		{
			try
			{
				var processPath = process.MainModule?.FileName;

				if ( processPath != null && processPath.StartsWith( runtimeRoot, StringComparison.OrdinalIgnoreCase ) )
				{
					app.Logger.WriteLine( $"[TextToSpeech] Killing orphaned Python process (PID {process.Id}): {processPath}" );

					process.Kill( entireProcessTree: true );
					await process.WaitForExitAsync();

					killed = true;

					app.Logger.WriteLine( $"[TextToSpeech] Orphaned Python process (PID {process.Id}) killed." );
				}
			}
			catch ( Exception exception )
			{
				app.Logger.WriteLine( $"[TextToSpeech] Error inspecting/killing process: {exception.Message}" );
			}
			finally
			{
				process.Dispose();
			}
		}

		if ( killed )
		{
			// Give Windows time to release file handles after process termination.
			await Task.Delay( 1000 );
		}

		app.Logger.WriteLine( "[TextToSpeech] <<< KillOrphanedPythonProcessesAsync" );
	}

	public async Task StartServiceAsync()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] StartServiceAsync >>>" );

		if ( ServiceStatus == TtsServiceStatus.Running || ServiceStatus == TtsServiceStatus.Starting )
		{
			app.Logger.WriteLine( "[TextToSpeech] Service already running or starting, skipping." );
			app.Logger.WriteLine( "[TextToSpeech] <<< StartServiceAsync" );

			return;
		}

		RuntimeManager.RefreshStatus();

		if ( RuntimeManager.RuntimeStatus != TtsRuntimeStatus.Installed )
		{
			LastError = "Runtime is not installed.";

			app.Logger.WriteLine( $"[TextToSpeech] Cannot start service: {LastError}" );
			app.Logger.WriteLine( "[TextToSpeech] <<< StartServiceAsync" );

			return;
		}

		ServiceStatus = TtsServiceStatus.Starting;

		await EnsureExistingServiceKilledAsync();

		var webSocketUrl = RuntimeManager.LoadedManifest?.WebSocketUrl ?? "ws://localhost:18989";
		var servicePort = new Uri( webSocketUrl ).Port;

		if ( IsPortListening( servicePort ) )
		{
			app.Logger.WriteLine( $"[TextToSpeech] Port {servicePort} is still in use after cleanup. Attempting to connect to existing service..." );

			try
			{
				await ServiceClient.ConnectAsync( webSocketUrl );

				ServiceStatus = TtsServiceStatus.Running;
				LastError = string.Empty;

				StartWatchdog();

				app.Logger.WriteLine( $"[TextToSpeech] Reused existing XTTS service on port {servicePort}." );
				app.Logger.WriteLine( "[TextToSpeech] <<< StartServiceAsync" );

				return;
			}
			catch ( Exception exception )
			{
				ServiceStatus = TtsServiceStatus.Faulted;
				LastError = $"Port {servicePort} is already in use by another process and is not a compatible XTTS service.";

				app.Logger.WriteLine( $"[TextToSpeech] WebSocket connection to existing listener failed: {exception.Message}" );
				app.Logger.WriteLine( $"[TextToSpeech] {LastError}" );
				app.Logger.WriteLine( "[TextToSpeech] <<< StartServiceAsync" );

				return;
			}
		}

		try
		{
			var pythonPath = RuntimeManager.ServicePythonPath;
			var scriptPath = RuntimeManager.ServiceScriptPath;

			app.Logger.WriteLine( $"[TextToSpeech] Launching: {pythonPath} {scriptPath}" );

			var processStartInfo = new ProcessStartInfo
			{
				FileName = pythonPath,
				Arguments = $"\"{scriptPath}\"",
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = RuntimeManager.RuntimeRoot
			};

			var serviceProcess = new Process { StartInfo = processStartInfo, EnableRaisingEvents = true };
			_serviceProcess = serviceProcess;

			var readySignal = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );

			serviceProcess.OutputDataReceived += ( sender, args ) =>
			{
				if ( !string.IsNullOrEmpty( args.Data ) )
				{
					app.Logger.WriteLine( $"[TtsService:stdout] {args.Data}" );

					if ( args.Data.Contains( "MAIRA XTTS Service ready" ) )
					{
						readySignal.TrySetResult( true );
					}
				}
			};

			serviceProcess.ErrorDataReceived += ( sender, args ) =>
			{
				if ( !string.IsNullOrEmpty( args.Data ) )
				{
					app.Logger.WriteLine( $"[TtsService:stderr] {args.Data}" );
				}
			};

			serviceProcess.Exited += ( sender, args ) =>
			{
				app.Logger.WriteLine( $"[TextToSpeech] Service process exited with code {serviceProcess.ExitCode}." );

				if ( _isIntentionalDisconnect || ServiceStatus == TtsServiceStatus.Stopping )
				{
					ServiceStatus = TtsServiceStatus.Stopped;
				}
				else
				{
					ServiceStatus = TtsServiceStatus.Faulted;
					LastError = "Service process exited unexpectedly.";
				}

				readySignal.TrySetResult( false );
			};

			serviceProcess.Start();
			serviceProcess.BeginOutputReadLine();
			serviceProcess.BeginErrorReadLine();

			// Wait for the service to print its ready marker to stdout.
			// The Python service prints "MAIRA XTTS Service ready" only after
			// the model is loaded and the WebSocket server is listening.
			app.Logger.WriteLine( "[TextToSpeech] Waiting for service ready signal (up to 60s)..." );

			using var timeoutCts = new CancellationTokenSource( TimeSpan.FromSeconds( 60 ) );

			bool ready;

			try
			{
				ready = await readySignal.Task.WaitAsync( timeoutCts.Token );
			}
			catch ( OperationCanceledException )
			{
				throw new TimeoutException( "XTTS service did not report ready within 60 seconds." );
			}

			if ( !ready )
			{
				throw new InvalidOperationException( "Service process exited before becoming ready." );
			}

			await ServiceClient.ConnectAsync( webSocketUrl );

			ServiceStatus = TtsServiceStatus.Running;
			LastError = string.Empty;

			StartWatchdog();

			app.Logger.WriteLine( "[TextToSpeech] Service started and connected." );
		}
		catch ( Exception exception )
		{
			LastError = exception.Message;
			ServiceStatus = TtsServiceStatus.Faulted;

			app.Logger.WriteLine( $"[TextToSpeech] StartService failed: {exception.Message}" );
		}

		app.Logger.WriteLine( "[TextToSpeech] <<< StartServiceAsync" );
	}

	public async Task StopServiceAsync()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] StopServiceAsync >>>" );

		ServiceStatus = TtsServiceStatus.Stopping;
		_isIntentionalDisconnect = true;
		_isSpeakActive = false;

		StopWatchdog();

		app.AudioManager.StopTtsAudio();

		await DisconnectClientAsync();
		await KillTrackedServiceProcessAsync();
		DisposeTrackedProcess();

		_isIntentionalDisconnect = false;

		ServiceStatus = TtsServiceStatus.Stopped;
		LastError = string.Empty;
		LastHealthCheckTime = null;
		_hasAttemptedAutoRestart = false;

		app.Logger.WriteLine( "[TextToSpeech] <<< StopServiceAsync" );
	}

	public async Task TestSpeakAsync( string text )
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] TestSpeakAsync >>>" );

		await SpeakCoreAsync( text, "TestSpeak" );

		app.Logger.WriteLine( "[TextToSpeech] <<< TestSpeakAsync" );
	}

	/// <summary>
	/// Production speech entry point for the commentary pipeline.
	/// Returns <c>true</c> if the speak request was sent successfully.
	/// </summary>
	public async Task<bool> SpeakCommentaryAsync( string text )
	{
		if ( string.IsNullOrWhiteSpace( text ) )
		{
			return false;
		}

		return await SpeakCoreAsync( text, "Commentary" );
	}

	/// <summary>
	/// Shared speech implementation used by both test and commentary paths.
	/// Returns <c>true</c> if the speak request was sent successfully.
	/// </summary>
	private async Task<bool> SpeakCoreAsync( string text, string source )
	{
		var app = App.Instance!;

		if ( ServiceStatus != TtsServiceStatus.Running )
		{
			LastError = "Service is not running.";
			app.Logger.WriteLine( $"[TextToSpeech] Cannot speak ({source}): {LastError}" );
			return false;
		}

		try
		{
			var settings = DataContext.DataContext.Instance.Settings;
			var voiceSamplePath = GetVoiceSamplePath();
			var temperature = (double) Math.Clamp( settings.TextToSpeechTemperature, 0.01f, 1.0f );
			var speed = (double) Math.Clamp( settings.TextToSpeechSpeed, 0.5f, 2.0f );

			// Stop any ongoing TTS playback before starting a new stream.
			app.AudioManager.StopTtsAudio();

			await ServiceClient.SendSpeakRequestAsync( text, language: null, voiceSamplePath, StreamChunkSize, TargetBufferAheadMs, temperature: temperature, speed: speed );

			_isSpeakActive = true;
			_lastServiceActivityTime = DateTime.UtcNow;

			LastError = string.Empty;

			app.Logger.WriteLine( $"[TextToSpeech] Speak request sent ({source})." );

			return true;
		}
		catch ( Exception exception )
		{
			_isSpeakActive = false;

			LastError = exception.Message;

			app.Logger.WriteLine( $"[TextToSpeech] Speak failed ({source}): {exception.Message}" );

			return false;
		}
	}

	private async Task DisconnectClientAsync()
	{
		var app = App.Instance!;

		try
		{
			await ServiceClient.DisconnectAsync();

			app.Logger.WriteLine( "[TextToSpeech] WebSocket client disconnected." );
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TextToSpeech] Error disconnecting client: {exception.Message}" );
		}
	}

	private async Task KillTrackedServiceProcessAsync()
	{
		var app = App.Instance!;

		if ( _serviceProcess == null || _serviceProcess.HasExited )
		{
			return;
		}

		try
		{
			app.Logger.WriteLine( $"[TextToSpeech] Killing tracked service process (PID {_serviceProcess.Id})..." );

			_serviceProcess.Kill( entireProcessTree: true );

			await _serviceProcess.WaitForExitAsync();

			app.Logger.WriteLine( "[TextToSpeech] Tracked service process killed." );
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TextToSpeech] Error killing tracked process: {exception.Message}" );
		}
	}

	private void DisposeTrackedProcess()
	{
		_serviceProcess?.Dispose();
		_serviceProcess = null;
	}

	private async Task TryKillListenerOnConfiguredPortAsync()
	{
		var app = App.Instance!;

		var webSocketUrl = RuntimeManager.LoadedManifest?.WebSocketUrl ?? "ws://localhost:18989";
		var servicePort = new Uri( webSocketUrl ).Port;

		if ( !IsPortListening( servicePort ) )
		{
			return;
		}

		app.Logger.WriteLine( $"[TextToSpeech] Port {servicePort} still in use. Searching for owning process..." );

		var killed = await TryKillProcessOnPortAsync( servicePort );

		if ( killed )
		{
			app.Logger.WriteLine( $"[TextToSpeech] Owning process on port {servicePort} was killed." );
		}
		else
		{
			app.Logger.WriteLine( $"[TextToSpeech] Could not kill owning process on port {servicePort}. It may require elevated privileges." );
		}
	}

	private async Task EnsureExistingServiceKilledAsync()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] EnsureExistingServiceKilledAsync >>>" );

		_isIntentionalDisconnect = true;
		_isSpeakActive = false;

		try
		{
			await DisconnectClientAsync();
			await KillTrackedServiceProcessAsync();
			DisposeTrackedProcess();
			await TryKillListenerOnConfiguredPortAsync();
		}
		finally
		{
			_isIntentionalDisconnect = false;
		}

		app.Logger.WriteLine( "[TextToSpeech] <<< EnsureExistingServiceKilledAsync" );
	}

	private static string? GetVoiceSamplePath()
	{
		var documentsFolder = Environment.GetFolderPath( Environment.SpecialFolder.MyDocuments );
		var ttsFolder = Path.Combine( documentsFolder, "MarvinsAIRA Refactored", "TTS" );

		var customPath = Path.Combine( ttsFolder, CustomVoiceSampleFileName );

		if ( File.Exists( customPath ) )
		{
			return customPath;
		}

		return Path.Combine( ttsFolder, DefaultVoiceSampleFileName );
	}

	private static bool IsPortListening( int port )
	{
		try
		{
			using var tcpClient = new TcpClient();
			tcpClient.Connect( IPAddress.Loopback, port );
			return true;
		}
		catch ( SocketException )
		{
			return false;
		}
	}

	/// <summary>
	/// Uses <c>netstat</c> to find the PID listening on <paramref name="port"/>
	/// and then kills it with <c>taskkill</c>. Returns <c>true</c> if a process
	/// was found and the kill command was issued.
	/// </summary>
	private static async Task<bool> TryKillProcessOnPortAsync( int port )
	{
		var app = App.Instance!;

		try
		{
			// Run: netstat -ano | findstr :18989 | findstr LISTENING
			// Expected output line example: "  TCP    127.0.0.1:18989    0.0.0.0:0    LISTENING    12345"
			var netstatInfo = new ProcessStartInfo
			{
				FileName = "cmd.exe",
				Arguments = $"/C netstat -ano | findstr :{port} | findstr LISTENING",
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true
			};

			using var netstatProcess = Process.Start( netstatInfo );

			if ( netstatProcess == null )
			{
				return false;
			}

			var output = await netstatProcess.StandardOutput.ReadToEndAsync();

			await netstatProcess.WaitForExitAsync();

			// Parse the PID from the last column of the first matching line.
			var lines = output.Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );

			foreach ( var line in lines )
			{
				var parts = line.Split( ' ', StringSplitOptions.RemoveEmptyEntries );

				if ( parts.Length < 5 )
				{
					continue;
				}

				if ( !int.TryParse( parts[ ^1 ], out var pid ) || pid == 0 )
				{
					continue;
				}

				app.Logger.WriteLine( $"[TextToSpeech] Found PID {pid} listening on port {port}. Killing..." );

				var taskkillInfo = new ProcessStartInfo
				{
					FileName = "taskkill",
					Arguments = $"/F /T /PID {pid}",
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true
				};

				using var taskkillProcess = Process.Start( taskkillInfo );

				if ( taskkillProcess != null )
				{
					var killOutput = await taskkillProcess.StandardOutput.ReadToEndAsync();
					var killError = await taskkillProcess.StandardError.ReadToEndAsync();

					await taskkillProcess.WaitForExitAsync();

					app.Logger.WriteLine( $"[TextToSpeech] taskkill exit code: {taskkillProcess.ExitCode}" );

					if ( !string.IsNullOrWhiteSpace( killOutput ) )
					{
						app.Logger.WriteLine( $"[TextToSpeech] taskkill stdout: {killOutput.Trim()}" );
					}

					if ( !string.IsNullOrWhiteSpace( killError ) )
					{
						app.Logger.WriteLine( $"[TextToSpeech] taskkill stderr: {killError.Trim()}" );
					}
				}

				return true;
			}
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TextToSpeech] TryKillProcessOnPort failed: {exception.Message}" );
		}

		return false;
	}

	private void StartWatchdog()
	{
		if ( _watchdogTask != null && !_watchdogTask.IsCompleted )
		{
			return;
		}

		_watchdogCts?.Dispose();
		_watchdogCts = new CancellationTokenSource();

		var cancellationToken = _watchdogCts.Token;

		_watchdogTask = Task.Run( () => WatchdogLoopAsync( cancellationToken ) );

		App.Instance!.Logger.WriteLine( "[TextToSpeech] Watchdog started." );
	}

	private void StopWatchdog()
	{
		if ( _watchdogCts == null )
		{
			return;
		}

		_watchdogCts.Cancel();
		_watchdogCts.Dispose();
		_watchdogCts = null;
		_watchdogTask = null;

		App.Instance!.Logger.WriteLine( "[TextToSpeech] Watchdog stopped." );
	}

	private async Task WatchdogLoopAsync( CancellationToken cancellationToken )
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] WatchdogLoopAsync entered." );

		try
		{
			while ( !cancellationToken.IsCancellationRequested )
			{
				await Task.Delay( WatchdogIntervalMs, cancellationToken );

				if ( ServiceStatus == TtsServiceStatus.Running )
				{
					await RunHealthCheckAsync( cancellationToken );
				}
				else if ( ServiceStatus == TtsServiceStatus.Faulted && !_isAutoRestartInProgress )
				{
					await TryAutoRestartAsync();
				}
			}
		}
		catch ( OperationCanceledException )
		{
			// Expected on shutdown
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TextToSpeech] WatchdogLoopAsync error: {exception.Message}" );
		}

		app.Logger.WriteLine( "[TextToSpeech] WatchdogLoopAsync exited." );
	}

	private async Task RunHealthCheckAsync( CancellationToken cancellationToken )
	{
		var app = App.Instance!;

		// Check 1: If we launched the process, verify it is still alive.
		if ( _serviceProcess != null )
		{
			try
			{
				if ( _serviceProcess.HasExited )
				{
					app.Logger.WriteLine( "[TextToSpeech] Watchdog: service process is dead." );

					ServiceStatus = TtsServiceStatus.Faulted;
					LastError = "Service process exited unexpectedly (watchdog).";

					ServiceClient.AbortAndDisposeConnection();
					DisposeTrackedProcess();

					return;
				}
			}
			catch ( InvalidOperationException )
			{
				// Process object disposed or not started — treat as dead.
				app.Logger.WriteLine( "[TextToSpeech] Watchdog: service process handle invalid." );

				ServiceStatus = TtsServiceStatus.Faulted;
				LastError = "Service process handle invalid (watchdog).";

				ServiceClient.AbortAndDisposeConnection();
				DisposeTrackedProcess();

				return;
			}
		}

		// Check 2: WebSocket must be connected.
		if ( !ServiceClient.IsConnected )
		{
			app.Logger.WriteLine( "[TextToSpeech] Watchdog: WebSocket not connected." );

			ServiceStatus = TtsServiceStatus.Faulted;
			LastError = "WebSocket disconnected (watchdog).";

			return;
		}

		// Check 3: Health based on active-speak activity or ping/pong.
		if ( _isSpeakActive )
		{
			// During active synthesis the Python service cannot respond to pings
			// because handle_speak blocks the message loop. Use recent service
			// activity (audio chunks, status, completed) as the health signal.
			var activityAge = DateTime.UtcNow - _lastServiceActivityTime;

			if ( activityAge.TotalMilliseconds <= ActiveSpeakStallTimeoutMs )
			{
				LastHealthCheckTime = DateTime.Now;
				app.Logger.WriteLine( $"[TextToSpeech] Watchdog: active speak healthy; recent activity {activityAge.TotalSeconds:F1}s ago." );
			}
			else
			{
				app.Logger.WriteLine( $"[TextToSpeech] Watchdog: active speak stalled; no activity for {activityAge.TotalSeconds:F1}s." );

				_isSpeakActive = false;
				ServiceStatus = TtsServiceStatus.Faulted;
				LastError = "No service activity during active speak (watchdog).";

				ServiceClient.AbortAndDisposeConnection();
			}

			return;
		}

		// Outside active speak, use standard ping/pong round-trip.
		var pongReceived = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );

		void OnPong() => pongReceived.TrySetResult( true );

		ServiceClient.PongReceived += OnPong;

		try
		{
			await ServiceClient.SendPingAsync();

			using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource( cancellationToken );
			timeoutCts.CancelAfter( PingTimeoutMs );

			try
			{
				await pongReceived.Task.WaitAsync( timeoutCts.Token );

				LastHealthCheckTime = DateTime.Now;
			}
			catch ( OperationCanceledException ) when ( !cancellationToken.IsCancellationRequested )
			{
				app.Logger.WriteLine( "[TextToSpeech] Watchdog: ping timed out." );

				ServiceStatus = TtsServiceStatus.Faulted;
				LastError = "Ping timed out (watchdog).";

				ServiceClient.AbortAndDisposeConnection();
			}
		}
		catch ( OperationCanceledException )
		{
			throw; // Propagate watchdog-loop cancellation
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TextToSpeech] Watchdog: ping failed: {exception.Message}" );

			ServiceStatus = TtsServiceStatus.Faulted;
			LastError = $"Ping failed: {exception.Message} (watchdog).";
		}
		finally
		{
			ServiceClient.PongReceived -= OnPong;
		}
	}

	private async Task TryAutoRestartAsync()
	{
		var app = App.Instance!;

		if ( _hasAttemptedAutoRestart )
		{
			return;
		}

		var settings = DataContext.DataContext.Instance.Settings;

		if ( !settings.TextToSpeechAutoStartService )
		{
			return;
		}

		_hasAttemptedAutoRestart = true;
		_isAutoRestartInProgress = true;

		app.Logger.WriteLine( "[TextToSpeech] Watchdog: attempting auto-restart..." );

		try
		{
			// Clean up before restarting
			_isIntentionalDisconnect = true;
			_isSpeakActive = false;

			app.AudioManager.StopTtsAudio();

			await DisconnectClientAsync();
			await KillTrackedServiceProcessAsync();
			DisposeTrackedProcess();

			_isIntentionalDisconnect = false;

			ServiceStatus = TtsServiceStatus.Stopped;
			LastError = string.Empty;

			await StartServiceAsync();

			if ( ServiceStatus == TtsServiceStatus.Running )
			{
				app.Logger.WriteLine( "[TextToSpeech] Watchdog: auto-restart succeeded." );

				_hasAttemptedAutoRestart = false; // Allow future restarts
			}
			else
			{
				app.Logger.WriteLine( $"[TextToSpeech] Watchdog: auto-restart failed (status: {ServiceStatus})." );
			}
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TextToSpeech] Watchdog: auto-restart error: {exception.Message}" );

			ServiceStatus = TtsServiceStatus.Faulted;
			LastError = $"Auto-restart failed: {exception.Message}";
		}
		finally
		{
			_isAutoRestartInProgress = false;
		}
	}

	// TODO: Add pacing integration methods that coordinate with iRacing FPS data.
	// TODO: Add FPS-aware throttling for audio chunk playback timing.
}
