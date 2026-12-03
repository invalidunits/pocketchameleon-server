using System;
using System.Buffers;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace WarButBetterBackend
{
    public class ClientSession : IDisposable
    {
        public readonly CancellationTokenSource cancellationTokenSource;
        public readonly WebSocket webSocket;
        public bool Disposed { get; private set; }
        public bool Active => !networkTask.IsCompleted;
        private Task networkTask;
        public Task Completion => networkTask;
        private readonly ILogger<ClientSession> _logger;
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        /// <summary>Largest message (in bytes) accepted from a client.</summary>
        public const int MaxMessageSize = 64 * 1024;

        public ClientSession(WebSocket webSocket, ILogger<ClientSession> logger)
        {
            this.webSocket = webSocket;
            this.cancellationTokenSource = new CancellationTokenSource();
            _logger = logger;
            networkTask = Task.Run(Run);
            _logger.LogInformation("ClientSession created. WebSocket state: {State}.", webSocket.State);
        }  

        public delegate Task RecieveData_t(ClientSession client, ReadOnlyMemory<byte> data, WebSocketReceiveResult result);
        public event RecieveData_t RecieveData = static (_, _, _) => Task.CompletedTask;
        public event Action<ClientSession> Closed = delegate { };

        public async Task Run()
        {
            _logger.LogDebug("ClientSession network loop starting.");
            try
            {
                const int clientBufferSize = 256;
                var message = new ArrayBufferWriter<byte>(clientBufferSize);
                byte[] _buffer = ArrayPool<byte>.Shared.Rent(clientBufferSize);
                try
                {
                    while (!cancellationTokenSource.IsCancellationRequested && webSocket.State != WebSocketState.Closed && webSocket.State != WebSocketState.Aborted)
                    {
                        WebSocketReceiveResult webSocketReceiveResult = await webSocket.ReceiveAsync(
                                new ArraySegment<byte>(_buffer, 0, clientBufferSize),
                                cancellationTokenSource.Token);

                        if (webSocketReceiveResult.MessageType == WebSocketMessageType.Close)
                        {
                            _logger.LogInformation("Received close frame from client: {CloseStatusDescription}", webSocketReceiveResult.CloseStatusDescription);
                            break;
                        }

                        // A single websocket message can arrive in several frames; buffer until it's complete.
                        message.Write(new ReadOnlySpan<byte>(_buffer, 0, webSocketReceiveResult.Count));
                        if (message.WrittenCount > MaxMessageSize)
                        {
                            _logger.LogWarning("Client message exceeded {MaxMessageSize} bytes; closing.", MaxMessageSize);
                            await TryCloseAsync(WebSocketCloseStatus.MessageTooBig, "message-too-big");
                            return;
                        }

                        if (!webSocketReceiveResult.EndOfMessage)
                        {
                            continue;
                        }

                        _logger.LogDebug("Received {Count} byte(s) from client.", message.WrittenCount);
                        var completeResult = new WebSocketReceiveResult(message.WrittenCount, webSocketReceiveResult.MessageType, true);
                        await RecieveData(this, message.WrittenMemory, completeResult);
                        message.Clear();
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(_buffer);
                }

                _logger.LogInformation("ClientSession loop ended. Closing with NormalClosure.");
                await TryCloseAsync(WebSocketCloseStatus.NormalClosure, "session-complete");
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("ClientSession network loop canceled.");
                await TryCloseAsync(WebSocketCloseStatus.NormalClosure, "session-canceled");
            }
            catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
            {
                _logger.LogInformation("Client disconnected without a close handshake.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled exception in ClientSession network loop. Closing with InternalServerError.");
                await TryCloseAsync(WebSocketCloseStatus.InternalServerError, "session-error");
                webSocket.Abort();
            }
            finally
            {
                _logger.LogDebug("ClientSession firing Closed event.");
                Closed(this);
            }
            
        }

        /// <summary>
        /// Sends a complete text message. WebSocket only allows one send at a time,
        /// so all outgoing traffic for this client goes through here.
        /// </summary>
        public async Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            await _sendLock.WaitAsync(cancellationToken);
            try
            {
                if (webSocket.State != WebSocketState.Open)
                {
                    return;
                }

                await webSocket.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                _logger.LogDebug(ex, "Failed to send to client (state: {State}).", webSocket.State);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private async Task TryCloseAsync(WebSocketCloseStatus status, string description)
        {
            if (webSocket.State != WebSocketState.Open && webSocket.State != WebSocketState.CloseReceived)
            {
                return;
            }

            try
            {
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await webSocket.CloseAsync(status, description, cancellation.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                _logger.LogDebug(ex, "Close handshake failed (state: {State}).", webSocket.State);
            }
        }

        public void Dispose()
        {
            lock (this)
            {
                if (!Disposed)
                {
                    _logger.LogInformation("Disposing ClientSession. WebSocket state: {State}.", webSocket.State);
                    cancellationTokenSource.Cancel();
                    networkTask.Wait();

                    if (webSocket.State != WebSocketState.Closed)
                    {
                        _logger.LogDebug("WebSocket not closed on dispose (state: {State}); aborting.", webSocket.State);
                        webSocket.Abort();
                        webSocket.Dispose();
                    }

                    Disposed = true;
                    _logger.LogInformation("ClientSession disposed.");
                }
            }
        }
    }
}