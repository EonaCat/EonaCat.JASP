using System;
using System.Net;
using System.Net.Sockets;

namespace EonaCat.JASP.Models
{
    public class ClientInfo
    {
        public string Username { get; set; }
        public string ClientId { get; set; }
        public IPEndPoint RemoteEndPoint { get; set; }
        public DateTime ConnectedAt { get; set; }
        public Socket Socket { get; set; }

        public ClientInfo()
        {
            ConnectedAt = DateTime.UtcNow;
        }
    }
}