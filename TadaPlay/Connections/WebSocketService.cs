using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using TadaPlay.Websockets.Interface;
using TadaPlay.Websockets.Models;
using TadaPlay.Logger;
using TadaPlay.Contexts.Interfaces;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using TadaPlay.Contexts;

namespace TadaPlay.Websockets
{
    public class WebSocketService : IWebSocketService
    {
        private const string WS_BASE_URI = "ws://openvpn.aoe2.io.vn:8888/";

        private ClientWebSocket _ws; // The actual WebSocket client
        private CancellationTokenSource _receiveCts; // Manages cancellation for the receive loop
        private System.Timers.Timer _pingTimer; // For sending periodic pings
        private System.Timers.Timer _reconnectTimer; // For managing reconnection delays

        private string _currentFullWsUri; // Full URI including token

        private int _reconnectAttempt = 0;
        private bool _isConnecting = false;
        private bool _isExplicitlyDisconnected = false; // Flag to prevent auto-reconnect on user disconnect

        private readonly int[] _reconnectDelays = { 1000, 2000, 5000, 10000, 15000, 30000 }; // ms delays
        private readonly IAppContext appContext;
        private const int MaxReconnectAttempts = 5; // Max auto-reconnect tries before giving up

        private const int PingInterval = 5000; // 5 seconds
        private const int HighPingThreshold = 300; // ms

        // Events for consumers (MainForm) to subscribe to
        public event EventHandler<WebSocketMessageEventArgs> OnMessageReceived;
        public event EventHandler OnConnected;
        public event EventHandler OnDisconnected;
        public event EventHandler<string> OnErrorOccurred; // For general errors and warnings
        public event EventHandler<PingUpdateEventArgs> OnPingUpdate; // For reporting ping latency
        public event EventHandler<string> OnConnectionStatusChanged; // For UI to display connection state
        public event EventHandler<string> OnSessionReplaced; // Account logged in on another PC

        public bool IsConnected => _ws?.State == WebSocketState.Open;

        // Public constructor for Dependency Injection (DI)
        public WebSocketService(IAppContext _appContext)
        {
            // Initialize reconnect timer here, but don't start it yet.
            _reconnectTimer = new System.Timers.Timer { AutoReset = false };
            _reconnectTimer.Elapsed += async (s, e) => // Async lambda for reconnect
            {
                StopReconnectTimer();

                await AttemptConnectInternalAsync();
            };
            appContext = _appContext;
        }

        // --- Connection Management ---
        public void Connect()
        {
            if (_isConnecting)
            {
                DebugLogger.Info("WebSocketService: Already attempting to connect.");
                return;
            }
            if (IsConnected)
            {
                DebugLogger.Info("WebSocketService: Already connected.");
                return;
            }

            string jwtToken = appContext.GetJwtTokenSetting();
            if (string.IsNullOrEmpty(jwtToken))
            {
                DebugLogger.Error("WebSocketService: Cannot connect. JWT token is null or empty in AppContext.");
                OnErrorOccurred?.Invoke(this, "Không có mã thông báo JWT. Vui lòng đăng nhập lại.");
                OnConnectionStatusChanged?.Invoke(this, "Failed: No JWT Token");
                return;
            }

            _currentFullWsUri = $"{WS_BASE_URI}?token={jwtToken}";

            _isExplicitlyDisconnected = false;
            _reconnectAttempt = 0;

            _ = AttemptConnectInternalAsync();
        }

