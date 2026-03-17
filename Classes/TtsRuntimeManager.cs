
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;

namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Manages the optional XTTS runtime installed under LocalAppData.
///
/// Bootstrap install flow:
///   1. MAIRA downloads a small bootstrap zip from the website.
///   2. The bootstrap zip contains:
///        - python/               – Embedded CPython distribution (no heavy packages)
///        - service/tts_service.py
///        - service/install_runtime.py
///        - service/requirements_bootstrap.txt
///        - bootstrap_manifest.json
///   3. MAIRA extracts the bootstrap zip into %LOCALAPPDATA%\MarvinsAIRA\XTTS.
///   4. MAIRA runs: python/python.exe service/install_runtime.py
///      That script installs torch, torchaudio, TTS, transformers, numpy,
///      and downloads the XTTS v2 model from Hugging Face.
///   5. MAIRA captures stdout/stderr and reports progress to the UI.
///   6. Only after all steps succeed does MAIRA write manifest.json and mark Installed.
///
/// Two manifests:
///   - bootstrap_manifest.json – Provided in the bootstrap zip, read by install_runtime.py.
///   - manifest.json           – MAIRA-generated after a successful full install.
///
/// After installation the runtime root is:
///   %LOCALAPPDATA%\MarvinsAIRA\XTTS\
/// </summary>
public sealed class TtsRuntimeManager
{
	private static readonly HttpClient _httpClient = new();

	/// <summary>Root folder: %LOCALAPPDATA%\MarvinsAIRA\XTTS</summary>
	public string RuntimeRoot { get; }

	/// <summary>MAIRA-generated manifest: {RuntimeRoot}\manifest.json</summary>
	public string RuntimeManifestPath { get; }

	/// <summary>Bootstrap manifest provided in the zip: {RuntimeRoot}\bootstrap_manifest.json</summary>
	public string BootstrapManifestPath { get; }

	/// <summary>Embedded Python: {RuntimeRoot}\python\python.exe</summary>
	public string ServicePythonPath { get; }

	/// <summary>Service entry point: {RuntimeRoot}\service\tts_service.py</summary>
	public string ServiceScriptPath { get; }

	/// <summary>Installer script: {RuntimeRoot}\service\install_runtime.py</summary>
	public string InstallScriptPath { get; }

	/// <summary>Bootstrap requirements: {RuntimeRoot}\service\requirements_bootstrap.txt</summary>
	public string BootstrapRequirementsPath { get; }

	/// <summary>Model directory: {RuntimeRoot}\model</summary>
	public string ModelRoot { get; }

	public TtsRuntimeStatus RuntimeStatus { get; private set; } = TtsRuntimeStatus.NotInstalled;

	public TtsRuntimeManifest? LoadedManifest { get; private set; }

	public TtsRuntimeManager()
	{
		var localAppData = Environment.GetFolderPath( Environment.SpecialFolder.LocalApplicationData );

		RuntimeRoot = Path.Combine( localAppData, "MarvinsAIRA", "XTTS" );
		RuntimeManifestPath = Path.Combine( RuntimeRoot, "manifest.json" );
		BootstrapManifestPath = Path.Combine( RuntimeRoot, "bootstrap_manifest.json" );
		ServicePythonPath = Path.Combine( RuntimeRoot, "python", "python.exe" );
		ServiceScriptPath = Path.Combine( RuntimeRoot, "service", "tts_service.py" );
		InstallScriptPath = Path.Combine( RuntimeRoot, "service", "install_runtime.py" );
		BootstrapRequirementsPath = Path.Combine( RuntimeRoot, "service", "requirements_bootstrap.txt" );
		ModelRoot = Path.Combine( RuntimeRoot, "model" );
	}

