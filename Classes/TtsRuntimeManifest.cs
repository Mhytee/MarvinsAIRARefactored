
using System.IO;
using System.Text.Json;

namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// MAIRA-generated manifest written to {RuntimeRoot}\manifest.json after a successful install.
/// Records which component versions were installed and where key paths resolve to on disk.
/// The Python service does NOT read this file — it is consumed exclusively by MAIRA.
/// </summary>
public sealed class TtsRuntimeManifest
{
	// ---- Version pins (populated from remote metadata or defaults) ----

	public string RuntimeVersion { get; set; } = string.Empty;
	public string PythonVersion { get; set; } = string.Empty;
	public string TorchVersion { get; set; } = string.Empty;
	public string TorchaudioVersion { get; set; } = string.Empty;
	public string TtsPackageVersion { get; set; } = string.Empty;
	public string ModelVersion { get; set; } = string.Empty;
	public string ServiceVersion { get; set; } = string.Empty;

	// ---- Install metadata ----

	public DateTime InstalledUtc { get; set; } = DateTime.MinValue;

	// ---- Resolved paths (absolute, set by TtsRuntimeManager at install time) ----

	/// <summary>Root folder: %LOCALAPPDATA%\MarvinsAIRA\XTTS</summary>
	public string RuntimeRootPath { get; set; } = string.Empty;

	/// <summary>Embedded Python: {RuntimeRoot}\python\python.exe</summary>
	public string ServiceExeOrPythonPath { get; set; } = string.Empty;

	/// <summary>Service script: {RuntimeRoot}\service\tts_service.py</summary>
	public string ServiceScriptPath { get; set; } = string.Empty;

	/// <summary>Model weights: {RuntimeRoot}\model</summary>
	public string ModelDirectory { get; set; } = string.Empty;

	// ---- Service connection ----

	/// <summary>WebSocket URL the Python service listens on (default ws://localhost:18989).</summary>
	public string WebSocketUrl { get; set; } = "ws://localhost:18989";

	private static readonly JsonSerializerOptions _jsonOptions = new()
	{
		WriteIndented = true
	};

	public static TtsRuntimeManifest? LoadFrom( string filePath )
	{
		if ( !File.Exists( filePath ) )
		{
			return null;
		}

		var json = File.ReadAllText( filePath );

		return JsonSerializer.Deserialize<TtsRuntimeManifest>( json, _jsonOptions );
	}

	public void SaveTo( string filePath )
	{
		var directory = Path.GetDirectoryName( filePath );

		if ( !string.IsNullOrEmpty( directory ) && !Directory.Exists( directory ) )
		{
			Directory.CreateDirectory( directory );
		}

		var json = JsonSerializer.Serialize( this, _jsonOptions );

		File.WriteAllText( filePath, json );
	}
}