        private async Task AttemptConnectInternalAsync()
        {
            if (_isExplicitlyDisconnected)
            {
                DebugLogger.Info("WebSocketService: Explicitly disconnected, aborting reconnect attempt.");
                return;
            }

            _isConnecting = true;
            OnConnectionStatusChanged?.Invoke(this, $"Connecting (attempt {_reconnectAttempt + 1}/{MaxReconnectAttempts})...");
            DebugLogger.Info($"WebSocketService: Attempting connection ... (attempt {_reconnectAttempt + 1}).");

            if (_ws != null)
            {
                if (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.Connecting)
                {
                    try { _receiveCts?.Cancel(); await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Reconnecting", CancellationToken.None); }
                    catch (Exception ex) { DebugLogger.Warn($"WebSocketService: Error during old WS close for reconnect: {ex.Message}"); }
                }
                _ws.Dispose();
            }
            StopPing();

            _ws = new ClientWebSocket();
            _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);

            _receiveCts?.Dispose();
            _receiveCts = new CancellationTokenSource();

            try
            {
                await _ws.ConnectAsync(new Uri(_currentFullWsUri), _receiveCts.Token);

                _isConnecting = false;
                _reconnectAttempt = 0;
                StopReconnectTimer(); // This will stop the timer, not dispose it.

                DebugLogger.Info("✅ WebSocketService: Connected.");
                OnConnected?.Invoke(this, EventArgs.Empty);
                OnConnectionStatusChanged?.Invoke(this, "Connected");
                StartPing();

                _ = ReceiveLoopAsync(_receiveCts.Token);
            }
            catch (WebSocketException ex)
            {
                _isConnecting = false;
                DebugLogger.Error($"❌ WebSocketService: Connection failed (WebSocketException): {ex.Message}");
                OnErrorOccurred?.Invoke(this, $"Kết nối không thành công: {ex.Message}");
                OnConnectionStatusChanged?.Invoke(this, $"Failed: {ex.Message}");
                HandleConnectionLoss();
            }
            catch (Exception ex)
            {
                _isConnecting = false;
                DebugLogger.Error($"❌ WebSocketService: Connection failed (General Exception): {ex.Message}");
                OnErrorOccurred?.Invoke(this, $"Kết nối gặp lỗi không mong muốn: {ex.Message}");
                OnConnectionStatusChanged?.Invoke(this, $"Failed: {ex.Message}");
                HandleConnectionLoss();
            }
        }

        public async void Disconnect()
        {
            _isExplicitlyDisconnected = true;
            StopReconnectTimer(); // Stop it
            StopPing();

            if (_ws != null && (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.Connecting))
            {
                _receiveCts?.Cancel();
                try
                {
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Client initiated disconnect", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    DebugLogger.Warn($"WebSocketService: Error during clean close: {ex.Message}");
                }
            }
            _ws?.Dispose();
            _ws = null;
            DebugLogger.Info("WebSocketService: Explicitly disconnected and disposed.");
            OnConnectionStatusChanged?.Invoke(this, "Disconnected (User action)");
            OnDisconnected?.Invoke(this, EventArgs.Empty);
        }

        private void HandleConnectionLoss()
        {
            if (_isExplicitlyDisconnected) return;

            OnDisconnected?.Invoke(this, EventArgs.Empty);

            _reconnectAttempt++;
            if (_reconnectAttempt > MaxReconnectAttempts)
            {
                DebugLogger.Error($"WebSocketService: Exceeded max reconnect attempts ({MaxReconnectAttempts}). Giving up.");
                OnErrorOccurred?.Invoke(this, $"Kết nối không ổn định, đã thử lại {MaxReconnectAttempts} lần nhưng không thành công. Vui lòng kiểm tra mạng của bạn.");
                OnConnectionStatusChanged?.Invoke(this, "Failed to connect (Max retries)");
                _isConnecting = false;
                _reconnectAttempt = 0;
                return;
            }

            int delay = _reconnectDelays[Math.Min(_reconnectAttempt - 1, _reconnectDelays.Length - 1)];
            DebugLogger.Info($"WebSocketService: Attempting reconnect in {delay}ms (attempt {_reconnectAttempt})...");
            OnConnectionStatusChanged?.Invoke(this, $"Reconnecting in {delay / 1000}s (attempt {_reconnectAttempt})...");

            // Stop any *running* timer before setting interval and starting.
            // _reconnectTimer will always be non-null here as it's initialized in the constructor.
            _reconnectTimer.Stop();
            _reconnectTimer.Interval = delay;
            _reconnectTimer.Start();
        }

        private void StopReconnectTimer()
        {
            _reconnectTimer?.Stop();
        }

        // --- Sending Messages ---
        public async Task<bool> SendMessageAsync(object message)
        {
            if (!IsConnected)
            {
                // Logged, but NOT raised as an error: see the note on SendRawAsync's guard.
                DebugLogger.Warn("WebSocketService: Attempted to send message, but not connected.");
                return false;
            }
            try
            {
                string json = JsonConvert.SerializeObject(message);
                await SendRawAsync(json);
                DebugLogger.Info($"📤 WebSocketService: Sent message: {json}"); // Changed to DebugLogger.Info
            }
            catch (Exception ex)
            {
                DebugLogger.Error($"WebSocketService: Error sending message: {ex.Message}"); // Changed to DebugLogger.Error
                OnErrorOccurred?.Invoke(this, $"Lỗi gửi tin nhắn: {ex.Message}");

                return false;
            }

            return true; // Indicate success
        }

