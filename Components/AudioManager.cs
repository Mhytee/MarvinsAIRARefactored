
using System.IO;

using SharpDX;
using SharpDX.Multimedia;
using SharpDX.XAudio2;

using MarvinsAIRARefactored.Classes;

namespace MarvinsAIRARefactored.Components;

public sealed class AudioManager : IDisposable
{
	private readonly Lock _lock = new();

	private readonly string _soundsDirectory = Path.Combine( App.DocumentsFolder, "Sounds" );

	private readonly Dictionary<string, CachedSound> _soundCache = [];
	private readonly Dictionary<string, CachedSoundPlayer> _soundPlayerCache = [];

	private FileSystemWatcher? _fileSystemWatcher = null;

	private XAudio2? _xaudio2;
	private MasteringVoice? _masteringVoice;

	private SourceVoice? _ttsVoice;
	private readonly List<DataStream> _ttsSubmittedStreams = [];

	private readonly Dictionary<string, DateTime> _debounceMap = [];

	public AudioManager()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[AudioManager] Constructor >>>" );

		app.Logger.WriteLine( "[AudioManager] <<< Constructor" );
	}

	public void OpenDevice()
	{
		using ( _lock.EnterScope() )
		{
			if ( _xaudio2 != null )
			{
				return; // Already open
			}

			var app = App.Instance!;

			app.Logger.WriteLine( "[AudioManager] OpenDevice >>>" );

			try
			{
				_xaudio2 = new XAudio2();
				_masteringVoice = new MasteringVoice( _xaudio2 );

				// Reload all cached sounds
				var soundPaths = _soundCache.Keys.ToList();

				foreach ( var key in soundPaths )
				{
					var sound = _soundCache[ key ];
					var player = new CachedSoundPlayer( sound, _xaudio2 );

					_soundPlayerCache[ key ] = player;
				}

				app.Logger.WriteLine( "[AudioManager] Audio device opened successfully" );
			}
			catch ( Exception exception )
			{
				_xaudio2 = null;
				_masteringVoice = null;

				app.Logger.WriteLine( $"[AudioManager] Failed to open audio device: {exception.Message}" );
			}

			app.Logger.WriteLine( "[AudioManager] <<< OpenDevice" );
		}
	}

	public void CloseDevice()
	{
		using ( _lock.EnterScope() )
		{
			if ( _xaudio2 == null )
			{
				return; // Already closed
			}

			var app = App.Instance!;

			app.Logger.WriteLine( "[AudioManager] CloseDevice >>>" );

			// Dispose all sound players
			foreach ( var player in _soundPlayerCache.Values )
			{
				player.Dispose();
			}
			_soundPlayerCache.Clear();

			// Stop TTS playback before tearing down XAudio2
			DisposeTtsPlayback();

			// Dispose XAudio2 resources
			_masteringVoice?.Dispose();
			_xaudio2?.Dispose();

			_masteringVoice = null;
			_xaudio2 = null;

			app.Logger.WriteLine( "[AudioManager] Audio device closed" );

			app.Logger.WriteLine( "[AudioManager] <<< CloseDevice" );
		}
	}

	public void Initialize()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[AudioManager] Initialize >>>" );

		if ( !Directory.Exists( _soundsDirectory ) )
		{
			Directory.CreateDirectory( _soundsDirectory );
		}

		_fileSystemWatcher = new FileSystemWatcher( _soundsDirectory, "*.wav" )
		{
			NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
			EnableRaisingEvents = true,
			IncludeSubdirectories = true
		};

		_fileSystemWatcher.Changed += OnSoundFileChanged;
		_fileSystemWatcher.Created += OnSoundFileChanged;
		_fileSystemWatcher.Renamed += OnSoundFileChanged;

		// Open device if master sound is enabled
		if ( DataContext.DataContext.Instance.Settings.SoundsMasterEnabled )
		{
			OpenDevice();
		}

		app.Logger.WriteLine( "[AudioManager] <<< Initialize" );
	}

	public void LoadSounds( string directory, string[] soundKeys )
	{
		foreach ( var soundKey in soundKeys )
		{
			LoadSound( directory, soundKey );
		}
	}

	public void LoadSound( string directory, string soundKey )
	{
		var path = Path.Combine( _soundsDirectory, directory, $"{soundKey}.wav" );

		LoadSound( path );

		path = Path.Combine( _soundsDirectory, directory, $"{soundKey}_custom.wav" );

		LoadSound( path );
	}

	private void OnSoundFileChanged( object sender, FileSystemEventArgs e )
	{
		using ( _lock.EnterScope() )
		{
			var now = DateTime.Now;

			var expiredKeys = _debounceMap.Where( kvp => ( now - kvp.Value ).TotalSeconds > 10 ).Select( kvp => kvp.Key ).ToList();

			foreach ( var key in expiredKeys )
			{
				_debounceMap.Remove( key );
			}

			if ( _debounceMap.TryGetValue( e.FullPath, out var lastTime ) )
			{
				if ( ( now - lastTime ).TotalMilliseconds < 500 )
				{
					return;
				}

				_debounceMap[ e.FullPath ] = now;
			}
			else
			{
				_debounceMap.Add( e.FullPath, now );
			}
		}

		Task.Delay( 1000 ).ContinueWith( _ =>
		{
			var app = App.Instance!;

			app.Logger.WriteLine( "[AudioManager] OnSoundFileChanged >>>" );

			try
			{
				LoadSound( e.FullPath );

				app.Logger.WriteLine( $"[AudioManager] Hot-reloaded sound: {e.FullPath}" );
			}
			catch ( Exception exception )
			{
				app.Logger.WriteLine( $"[AudioManager] Failed to reload {e.FullPath}: {exception.Message}" );
			}

			app.Logger.WriteLine( "[AudioManager] <<< OnSoundFileChanged" );
		} );
	}

	private void LoadSound( string path )
	{
		if ( File.Exists( path ) )
		{
			var key = Path.GetFileNameWithoutExtension( path )?.ToLower();

			if ( key != null )
			{
				var sound = new CachedSound( path );

				using ( _lock.EnterScope() )
				{
					_soundCache[ key ] = sound;

					// Only create player if device is open
					if ( _xaudio2 != null )
					{
						var player = new CachedSoundPlayer( sound, _xaudio2 );

						if ( _soundPlayerCache.TryGetValue( key, out var existing ) )
						{
							existing.Stop();
							existing.Dispose();
						}

						_soundPlayerCache[ key ] = player;
					}
				}
			}
		}
	}

	public void Play( string key, float volume, float frequencyRatio = 1f, bool loop = false )
	{
		using ( _lock.EnterScope() )
		{
			if ( !_soundPlayerCache.TryGetValue( $"{key}_custom", out var player ) )
			{
				if ( !_soundPlayerCache.TryGetValue( key, out player ) )
				{
					player = null;

					App.Instance!.Logger.WriteLine( $"[AudioManager] Trying to play sound {key} but it was not loaded" );
				}
			}

			player?.Play( volume, frequencyRatio, loop );
		}
	}

	public void Update( string key, float volume, float frequencyRatio = 1f )
	{
		using ( _lock.EnterScope() )
		{
			if ( !_soundPlayerCache.TryGetValue( $"{key}_custom", out var player ) )
			{
				if ( !_soundPlayerCache.TryGetValue( key, out player ) )
				{
					player = null;
				}
			}

			player?.Update( volume, frequencyRatio );
		}
	}

	public void Stop( string key )
	{
		using ( _lock.EnterScope() )
		{
			if ( _soundPlayerCache.TryGetValue( $"{key}_custom", out var player ) )
			{
				player?.Stop();
			}

			if ( _soundPlayerCache.TryGetValue( key, out player ) )
			{
				player?.Stop();
			}
		}
	}

	public bool IsPlaying( string key )
	{
		using ( _lock.EnterScope() )
		{
			if ( !_soundPlayerCache.TryGetValue( $"{key}_custom", out var player ) )
			{
				if ( !_soundPlayerCache.TryGetValue( key, out player ) )
				{
					player = null;
				}
			}

			return player?.IsPlaying() ?? false;
		}
	}

	/// <summary>
	/// Append a raw PCM16 audio chunk to the TTS streaming playback queue.
	///
	/// Locked audio contract (must match the XTTS Python service):
	///   PCM16 · mono · 24000 Hz · little-endian · no WAV header
	///
	/// On the first chunk a persistent <see cref="SourceVoice"/> is created and
	/// started. Subsequent chunks are submitted to the same voice's buffer queue
	/// and play continuously without restarting playback. XAudio2 plays queued
	/// buffers in submission order with no gaps.
	///
	/// Auto-opens the audio device if it is not already open.
	/// </summary>
	public void PlayTtsAudio( byte[] pcm16Data, int sampleRate = 24000 )
	{
		OpenDevice();

		using ( _lock.EnterScope() )
		{
			var app = App.Instance!;

			if ( _xaudio2 == null )
			{
				app.Logger.WriteLine( "[AudioManager] Cannot play TTS audio: audio device failed to open." );
				return;
			}

			// Create a persistent SourceVoice on the first chunk of a stream.
			// The voice stays alive across chunks so XAudio2 plays them back-to-back.
			if ( _ttsVoice == null )
			{
				var waveFormat = new WaveFormat( sampleRate, 16, 1 );

				_ttsVoice = new SourceVoice( _xaudio2, waveFormat );
				_ttsVoice.Start();

				app.Logger.WriteLine( $"[AudioManager] TTS streaming voice created ({sampleRate} Hz PCM16 mono)." );
			}

			// Dispose DataStreams for buffers that XAudio2 has already finished playing.
			// BuffersQueued tells us how many submitted buffers are still pending or active.
			var buffersQueued = _ttsVoice.State.BuffersQueued;
			var finishedCount = _ttsSubmittedStreams.Count - buffersQueued;

			for ( var i = 0; i < finishedCount; i++ )
			{
				_ttsSubmittedStreams[ i ].Dispose();
			}

			if ( finishedCount > 0 )
			{
				_ttsSubmittedStreams.RemoveRange( 0, finishedCount );
			}

			// Pin the PCM byte array in a DataStream so XAudio2 can read from it.
			var dataStream = DataStream.Create( pcm16Data, true, false );
			_ttsSubmittedStreams.Add( dataStream );

			var audioBuffer = new AudioBuffer
			{
				Stream = dataStream,
				AudioBytes = pcm16Data.Length,
				Flags = BufferFlags.None // No EndOfStream — more chunks may follow
			};

			_ttsVoice.SubmitSourceBuffer( audioBuffer, null );
		}
	}

	/// <summary>
	/// Reports whether TTS audio is still actively playing through XAudio2.
	/// True while the TTS <see cref="SourceVoice"/> exists and has queued or
	/// in-progress buffers. This remains true after XTTS generation completes
	/// until the last audio buffer finishes playback.
	/// </summary>
	public bool IsTtsAudioPlaying
	{
		get
		{
			using ( _lock.EnterScope() )
			{
				return _ttsVoice != null && _ttsVoice.State.BuffersQueued > 0;
			}
		}
	}

	public void StopTtsAudio()
	{
		using ( _lock.EnterScope() )
		{
			DisposeTtsPlayback();
		}
	}

	/// <summary>
	/// Stops TTS playback and releases the SourceVoice and all pinned DataStreams.
	/// Must be called within <see cref="_lock"/>.
	///
	/// Important: Do NOT call FlushSourceBuffers() before Dispose(). Flushing
	/// triggers OnBufferEnd callbacks asynchronously on XAudio2's native audio
	/// thread. If Dispose (DestroyVoice) runs before those callbacks complete,
	/// the managed callback shadow is already gone and a NullReferenceException
	/// occurs in VoiceShadow.OnBufferEndImpl. DestroyVoice already waits for the
	/// audio thread to go idle and guarantees no further callbacks will fire.
	/// </summary>
	private void DisposeTtsPlayback()
	{
		if ( _ttsVoice != null )
		{
			try
			{
				_ttsVoice.Stop();
			}
			catch
			{
				// Ignore errors during cleanup
			}

			_ttsVoice.Dispose();
			_ttsVoice = null;
		}

		// Dispose all pinned DataStreams that were submitted to the voice
		foreach ( var dataStream in _ttsSubmittedStreams )
		{
			dataStream.Dispose();
		}

		_ttsSubmittedStreams.Clear();
	}

	public void Dispose()
	{
		_fileSystemWatcher?.Dispose();

		CloseDevice();

		using ( _lock.EnterScope() )
		{
			_soundCache.Clear();
		}
	}
}
