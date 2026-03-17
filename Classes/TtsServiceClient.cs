
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace MarvinsAIRARefactored.Classes;

/// <summary>
/// Localhost WebSocket client that talks to the XTTS Python service.
/// Sends JSON text frames (speak, cancel, ping) and receives JSON text frames
/// (status, completed, error, pong) plus binary frames (raw audio chunks).
/// See <see cref="TtsServiceMessage"/> for the wire format.
/// </summary>
public sealed class TtsServiceClient : IDisposable
{
	private ClientWebSocket? _webSocket;
	private CancellationTokenSource? _receiveCts;
	private Task? _receiveLoopTask;
	private readonly SemaphoreSlim _sendSemaphore = new( 1, 1 );

	private static readonly JsonSerializerOptions _jsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true
	};

	public bool IsConnected => _webSocket?.State == WebSocketState.Open;

	public event Action? Connected;
	public event Action? Disconnected;
	public event Action<string>? ErrorReceived;
	public event Action<TtsServiceMessage>? StatusReceived;
	public event Action<byte[]>? AudioChunkReceived;
	public event Action<string>? Completed;
	public event Action? PongReceived;

	public void Dispose()
	{
		AbortAndDisposeConnection();
	}

	public async Task ConnectAsync( string webSocketUrl, CancellationToken cancellationToken = default )
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsServiceClient] ConnectAsync >>>" );
		app.Logger.WriteLine( $"[TtsServiceClient] URL: {webSocketUrl}" );

		if ( _webSocket != null )
		{
			await DisconnectAsync();
		}

		_webSocket = new ClientWebSocket();
		_receiveCts = new CancellationTokenSource();

		try
		{
			await _webSocket.ConnectAsync( new Uri( webSocketUrl ), cancellationToken );

			app.Logger.WriteLine( "[TtsServiceClient] Connected." );

			Connected?.Invoke();

			_receiveLoopTask = Task.Run( () => ReceiveLoop( _receiveCts.Token ) );
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TtsServiceClient] Connect failed: {exception.Message}" );

			ErrorReceived?.Invoke( exception.Message );

			throw;
		}

		app.Logger.WriteLine( "[TtsServiceClient] <<< ConnectAsync" );
	}

	public async Task DisconnectAsync()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsServiceClient] DisconnectAsync >>>" );

		_receiveCts?.Cancel();

		if ( _webSocket != null )
		{
			try
			{
				if ( _webSocket.State == WebSocketState.Open )
				{
					await _webSocket.CloseAsync( WebSocketCloseStatus.NormalClosure, "Client disconnecting", CancellationToken.None );
				}
			}
			catch
			{
				// ignore close errors
			}
			finally
			{
				_webSocket.Dispose();
				_webSocket = null;
			}
		}

		if ( _receiveLoopTask != null )
		{
			try
			{
				await _receiveLoopTask;
			}
			catch
			{
				// ignore
			}

			_receiveLoopTask = null;
		}

		_receiveCts?.Dispose();
		_receiveCts = null;

		Disconnected?.Invoke();

		app.Logger.WriteLine( "[TtsServiceClient] <<< DisconnectAsync" );
	}

	/// <summary>
	/// Synchronous best-effort abort for app-exit cleanup.
	/// Cancels the receive loop, aborts the WebSocket, and disposes resources
	/// without awaiting any async operations.
	/// </summary>
	public void AbortAndDisposeConnection()
	{
		try { _receiveCts?.Cancel(); } catch { }

		try { _webSocket?.Abort(); } catch { }
		try { _webSocket?.Dispose(); } catch { }
		_webSocket = null;

		_receiveLoopTask = null;

		try { _receiveCts?.Dispose(); } catch { }
		_receiveCts = null;
	}

	public async Task SendSpeakRequestAsync( string text, string? language = null, string? voiceSamplePath = null, int? streamChunkSize = null, int? targetBufferAheadMs = null, bool? enableTextSplitting = null, double? temperature = null, double? speed = null )
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsServiceClient] SendSpeakRequestAsync >>>" );

		var message = new TtsServiceMessage
		{
			Type = "speak",
			RequestId = Guid.NewGuid().ToString( "N" ),
			Text = text,
			Language = language,
			VoiceSamplePath = voiceSamplePath,
			StreamChunkSize = streamChunkSize,
			TargetBufferAheadMs = targetBufferAheadMs,
			EnableTextSplitting = enableTextSplitting,
			Temperature = temperature,
			Speed = speed
		};

		await SendMessageAsync( message );

		app.Logger.WriteLine( "[TtsServiceClient] <<< SendSpeakRequestAsync" );
	}

	public async Task SendCancelAsync()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsServiceClient] SendCancelAsync >>>" );

		var message = new TtsServiceMessage { Type = "cancel" };

		await SendMessageAsync( message );

		app.Logger.WriteLine( "[TtsServiceClient] <<< SendCancelAsync" );
	}

	public async Task SendPingAsync()
	{
		var message = new TtsServiceMessage { Type = "ping" };

		await SendMessageAsync( message );
	}

	private async Task SendMessageAsync( TtsServiceMessage message )
	{
		if ( _webSocket?.State != WebSocketState.Open )
		{
			var app = App.Instance!;

			var currentState = _webSocket?.State.ToString() ?? "null";

			app.Logger.WriteLine( $"[TtsServiceClient] Cannot send '{message.Type}': WebSocket is {currentState}." );

			ErrorReceived?.Invoke( $"Cannot send '{message.Type}': WebSocket is {currentState}." );

			return;
		}

		var json = JsonSerializer.Serialize( message, _jsonOptions );
		var bytes = Encoding.UTF8.GetBytes( json );

		await _sendSemaphore.WaitAsync();

		try
		{
			await _webSocket.SendAsync( new ArraySegment<byte>( bytes ), WebSocketMessageType.Text, true, CancellationToken.None );
		}
		finally
		{
			_sendSemaphore.Release();
		}
	}

	private async Task ReceiveLoop( CancellationToken cancellationToken )
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[TtsServiceClient] ReceiveLoop started." );

		var buffer = new byte[65536];

		try
		{
			while ( !cancellationToken.IsCancellationRequested && _webSocket?.State == WebSocketState.Open )
			{
				using var memoryStream = new System.IO.MemoryStream();

				WebSocketReceiveResult result;

				do
				{
					result = await _webSocket.ReceiveAsync( new ArraySegment<byte>( buffer ), cancellationToken );

					if ( result.MessageType == WebSocketMessageType.Close )
					{
						app.Logger.WriteLine( "[TtsServiceClient] Server closed connection." );

						Disconnected?.Invoke();

						return;
					}

					memoryStream.Write( buffer, 0, result.Count );

				} while ( !result.EndOfMessage );

				if ( result.MessageType == WebSocketMessageType.Binary )
				{
					// Audio chunk

					AudioChunkReceived?.Invoke( memoryStream.ToArray() );
				}
				else if ( result.MessageType == WebSocketMessageType.Text )
				{
					var json = Encoding.UTF8.GetString( memoryStream.ToArray() );

					ProcessJsonMessage( json );
				}
			}
		}
		catch ( OperationCanceledException )
		{
			// expected on disconnect
		}
		catch ( WebSocketException webSocketException )
		{
			app.Logger.WriteLine( $"[TtsServiceClient] WebSocket error: {webSocketException.Message}" );

			ErrorReceived?.Invoke( webSocketException.Message );
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[TtsServiceClient] ReceiveLoop error: {exception.Message}" );

			ErrorReceived?.Invoke( exception.Message );
		}

		app.Logger.WriteLine( "[TtsServiceClient] ReceiveLoop ended." );
	}

	private void ProcessJsonMessage( string json )
	{
		var app = App.Instance!;

		try
		{
			var message = JsonSerializer.Deserialize<TtsServiceMessage>( json, _jsonOptions );

			if ( message == null )
			{
				return;
			}

			switch ( message.Type )
			{
				case "error":
					app.Logger.WriteLine( $"[TtsServiceClient] Error from service: {message.Error}" );
					ErrorReceived?.Invoke( message.Error ?? "Unknown error" );
					break;

				case "status":
					StatusReceived?.Invoke( message );
					break;

				case "completed":
					Completed?.Invoke( message.RequestId ?? string.Empty );
					break;

				case "pong":
					PongReceived?.Invoke();
					break;

				// TODO: Handle "audio_chunk" messages with base64 payload if binary is not used.

				default:
					app.Logger.WriteLine( $"[TtsServiceClient] Unknown message type: {message.Type}" );
					break;
			}
		}
		catch ( JsonException jsonException )
		{
			app.Logger.WriteLine( $"[TtsServiceClient] Failed to parse message: {jsonException.Message}" );
		}
	}
}