        public async Task<bool> SendRawAsync(string message)
        {
            if (!IsConnected)
            {
                // Not an error, so it does not raise one. "Not connected" is a STATE, not a
                // failure: the socket connects a moment after login and reconnects on its own
                // after a drop, and OnDisconnected already tells the UI about both.
                //
                // Raising it here put a red "Lỗi kết nối" toast in front of the player every
                // time a routine periodic send happened to land while the socket was down. At
                // login that is guaranteed: MatchStatusPublisher's first publish runs about half
                // a second BEFORE the socket starts connecting, so everyone saw the popup on
                // every single login. During a real outage it was worse - one toast per publish,
                // every few seconds, for as long as the drop lasted.
                //
                // The caller gets false and can decide; nothing is hidden, it is still logged.
                DebugLogger.Warn("WebSocketService: Attempted to send raw message, but not connected.");
                return false;
            }
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(message);
                await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
                DebugLogger.Info($"📤 WebSocketService: Sent raw message: {message.Substring(0, Math.Min(message.Length, 50))}..."); // Changed to DebugLogger.Info
            }
            catch (Exception ex)
            {
                DebugLogger.Error($"WebSocketService: Error sending raw message: {ex.Message}"); // Changed to DebugLogger.Error
                OnErrorOccurred?.Invoke(this, $"Lỗi gửi tin nhắn (raw): {ex.Message}");

                return false; // Indicate failure
            }

            return true; // Indicate success
        }

        // --- Ping/Pong Logic ---
        public void StartPing()
        {
            if (_pingTimer == null)
            {
                _pingTimer = new System.Timers.Timer(PingInterval);
                _pingTimer.Elapsed += async (s, e) => await SendPingAsync(); // Async lambda for ping
            }
            _pingTimer.Start();
            DebugLogger.Info("WebSocketService: Ping timer started.");
        }

        public void StopPing()
        {
            _pingTimer?.Stop();
            _pingTimer?.Dispose();
            _pingTimer = null;
            DebugLogger.Info("WebSocketService: Ping timer stopped and disposed.");
        }

        private async Task SendPingAsync()
        {
            if (_ws != null && _ws.State == WebSocketState.Open)
            {
                long ts = GetUnixTimeMilliseconds();
                var pingMsg = new { ping = true, ts = ts };
                string json = JsonConvert.SerializeObject(pingMsg);
                await SendRawAsync(json);
                DebugLogger.Info("📡 WebSocketService: Ping sent");
            }
        }