	public TtsRuntimeStatus RefreshStatus()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsRuntimeManager] RefreshStatus >>>" );

		if ( RuntimeStatus == TtsRuntimeStatus.Installing || RuntimeStatus == TtsRuntimeStatus.Removing )
		{
			app.Logger.WriteLine( $"[TtsRuntimeManager] Skipping refresh, currently {RuntimeStatus}" );
			app.Logger.WriteLine( "[TtsRuntimeManager] <<< RefreshStatus" );

			return RuntimeStatus;
		}

		if ( !Directory.Exists( RuntimeRoot ) || !File.Exists( RuntimeManifestPath ) )
		{
			LoadedManifest = null;
			RuntimeStatus = TtsRuntimeStatus.NotInstalled;
		}
		else
		{
			LoadedManifest = TtsRuntimeManifest.LoadFrom( RuntimeManifestPath );

			if ( LoadedManifest == null )
			{
				RuntimeStatus = TtsRuntimeStatus.Broken;
			}
			else if ( !ValidateExpectedFiles() )
			{
				LoadedManifest = null;
				RuntimeStatus = TtsRuntimeStatus.Broken;
			}
			else
			{
				RuntimeStatus = TtsRuntimeStatus.Installed;
			}
		}

		app.Logger.WriteLine( $"[TtsRuntimeManager] Status is {RuntimeStatus}" );
		app.Logger.WriteLine( "[TtsRuntimeManager] <<< RefreshStatus" );

		return RuntimeStatus;
	}

	/// <summary>
	/// Validates that the minimum required files exist after a full install:
	///   - manifest.json           (MAIRA-generated, saved after successful install)
	///   - python/python.exe       (embedded CPython)
	///   - service/tts_service.py  (WebSocket service entry point)
	///   - model/config.json       (XTTS v2 model config)
	/// </summary>
	public bool ValidateExpectedFiles()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsRuntimeManager] ValidateExpectedFiles >>>" );

		var manifestExists = File.Exists( RuntimeManifestPath );
		var pythonExists = File.Exists( ServicePythonPath );
		var scriptExists = File.Exists( ServiceScriptPath );
		var modelConfigExists = File.Exists( Path.Combine( ModelRoot, "config.json" ) );

		var valid = manifestExists && pythonExists && scriptExists && modelConfigExists;

		if ( !valid )
		{
			app.Logger.WriteLine( $"[TtsRuntimeManager] Validation failed: manifest={manifestExists}, python={pythonExists}, script={scriptExists}, modelConfig={modelConfigExists}" );
		}

		app.Logger.WriteLine( "[TtsRuntimeManager] <<< ValidateExpectedFiles" );

		return valid;
	}

	/// <summary>
	/// Validates that the bootstrap zip was extracted correctly. These files must exist
	/// before running install_runtime.py:
	///   - bootstrap_manifest.json
	///   - python/python.exe
	///   - service/tts_service.py
	///   - service/install_runtime.py
	///   - service/requirements_bootstrap.txt
	/// </summary>
	public bool ValidateBootstrapFiles()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsRuntimeManager] ValidateBootstrapFiles >>>" );

		var bootstrapManifestExists = File.Exists( BootstrapManifestPath );
		var pythonExists = File.Exists( ServicePythonPath );
		var scriptExists = File.Exists( ServiceScriptPath );
		var installScriptExists = File.Exists( InstallScriptPath );
		var requirementsExists = File.Exists( BootstrapRequirementsPath );

		var valid = bootstrapManifestExists && pythonExists && scriptExists && installScriptExists && requirementsExists;

		if ( !valid )
		{
			app.Logger.WriteLine( $"[TtsRuntimeManager] Bootstrap validation failed: bootstrapManifest={bootstrapManifestExists}, python={pythonExists}, script={scriptExists}, installScript={installScriptExists}, requirements={requirementsExists}" );
		}

		app.Logger.WriteLine( "[TtsRuntimeManager] <<< ValidateBootstrapFiles" );

		return valid;
	}

	/// <summary>
	/// Launches service/install_runtime.py using the private python.exe and captures
	/// stdout/stderr line-by-line to report progress. Fails if exit code is non-zero.
	/// </summary>
	private async Task RunInstallScriptAsync( IProgress<TtsInstallProgress>? progress = null, CancellationToken cancellationToken = default )
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsRuntimeManager] RunInstallScriptAsync >>>" );
		app.Logger.WriteLine( $"[TtsRuntimeManager] Python: {ServicePythonPath}" );
		app.Logger.WriteLine( $"[TtsRuntimeManager] Script: {InstallScriptPath}" );

		var processStartInfo = new ProcessStartInfo
		{
			FileName = ServicePythonPath,
			Arguments = $"\"{InstallScriptPath}\"",
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			WorkingDirectory = RuntimeRoot
		};

		using var process = new Process { StartInfo = processStartInfo, EnableRaisingEvents = true };

		var exitTcs = new TaskCompletionSource<int>( TaskCreationOptions.RunContinuationsAsynchronously );

		process.Exited += ( _, _ ) =>
		{
			try
			{
				exitTcs.TrySetResult( process.ExitCode );
			}
			catch
			{
				exitTcs.TrySetResult( -1 );
			}
		};

		// Parse stdout lines for stage markers to map to progress stages.
		process.OutputDataReceived += ( _, args ) =>
		{
			if ( string.IsNullOrEmpty( args.Data ) )
			{
				return;
			}

			app.Logger.WriteLine( $"[TtsInstaller:stdout] {args.Data}" );

			var stage = ParseInstallStage( args.Data );
			var percent = ParseInstallPercent( args.Data );

			progress?.Report( new TtsInstallProgress { Stage = stage, Percent = percent, Message = args.Data } );
		};

		process.ErrorDataReceived += ( _, args ) =>
		{
			if ( !string.IsNullOrEmpty( args.Data ) )
			{
				app.Logger.WriteLine( $"[TtsInstaller:stderr] {args.Data}" );
			}
		};

		process.Start();
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();

		// Wait for the process to exit, respecting cancellation.
		using var registration = cancellationToken.Register( () =>
		{
			try
			{
				if ( !process.HasExited )
				{
					process.Kill( entireProcessTree: true );
				}
			}
			catch
			{
				// best effort
			}
		} );

		var exitCode = await exitTcs.Task;

		if ( cancellationToken.IsCancellationRequested )
		{
			throw new OperationCanceledException( "Runtime installation was cancelled.", cancellationToken );
		}

		if ( exitCode != 0 )
		{
			throw new InvalidOperationException( $"install_runtime.py exited with code {exitCode}. Check diagnostics for details." );
		}

		app.Logger.WriteLine( "[TtsRuntimeManager] <<< RunInstallScriptAsync" );
	}

	/// <summary>
	/// Parses the install stage from a stdout line produced by install_runtime.py.
	/// Maps [Stage N/7] markers to human-readable stage names.
	/// </summary>
	private static string ParseInstallStage( string line )
	{
		if ( line.Contains( "[Stage 1/7]" ) ) return "Installing bootstrap requirements";
		if ( line.Contains( "[Stage 2/7]" ) ) return "Installing torch";
		if ( line.Contains( "[Stage 3/7]" ) ) return "Installing torchaudio";
		if ( line.Contains( "[Stage 4/7]" ) ) return "Installing TTS";
		if ( line.Contains( "[Stage 5/7]" ) ) return "Installing transformers";
		if ( line.Contains( "[Stage 6/7]" ) ) return "Downloading XTTS model";
		if ( line.Contains( "[Stage 7/7]" ) ) return "Verifying runtime";
		if ( line.Contains( "completed successfully" ) ) return "Completed";
		if ( line.Contains( "[FATAL]" ) ) return "Error";

		return "Installing dependencies";
	}

	/// <summary>
	/// Estimates an overall install percent based on the stage marker in a stdout line.
	/// </summary>
	private static int ParseInstallPercent( string line )
	{
		if ( line.Contains( "[Stage 1/7]" ) ) return 10;
		if ( line.Contains( "[Stage 2/7]" ) ) return 25;
		if ( line.Contains( "[Stage 3/7]" ) ) return 40;
		if ( line.Contains( "[Stage 4/7]" ) ) return 55;
		if ( line.Contains( "[Stage 5/7]" ) ) return 65;
		if ( line.Contains( "[Stage 6/7]" ) ) return 75;
		if ( line.Contains( "[Stage 7/7]" ) ) return 90;
		if ( line.Contains( "completed successfully" ) ) return 100;

		return 0;
	}

	public async Task InstallRuntimeAsync( string downloadUrl, IProgress<TtsInstallProgress>? progress = null, CancellationToken cancellationToken = default )
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsRuntimeManager] InstallRuntimeAsync >>>" );
		app.Logger.WriteLine( $"[TtsRuntimeManager] Download URL: {downloadUrl}" );

		RuntimeStatus = TtsRuntimeStatus.Installing;

		var tempZipPath = Path.Combine( Path.GetTempPath(), $"maira-xtts-bootstrap-{Guid.NewGuid():N}.zip" );

		try
		{
			// ── Step 1: Download the small bootstrap zip ──

			progress?.Report( new TtsInstallProgress { Stage = "Downloading bootstrap", Percent = 0, Message = "Starting download..." } );

			app.Logger.WriteLine( "[TtsRuntimeManager] Downloading bootstrap zip..." );

			using ( var response = await _httpClient.GetAsync( downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken ) )
			{
				response.EnsureSuccessStatusCode();

				var totalBytes = response.Content.Headers.ContentLength;

				using var contentStream = await response.Content.ReadAsStreamAsync( cancellationToken );
				using var fileStream = new FileStream( tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true );

				var buffer = new byte[81920];
				long totalRead = 0;
				int bytesRead;

				while ( ( bytesRead = await contentStream.ReadAsync( buffer, cancellationToken ) ) > 0 )
				{
					await fileStream.WriteAsync( buffer.AsMemory( 0, bytesRead ), cancellationToken );

					totalRead += bytesRead;

					if ( totalBytes.HasValue && totalBytes.Value > 0 )
					{
						var percent = (int) ( totalRead * 100 / totalBytes.Value );

						progress?.Report( new TtsInstallProgress { Stage = "Downloading bootstrap", Percent = percent, Message = $"Downloaded {totalRead / ( 1024 * 1024 )} MB of {totalBytes.Value / ( 1024 * 1024 )} MB" } );
					}
				}
			}

			app.Logger.WriteLine( "[TtsRuntimeManager] Bootstrap download complete." );

			// ── Step 2: Extract the bootstrap zip ──

			progress?.Report( new TtsInstallProgress { Stage = "Extracting bootstrap", Percent = 0, Message = "Extracting bootstrap..." } );

			app.Logger.WriteLine( "[TtsRuntimeManager] Extracting bootstrap zip..." );

			if ( Directory.Exists( RuntimeRoot ) )
			{
				Directory.Delete( RuntimeRoot, true );
			}

			Directory.CreateDirectory( RuntimeRoot );

			ZipFile.ExtractToDirectory( tempZipPath, RuntimeRoot );

			app.Logger.WriteLine( "[TtsRuntimeManager] Bootstrap extraction complete." );

			progress?.Report( new TtsInstallProgress { Stage = "Extracting bootstrap", Percent = 100, Message = "Extraction complete." } );

			// ── Step 3: Validate bootstrap files ──

			progress?.Report( new TtsInstallProgress { Stage = "Validating bootstrap", Percent = 0, Message = "Validating bootstrap files..." } );

			if ( !ValidateBootstrapFiles() )
			{
				RuntimeStatus = TtsRuntimeStatus.Broken;

				throw new InvalidOperationException(
					"Bootstrap zip is missing required files. Expected: bootstrap_manifest.json, python/python.exe, " +
					"service/tts_service.py, service/install_runtime.py, service/requirements_bootstrap.txt" );
			}

			progress?.Report( new TtsInstallProgress { Stage = "Validating bootstrap", Percent = 100, Message = "Bootstrap validation passed." } );

			// ── Step 4: Run install_runtime.py (installs packages + downloads model) ──

			progress?.Report( new TtsInstallProgress { Stage = "Installing dependencies", Percent = 0, Message = "Running install_runtime.py..." } );

			app.Logger.WriteLine( "[TtsRuntimeManager] Launching install_runtime.py..." );

			await RunInstallScriptAsync( progress, cancellationToken );

			app.Logger.WriteLine( "[TtsRuntimeManager] install_runtime.py completed successfully." );

			// ── Step 5: Save MAIRA-generated manifest (distinct from bootstrap_manifest.json) ──

			progress?.Report( new TtsInstallProgress { Stage = "Finalizing", Percent = 25, Message = "Saving manifest..." } );

			var manifest = new TtsRuntimeManifest
			{
				RuntimeVersion = "0.1.0",
				InstalledUtc = DateTime.UtcNow,
				RuntimeRootPath = RuntimeRoot,
				ServiceExeOrPythonPath = ServicePythonPath,
				ServiceScriptPath = ServiceScriptPath,
				ModelDirectory = ModelRoot,
				WebSocketUrl = "ws://localhost:18989"
			};

			manifest.SaveTo( RuntimeManifestPath );

			// ── Step 6: Validate the full install (manifest.json, python, service, model) ──

			progress?.Report( new TtsInstallProgress { Stage = "Validating", Percent = 50, Message = "Validating installed runtime..." } );

			if ( !ValidateExpectedFiles() )
			{
				RuntimeStatus = TtsRuntimeStatus.Broken;

				throw new InvalidOperationException( "Post-install validation failed. Expected: manifest.json, python/python.exe, service/tts_service.py, model/config.json" );
			}

			progress?.Report( new TtsInstallProgress { Stage = "Validating", Percent = 75, Message = "Validation passed." } );

			LoadedManifest = manifest;

			RuntimeStatus = TtsRuntimeStatus.Installed;

			progress?.Report( new TtsInstallProgress { Stage = "Completed", Percent = 100, Message = "Installation complete." } );

			app.Logger.WriteLine( "[TtsRuntimeManager] Install complete." );
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TtsRuntimeManager] Install failed: {exception.Message}" );

			RuntimeStatus = TtsRuntimeStatus.Broken;

			progress?.Report( new TtsInstallProgress { Stage = "Error", Percent = 0, Message = $"Install failed: {exception.Message}" } );

			throw;
		}
		finally
		{
			try
			{
				if ( File.Exists( tempZipPath ) )
				{
					File.Delete( tempZipPath );
				}
			}
			catch
			{
				// best effort cleanup
			}

			app.Logger.WriteLine( "[TtsRuntimeManager] <<< InstallRuntimeAsync" );
		}
	}

	public async Task RemoveRuntimeAsync()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsRuntimeManager] RemoveRuntimeAsync >>>" );

		RuntimeStatus = TtsRuntimeStatus.Removing;

		try
		{
			if ( Directory.Exists( RuntimeRoot ) )
			{
              const int maxRetries = 5;
				const int delayMs = 1000;

				for ( var attempt = 1; attempt <= maxRetries; attempt++ )
				{
					try
					{
						await Task.Run( () => Directory.Delete( RuntimeRoot, true ) );
						break;
					}
					catch ( UnauthorizedAccessException ) when ( attempt < maxRetries )
					{
						app.Logger.WriteLine( $"[TtsRuntimeManager] Delete attempt {attempt}/{maxRetries} failed (file locked), retrying in {delayMs}ms..." );
						await Task.Delay( delayMs );
					}
				}
			}

			LoadedManifest = null;

			RuntimeStatus = TtsRuntimeStatus.NotInstalled;

			app.Logger.WriteLine( "[TtsRuntimeManager] Runtime removed." );
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TtsRuntimeManager] Remove failed: {exception.Message}" );

			RuntimeStatus = TtsRuntimeStatus.Broken;

			throw;
		}
		finally
		{
			app.Logger.WriteLine( "[TtsRuntimeManager] <<< RemoveRuntimeAsync" );
		}
	}
}
