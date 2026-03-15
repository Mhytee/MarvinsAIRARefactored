
using System.Diagnostics;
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
	private Process? _serviceProcess;

	public TtsRuntimeManager RuntimeManager { get; } = new();
	public TtsServiceClient ServiceClient { get; } = new();

	public TtsRuntimeStatus RuntimeStatus => RuntimeManager.RuntimeStatus;

	public TtsServiceStatus ServiceStatus { get; private set; } = TtsServiceStatus.Stopped;

	public string LastError { get; private set; } = string.Empty;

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
			if ( ServiceStatus != TtsServiceStatus.Stopping )
			{
				ServiceStatus = TtsServiceStatus.Faulted;
				app.Logger.WriteLine( "[TextToSpeech] Service WebSocket disconnected unexpectedly." );
			}
			else
			{
				ServiceStatus = TtsServiceStatus.Stopped;
				app.Logger.WriteLine( "[TextToSpeech] Service WebSocket disconnected." );
			}
		};

		ServiceClient.ErrorReceived += error =>
		{
			LastError = error;
			app.Logger.WriteLine( $"[TextToSpeech] Error received: {error}" );
		};

		ServiceClient.AudioChunkReceived += audioChunk =>
		{
			app.Logger.WriteLine( $"[TextToSpeech] Received audio chunk: {audioChunk.Length} bytes, playing..." );

			try
			{
				app.AudioManager.PlayTtsAudio( audioChunk );
			}
			catch ( Exception exception )
			{
				app.Logger.WriteLine( $"[TextToSpeech] Playback error: {exception.Message}" );
			}
		};

		ServiceClient.Completed += requestId =>
		{
			app.Logger.WriteLine( $"[TextToSpeech] Speak request completed: {requestId}" );
		};

		app.Logger.WriteLine( "[TextToSpeech] <<< Constructor" );
	}

	public void Dispose()
	{
		_ = StopServiceAsync();

		ServiceClient.Dispose();
	}

	public void Initialize()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] Initialize >>>" );

		RuntimeManager.RefreshStatus();

		app.Logger.WriteLine( $"[TextToSpeech] Runtime status: {RuntimeManager.RuntimeStatus}" );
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

		var webSocketUrl = RuntimeManager.LoadedManifest?.WebSocketUrl ?? "ws://localhost:18989";
		var servicePort = new Uri( webSocketUrl ).Port;

		if ( IsPortListening( servicePort ) )
		{
			app.Logger.WriteLine( $"[TextToSpeech] Port {servicePort} is already in use. Attempting to connect to existing service..." );

			try
			{
				await ServiceClient.ConnectAsync( webSocketUrl );

				ServiceStatus = TtsServiceStatus.Running;
				LastError = string.Empty;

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

			_serviceProcess = new Process { StartInfo = processStartInfo, EnableRaisingEvents = true };

			var readySignal = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );

			_serviceProcess.OutputDataReceived += ( sender, args ) =>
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

			_serviceProcess.ErrorDataReceived += ( sender, args ) =>
			{
				if ( !string.IsNullOrEmpty( args.Data ) )
				{
					app.Logger.WriteLine( $"[TtsService:stderr] {args.Data}" );
				}
			};

			_serviceProcess.Exited += ( sender, args ) =>
			{
				app.Logger.WriteLine( $"[TextToSpeech] Service process exited with code {_serviceProcess?.ExitCode}." );

				if ( ServiceStatus != TtsServiceStatus.Stopping )
				{
					ServiceStatus = TtsServiceStatus.Faulted;
					LastError = "Service process exited unexpectedly.";
				}
				else
				{
					ServiceStatus = TtsServiceStatus.Stopped;
				}

				readySignal.TrySetResult( false );
			};

			_serviceProcess.Start();
			_serviceProcess.BeginOutputReadLine();
			_serviceProcess.BeginErrorReadLine();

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

		try
		{
			await ServiceClient.DisconnectAsync();
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TextToSpeech] Error disconnecting client: {exception.Message}" );
		}

		if ( _serviceProcess != null && !_serviceProcess.HasExited )
		{
			try
			{
				app.Logger.WriteLine( "[TextToSpeech] Killing service process..." );

				_serviceProcess.Kill( entireProcessTree: true );

				await _serviceProcess.WaitForExitAsync();
			}
			catch ( Exception exception )
			{
				app.Logger.WriteLine( $"[TextToSpeech] Error killing service process: {exception.Message}" );
			}
		}

		_serviceProcess?.Dispose();
		_serviceProcess = null;

		ServiceStatus = TtsServiceStatus.Stopped;
		LastError = string.Empty;

		app.Logger.WriteLine( "[TextToSpeech] <<< StopServiceAsync" );
	}

	public async Task KillExistingServiceAsync()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] KillExistingServiceAsync >>>" );

		ServiceStatus = TtsServiceStatus.Stopping;

		// 1. Disconnect the WebSocket client if connected.
		try
		{
			await ServiceClient.DisconnectAsync();

			app.Logger.WriteLine( "[TextToSpeech] WebSocket client disconnected." );
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TextToSpeech] Error disconnecting client: {exception.Message}" );
		}

		// 2. Kill the tracked service process if it is still alive.
		if ( _serviceProcess != null && !_serviceProcess.HasExited )
		{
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

		_serviceProcess?.Dispose();
		_serviceProcess = null;

		// 3. If the port is STILL in use, find and kill the owning process.
		var webSocketUrl = RuntimeManager.LoadedManifest?.WebSocketUrl ?? "ws://localhost:18989";
		var servicePort = new Uri( webSocketUrl ).Port;

		if ( IsPortListening( servicePort ) )
		{
			app.Logger.WriteLine( $"[TextToSpeech] Port {servicePort} still in use after killing tracked process. Searching for owning process..." );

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

		ServiceStatus = TtsServiceStatus.Stopped;
		LastError = string.Empty;

		app.Logger.WriteLine( "[TextToSpeech] <<< KillExistingServiceAsync" );
	}

	public async Task RestartServiceAsync()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] RestartServiceAsync >>>" );

		await KillExistingServiceAsync();
		await StartServiceAsync();

		app.Logger.WriteLine( "[TextToSpeech] <<< RestartServiceAsync" );
	}

	public async Task TestSpeakAsync( string text, string? voiceSamplePath = null, int? streamChunkSize = null, int? targetBufferAheadMs = null )
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TextToSpeech] TestSpeakAsync >>>" );

		if ( ServiceStatus != TtsServiceStatus.Running )
		{
			LastError = "Service is not running.";
			app.Logger.WriteLine( $"[TextToSpeech] Cannot speak: {LastError}" );
			app.Logger.WriteLine( "[TextToSpeech] <<< TestSpeakAsync" );

			return;
		}

		try
		{
			await ServiceClient.SendSpeakRequestAsync( text, language: null, voiceSamplePath, streamChunkSize, targetBufferAheadMs );

			LastError = string.Empty;

			app.Logger.WriteLine( "[TextToSpeech] Speak request sent." );
		}
		catch ( Exception exception )
		{
			LastError = exception.Message;

			app.Logger.WriteLine( $"[TextToSpeech] TestSpeak failed: {exception.Message}" );
		}

		app.Logger.WriteLine( "[TextToSpeech] <<< TestSpeakAsync" );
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

				if ( !int.TryParse( parts[^1], out var pid ) || pid == 0 )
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

	// TODO: Add pacing integration methods that coordinate with iRacing FPS data.
	// TODO: Add FPS-aware throttling for audio chunk playback timing.
}