        // --- Receiving Messages ---
        private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
        {
            // Read chunk size, not a message size limit - a user_list broadcast (all online users'
            // id/username/full_name/ip/status) commonly exceeds this once several users are online,
            // so it arrives as multiple frames that must be reassembled below (result.EndOfMessage)
            // before parsing. Reading only the first frame silently truncated/dropped those larger
            // broadcasts, which is why some online users would intermittently not show up.
            var buffer = new byte[1024 * 4];
            try
            {
                while (_ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
                {
                    using var messageStream = new MemoryStream();
                    WebSocketReceiveResult result;
                    bool stop = false;

                    do
                    {
                        try
                        {
                            result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                            DebugLogger.Info("WebSocketService: Receive operation cancelled."); // Changed to DebugLogger.Info
                            stop = true;
                            break; // Exit loop if cancelled
                        }
                        catch (WebSocketException ex)
                        {
                            DebugLogger.Error($"WebSocketService: Receive error (WebSocketException): {ex.Message}"); // Changed to DebugLogger.Error
                            HandleConnectionLoss(); // Attempt reconnect on receive errors
                            stop = true;
                            break; // Exit loop on error
                        }
                        catch (Exception ex)
                        {
                            DebugLogger.Error($"WebSocketService: Unhandled error during receive: {ex.Message}"); // Changed to DebugLogger.Error
                            OnErrorOccurred?.Invoke(this, $"Unhandled receive error: {ex.Message}");
                            HandleConnectionLoss();
                            stop = true;
                            break;
                        }

                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            DebugLogger.Info($"WebSocketService: Received close frame. Status: {result.CloseStatus}, Reason: {result.CloseStatusDescription}"); // Changed to DebugLogger.Info
                            stop = true;
                            break; // Exit receive loop
                        }

                        messageStream.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (stop) break;

                    if (messageStream.Length > 0)
                    {
                        var message = Encoding.UTF8.GetString(messageStream.ToArray());
                        HandleIncomingMessage(message); // Process the fully-reassembled message
                    }
                }
            }
            catch (Exception ex)
            {
                DebugLogger.Fatal($"WebSocketService: Critical error in receive loop: {ex.Message}"); // Changed to DebugLogger.Fatal
                OnErrorOccurred?.Invoke(this, $"Critical error in receive loop: {ex.Message}");
            }
            finally
            {
                if (_ws != null && _ws.State != WebSocketState.Closed && _ws.State != WebSocketState.Aborted && !_isExplicitlyDisconnected)
                {
                    DebugLogger.Info("WebSocketService: Receive loop exited, handling connection loss."); // Changed to DebugLogger.Info
                    HandleConnectionLoss();
                }
                else if (_ws == null || _ws.State == WebSocketState.Closed || _ws.State == WebSocketState.Aborted)
                {
                    DebugLogger.Info("WebSocketService: Receive loop exited due to closed/aborted state or null WebSocket."); // Changed to DebugLogger.Info
                }
            }
        }

        private void HandleIncomingMessage(string json)
        {
            try
            {
                var data = JObject.Parse(json);

                // Another PC logged in to this account. The server closes the socket right after
                // this message, and reconnecting would only be refused again - so stop here,
                // before the close frame arrives and HandleConnectionLoss schedules a retry.
                //
                // "kicked" (an admin blocked this account) is handled the same way: log out, take
                // the VPN down and show the server's reason. Reconnecting would be refused too.
                string messageType = data["type"]?.ToString();
                if (messageType == "session_replaced" || messageType == "kicked")
                {
                    _isExplicitlyDisconnected = true;
                    StopReconnectTimer();
                    StopPing();
                    string reason = data["message"]?.ToString();
                    bool kicked = messageType == "kicked";
                    DebugLogger.Warn(kicked
                        ? $"WebSocketService: Kicked by an admin: {reason}"
                        : $"WebSocketService: Session replaced by a login elsewhere: {reason}");
                    OnSessionReplaced?.Invoke(this, !string.IsNullOrWhiteSpace(reason) ? reason
                        : kicked ? "Bạn đã bị quản trị viên đăng xuất. Tài khoản tạm thời bị khóa, vui lòng liên hệ BTC."
                        : "Tài khoản của bạn đã được đăng nhập trên máy khác.");
                    return;
                }

                if (data["pong"] != null && data["ts"] != null)
                {
                    long tsSent = data["ts"].ToObject<long>();
                    long now = GetUnixTimeMilliseconds();
                    long pingMs = now - tsSent;

                    // Kept as a diagnostic only. The round trip used to be shown in Home and
                    // to raise "your connection is unstable" once it stayed high - but a
                    // number nobody could act on, and a warning that fired on ordinary VPN
                    // jitter, cost attention without ever telling anyone something useful.
                    DebugLogger.Info($"📡 WebSocketService: Ping received: {pingMs} ms");
                    OnPingUpdate?.Invoke(this, new PingUpdateEventArgs(pingMs, pingMs > HighPingThreshold));
                }
                appContext.ProcessWebSocketMessage(json);
                // Raise event for all other messages (user_list, etc.)
                OnMessageReceived?.Invoke(this, new WebSocketMessageEventArgs(json));
            }
            catch (Exception ex)
            {
                DebugLogger.Error($"⚠️ WebSocketService: Lỗi phân tích JSON hoặc xử lý tin nhắn: {ex.Message}"); // Changed to DebugLogger.Error
                OnErrorOccurred?.Invoke(this, $"Lỗi xử lý tin nhắn từ server: {ex.Message}");
            }
        }

        private long GetUnixTimeMilliseconds()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        // --- IDisposable Implementation ---
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Dispose managed resources
                Disconnect(); // Ensure disconnected cleanly
                _reconnectTimer?.Dispose();
                _pingTimer?.Dispose();
                _receiveCts?.Dispose(); // Dispose the cancellation token source
            }
            // No unmanaged resources in this class that require explicit handling
        }

        public async void RefreshAsync()
        {
            await SendMessageAsync(new { refresh = "refresh" });
        }

        // Finalizer (destructor)
        ~WebSocketService()
        {
            Dispose(false);
        }
    }
}
