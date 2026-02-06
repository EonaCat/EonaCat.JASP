using EonaCat.JASP.EventArguments;
using EonaCat.JASP.Models;
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EonaCat.JASP
{
    public class NetworkClient
    {
        public event EventHandler<DataReceivedEventArgs> DataReceived;
        public event EventHandler<EventArguments.ErrorEventArgs> ErrorOccurred;
        public event EventHandler Connected;
        public event EventHandler Disconnected;

        private readonly ProtocolType _protocolType;
        private readonly string _serverAddress;
        private readonly int _port;
        private Socket _socket;
        private CancellationTokenSource _cts;
        private readonly NetworkStats _stats;
        private readonly BufferPool _bufferPool;
        private bool _isConnected;

        // Authentication
        private readonly string _username;
        private readonly string _password;

        // Encryption
        private readonly bool _useAES;
        private byte[] _aesKey;
        private byte[] _aesIV;

        // Configuration
        private const int BufferSize = 8192;

        public string Username => _username;
        public bool IsConnected => _isConnected;

        public NetworkClient(
            ProtocolType protocolType,
            string serverAddress,
            int port,
            string username = null,
            string password = null,
            bool useAES = false)
        {
            _protocolType = protocolType;
            _serverAddress = serverAddress;
            _port = port;
            _username = username ?? Guid.NewGuid().ToString();
            _password = password;
            _useAES = useAES;

            _stats = new NetworkStats();
            _bufferPool = new BufferPool(BufferSize, 100);
        }

        public async Task ConnectAsync()
        {
            _cts = new CancellationTokenSource();
            _stats.StartTime = DateTime.UtcNow;

            if (_protocolType == ProtocolType.TCP)
            {
                await ConnectTcpAsync();
            }
            else
            {
                ConnectUdp();
            }

            _isConnected = true;
            OnConnected();
        }

        public void Disconnect()
        {
            _isConnected = false;

            if (_protocolType == ProtocolType.TCP && _socket != null)
            {
                try
                {
                    var disconnectMsg = new NetworkMessage
                    {
                        Type = MessageType.Disconnect,
                        FromUsername = _username
                    };
                    SendMessage(disconnectMsg);
                }
                catch { }
            }

            _cts?.Cancel();
            _socket?.Close();
            _socket?.Dispose();
            OnDisconnected();
        }

        public void SendData(byte[] data)
        {
            var message = new NetworkMessage
            {
                Type = MessageType.Data,
                FromUsername = _username,
                Data = data
            };

            SendMessage(message);
        }

        public void SendString(string text)
        {
            SendData(Encoding.UTF8.GetBytes(text));
        }

        public void SendToClient(string targetUsername, byte[] data)
        {
            var message = new NetworkMessage
            {
                Type = MessageType.DirectMessage,
                FromUsername = _username,
                ToUsername = targetUsername,
                Data = data
            };

            SendMessage(message);
        }

        public void SendToClient(string targetUsername, string text)
        {
            SendToClient(targetUsername, Encoding.UTF8.GetBytes(text));
        }

        public NetworkStats GetStats()
        {
            _stats.ActiveConnections = _isConnected ? 1 : 0;
            return _stats;
        }

        private async Task ConnectTcpAsync()
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            _socket.NoDelay = true; // Disable Nagle's algorithm
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            var ipAddress = IPAddress.Parse(_serverAddress);
            await _socket.ConnectAsync(ipAddress, _port);

            // Authenticate if password is provided
            if (!string.IsNullOrEmpty(_password))
            {
                await AuthenticateAsync();
            }

            // Receive AES keys if encryption is enabled
            if (_useAES)
            {
                await ReceiveAESKeys(_cts.Token);
            }

            // Start receiving
            _ = Task.Run(() => ReceiveTcpMessages(_cts.Token), _cts.Token);
        }

        private async Task AuthenticateAsync()
        {
            var authData = $"{_username}|{_password}";
            var authMessage = new NetworkMessage
            {
                Type = MessageType.Authentication,
                FromUsername = _username,
                Data = Encoding.UTF8.GetBytes(authData)
            };

            var serialized = MessageSerializer.Serialize(authMessage, false, null, null);
            await _socket.SendAsync(new ArraySegment<byte>(serialized), SocketFlags.None);
        }

        private async Task ReceiveAESKeys(CancellationToken token)
        {
            try
            {
                // Receive key exchange message
                var lengthBytes = new byte[4];
                await ReceiveExactly(_socket, lengthBytes, 4, token);
                var messageLength = BitConverter.ToInt32(lengthBytes, 0);

                var messageData = new byte[messageLength];
                await ReceiveExactly(_socket, messageData, messageLength, token);

                var keyMessage = MessageSerializer.Deserialize(messageData, false, null, null);

                // Extract keys (in production, use secure key exchange)
                _aesKey = new byte[32]; // 256-bit key
                _aesIV = new byte[16];  // 128-bit IV

                Array.Copy(keyMessage.Data, 0, _aesKey, 0, 32);
                Array.Copy(keyMessage.Data, 32, _aesIV, 0, 16);
            }
            catch (Exception ex)
            {
                OnError(ex, "Error receiving AES keys");
            }
        }

        private async Task ReceiveTcpMessages(CancellationToken token)
        {
            var buffer = _bufferPool.Rent();

            try
            {
                while (!token.IsCancellationRequested && _socket.Connected && _isConnected)
                {
                    try
                    {
                        // Read message length
                        var lengthBytes = new byte[4];
                        var received = await ReceiveExactly(_socket, lengthBytes, 4, token);
                        if (received == 0)
                        {
                            break;
                        }

                        var messageLength = BitConverter.ToInt32(lengthBytes, 0);
                        if (messageLength <= 0 || messageLength > 10_000_000)
                        {
                            break;
                        }

                        // Read message payload
                        var messageData = messageLength <= BufferSize ? buffer : new byte[messageLength];
                        received = await ReceiveExactly(_socket, messageData, messageLength, token);
                        if (received == 0)
                        {
                            break;
                        }

                        var payload = new byte[messageLength];
                        Array.Copy(messageData, payload, messageLength);

                        // Process message
                        ProcessMessage(payload);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        OnError(ex, "Error receiving TCP message");
                        break;
                    }
                }
            }
            finally
            {
                _bufferPool.Return(buffer);
                if (_isConnected)
                {
                    Disconnect();
                }
            }
        }

        private async Task<int> ReceiveExactly(Socket socket, byte[] buffer, int length, CancellationToken token)
        {
            int totalReceived = 0;
            while (totalReceived < length && !token.IsCancellationRequested)
            {
                var received = await socket.ReceiveAsync(
                    new ArraySegment<byte>(buffer, totalReceived, length - totalReceived),
                    SocketFlags.None);

                if (received == 0)
                {
                    return 0;
                }

                totalReceived += received;
            }
            return totalReceived;
        }

        private void ConnectUdp()
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);

            var ipAddress = IPAddress.Parse(_serverAddress);
            _socket.Connect(ipAddress, _port);

            _ = Task.Run(() => ReceiveUdpMessages(_cts.Token), _cts.Token);
        }

        private async Task ReceiveUdpMessages(CancellationToken token)
        {
            var buffer = new byte[BufferSize];

            while (!token.IsCancellationRequested && _isConnected)
            {
                try
                {
                    var received = await _socket.ReceiveAsync(
                        new ArraySegment<byte>(buffer),
                        SocketFlags.None);

                    if (received > 4)
                    {
                        var messageLength = BitConverter.ToInt32(buffer, 0);
                        var payload = new byte[messageLength];
                        Array.Copy(buffer, 4, payload, 0, messageLength);

                        ProcessMessage(payload);
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    OnError(ex, "Error receiving UDP message");
                }
            }
        }

        private void ProcessMessage(byte[] payload)
        {
            try
            {
                var message = MessageSerializer.Deserialize(payload, _useAES, _aesKey, _aesIV);

                _stats.MessagesReceived++;
                _stats.BytesReceived += payload.Length;

                OnDataReceived(message.FromUsername, message.Data, message);
            }
            catch (Exception ex)
            {
                OnError(ex, "Error processing message");
            }
        }

        private void SendMessage(NetworkMessage message)
        {
            try
            {
                if (!_isConnected)
                {
                    return;
                }

                var serialized = MessageSerializer.Serialize(message, _useAES, _aesKey, _aesIV);

                if (_protocolType == ProtocolType.TCP)
                {
                    _socket.Send(serialized);
                }
                else
                {
                    _socket.Send(serialized);
                }

                _stats.MessagesSent++;
                _stats.BytesSent += serialized.Length;
            }
            catch (Exception ex)
            {
                OnError(ex, "Error sending message");
            }
        }

        protected virtual void OnDataReceived(string fromUsername, byte[] data, NetworkMessage message)
        {
            DataReceived?.Invoke(this, new DataReceivedEventArgs
            {
                FromUsername = fromUsername,
                Data = data,
                Message = message
            });
        }

        protected virtual void OnError(Exception ex, string message)
        {
            _stats.Errors++;
            ErrorOccurred?.Invoke(this, new EventArguments.ErrorEventArgs
            {
                Exception = ex,
                Message = message
            });
        }

        protected virtual void OnConnected()
        {
            Connected?.Invoke(this, EventArgs.Empty);
        }

        protected virtual void OnDisconnected()
        {
            Disconnected?.Invoke(this, EventArgs.Empty);
        }
    }
}