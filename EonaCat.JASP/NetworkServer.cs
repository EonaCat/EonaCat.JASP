using EonaCat.JASP.EventArguments;
using EonaCat.JASP.Helpers;
using EonaCat.JASP.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EonaCat.JASP
{
    public class NetworkServer
    {
        public event EventHandler<DataReceivedEventArgs> DataReceived;
        public event EventHandler<EventArguments.ErrorEventArgs> ErrorOccurred;
        public event EventHandler<ClientConnectedEventArgs> ClientConnected;
        public event EventHandler<ClientConnectedEventArgs> ClientDisconnected;



        private readonly ProtocolType _protocolType;
        private readonly int _port;
        private Socket _listener;
        private CancellationTokenSource _cts;
        private readonly ConcurrentDictionary<string, ClientInfo> _clients;
        private readonly NetworkStats _stats;
        private readonly BufferPool _bufferPool;

        // Authentication
        private readonly string _serverUsername;
        private readonly string _serverPassword;
        private readonly bool _requireAuth;

        // Encryption
        private readonly bool _useAES;
        private byte[] _aesKey;
        private byte[] _aesIV;

        // Configuration
        private const int BufferSize = 8192;
        private const int MaxPendingConnections = 100;

        public NetworkServer(
            ProtocolType protocolType,
            int port,
            string username = null,
            string password = null,
            bool useAES = false)
        {
            _protocolType = protocolType;
            _port = port;
            _clients = new ConcurrentDictionary<string, ClientInfo>();
            _stats = new NetworkStats();
            _bufferPool = new BufferPool(BufferSize, 1000);

            _serverUsername = username;
            _serverPassword = password;
            _requireAuth = !string.IsNullOrEmpty(password);

            _useAES = useAES;
            if (_useAES)
            {
                _aesKey = EncryptionHelper.GenerateAESKey();
                _aesIV = EncryptionHelper.GenerateAESIV();
            }
        }

        public void Start()
        {
            _cts = new CancellationTokenSource();
            _stats.StartTime = DateTime.UtcNow;

            if (_protocolType == ProtocolType.TCP)
            {
                StartTcpServer();
            }
            else
            {
                StartUdpServer();
            }
        }

        public void Stop()
        {
            _cts?.Cancel();
            _listener?.Close();
            _listener?.Dispose();

            foreach (var client in _clients.Values)
            {
                try
                {
                    client.Socket?.Close();
                    client.Socket?.Dispose();
                }
                catch { }
            }

            _clients.Clear();
        }

        public void SendToClient(string username, byte[] data)
        {
            if (_clients.TryGetValue(username, out var client))
            {
                var message = new NetworkMessage
                {
                    Type = MessageType.Data,
                    FromUsername = _serverUsername ?? "Server",
                    ToUsername = username,
                    Data = data
                };

                SendMessage(client, message);
            }
        }

        public void SendToClient(string username, string text)
        {
            SendToClient(username, Encoding.UTF8.GetBytes(text));
        }

        public void BroadcastData(byte[] data, string excludeUsername = null)
        {
            foreach (var client in _clients.Values)
            {
                if (client.Username != excludeUsername)
                {
                    SendToClient(client.Username, data);
                }
            }
        }

        public void BroadcastString(string text, string excludeUsername = null)
        {
            BroadcastData(Encoding.UTF8.GetBytes(text), excludeUsername);
        }

        public NetworkStats GetStats()
        {
            _stats.ActiveConnections = _clients.Count;
            return _stats;
        }

        public List<ClientInfo> GetConnectedClients()
        {
            return _clients.Values.ToList();
        }

        public byte[] GetAESKey() => _aesKey;
        public byte[] GetAESIV() => _aesIV;

        private void StartTcpServer()
        {
            _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            _listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Bind(new IPEndPoint(IPAddress.Any, _port));
            _listener.Listen(MaxPendingConnections);

            Task.Run(() => AcceptTcpClients(_cts.Token), _cts.Token);
        }

        private async Task AcceptTcpClients(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var clientSocket = await _listener.AcceptAsync();
                    _ = Task.Run(() => HandleTcpClient(clientSocket, token), token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    OnError(ex, "Error accepting TCP client");
                }
            }
        }

        private async Task HandleTcpClient(Socket clientSocket, CancellationToken token)
        {
            var clientId = Guid.NewGuid().ToString();
            ClientInfo clientInfo = null;

            try
            {
                clientSocket.NoDelay = true; // Disable Nagle's algorithm for low latency
                clientSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

                clientInfo = new ClientInfo
                {
                    ClientId = clientId,
                    Socket = clientSocket,
                    RemoteEndPoint = (IPEndPoint)clientSocket.RemoteEndPoint,
                    Username = clientId
                };

                // Handle authentication if required
                if (_requireAuth)
                {
                    if (!await AuthenticateClient(clientSocket, clientInfo, token))
                    {
                        clientSocket.Close();
                        return;
                    }
                }

                _clients.TryAdd(clientInfo.Username, clientInfo);
                OnClientConnected(clientInfo.Username, clientInfo.ClientId);

                // Send AES keys if encryption is enabled
                if (_useAES)
                {
                    await SendAESKeys(clientSocket, token);
                }

                // Receive loop
                var buffer = _bufferPool.Rent();
                try
                {
                    while (!token.IsCancellationRequested && clientSocket.Connected)
                    {
                        // Read message length (4 bytes)
                        var lengthBytes = new byte[4];
                        var received = await ReceiveExactly(clientSocket, lengthBytes, 4, token);
                        if (received == 0)
                        {
                            break;
                        }

                        var messageLength = BitConverter.ToInt32(lengthBytes, 0);
                        if (messageLength <= 0 || messageLength > 10_000_000)
                        {
                            break; // Sanity check
                        }

                        // Read message payload
                        var messageData = messageLength <= BufferSize ? buffer : new byte[messageLength];
                        received = await ReceiveExactly(clientSocket, messageData, messageLength, token);
                        if (received == 0)
                        {
                            break;
                        }

                        var payload = new byte[messageLength];
                        Array.Copy(messageData, payload, messageLength);

                        // Process message
                        await ProcessMessage(payload, clientInfo, token);
                    }
                }
                finally
                {
                    _bufferPool.Return(buffer);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                OnError(ex, $"Error handling TCP client {clientInfo?.Username}");
            }
            finally
            {
                if (clientInfo != null)
                {
                    _clients.TryRemove(clientInfo.Username, out _);
                    OnClientDisconnected(clientInfo.Username, clientInfo.ClientId);
                }

                try
                {
                    clientSocket?.Close();
                    clientSocket?.Dispose();
                }
                catch { }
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

        private async Task<bool> AuthenticateClient(Socket socket, ClientInfo clientInfo, CancellationToken token)
        {
            try
            {
                // Receive auth message
                var lengthBytes = new byte[4];
                await ReceiveExactly(socket, lengthBytes, 4, token);
                var messageLength = BitConverter.ToInt32(lengthBytes, 0);

                var messageData = new byte[messageLength];
                await ReceiveExactly(socket, messageData, messageLength, token);

                var authMessage = MessageSerializer.Deserialize(messageData, _useAES, _aesKey, _aesIV);

                if (authMessage.Type != MessageType.Authentication)
                {
                    return false;
                }

                var authData = Encoding.UTF8.GetString(authMessage.Data);
                var parts = authData.Split('|');

                if (parts.Length < 2)
                {
                    return false;
                }

                var username = parts[0];
                var password = parts[1];

                if (password != _serverPassword)
                {
                    return false;
                }

                clientInfo.Username = username;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task SendAESKeys(Socket socket, CancellationToken token)
        {
            var keyData = new byte[_aesKey.Length + _aesIV.Length];
            Array.Copy(_aesKey, 0, keyData, 0, _aesKey.Length);
            Array.Copy(_aesIV, 0, keyData, _aesKey.Length, _aesIV.Length);

            var message = new NetworkMessage
            {
                Type = MessageType.Acknowledgment,
                FromUsername = "Server",
                Data = keyData
            };

            var serialized = MessageSerializer.Serialize(message, false, null, null);
            await socket.SendAsync(new ArraySegment<byte>(serialized), SocketFlags.None);
        }

        private void StartUdpServer()
        {
            _listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            _listener.Bind(new IPEndPoint(IPAddress.Any, _port));

            Task.Run(() => ReceiveUdpMessages(_cts.Token), _cts.Token);
        }

        private async Task ReceiveUdpMessages(CancellationToken token)
        {
            var buffer = new byte[BufferSize];

            while (!token.IsCancellationRequested)
            {
                try
                {
                    var result = await _listener.ReceiveFromAsync(
                        new ArraySegment<byte>(buffer),
                        SocketFlags.None,
                        new IPEndPoint(IPAddress.Any, 0));

                    var receivedBytes = result.ReceivedBytes;
                    var remoteEndPoint = (IPEndPoint)result.RemoteEndPoint;

                    if (receivedBytes > 4)
                    {
                        var messageLength = BitConverter.ToInt32(buffer, 0);
                        var payload = new byte[messageLength];
                        Array.Copy(buffer, 4, payload, 0, messageLength);

                        // Get or create client info
                        var clientKey = remoteEndPoint.ToString();
                        var clientInfo = _clients.GetOrAdd(clientKey, _ => new ClientInfo
                        {
                            ClientId = Guid.NewGuid().ToString(),
                            RemoteEndPoint = remoteEndPoint,
                            Username = clientKey
                        });

                        await ProcessMessage(payload, clientInfo, token);
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    OnError(ex, "Error receiving UDP message");
                }
            }
        }

        private async Task ProcessMessage(byte[] payload, ClientInfo clientInfo, CancellationToken token)
        {
            try
            {
                var message = MessageSerializer.Deserialize(payload, _useAES, _aesKey, _aesIV);

                _stats.MessagesReceived++;
                _stats.BytesReceived += payload.Length;

                switch (message.Type)
                {
                    case MessageType.Data:
                        OnDataReceived(message.FromUsername, message.Data, message);
                        break;

                    case MessageType.DirectMessage:
                        // Route to specific client
                        if (_clients.TryGetValue(message.ToUsername, out var targetClient))
                        {
                            await Task.Run(() => SendMessage(targetClient, message), token);
                        }
                        break;

                    case MessageType.Disconnect:
                        _clients.TryRemove(clientInfo.Username, out _);
                        break;
                }
            }
            catch (Exception ex)
            {
                OnError(ex, "Error processing message");
            }
        }

        private void SendMessage(ClientInfo client, NetworkMessage message)
        {
            try
            {
                var serialized = MessageSerializer.Serialize(message, _useAES, _aesKey, _aesIV);

                if (_protocolType == ProtocolType.TCP && client.Socket != null)
                {
                    client.Socket.Send(serialized);
                }
                else if (_protocolType == ProtocolType.UDP && client.RemoteEndPoint != null)
                {
                    _listener.SendTo(serialized, client.RemoteEndPoint);
                }

                _stats.MessagesSent++;
                _stats.BytesSent += serialized.Length;
            }
            catch (Exception ex)
            {
                OnError(ex, $"Error sending message to {client.Username}");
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

        protected virtual void OnClientConnected(string username, string clientId)
        {
            ClientConnected?.Invoke(this, new ClientConnectedEventArgs
            {
                Username = username,
                ClientId = clientId
            });
        }

        protected virtual void OnClientDisconnected(string username, string clientId)
        {
            ClientDisconnected?.Invoke(this, new ClientConnectedEventArgs
            {
                Username = username,
                ClientId = clientId
            });
        }     
    }
}