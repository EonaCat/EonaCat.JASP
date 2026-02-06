using System;

namespace EonaCat.JASP.Models
{
    public class NetworkMessage
    {
        public MessageType Type { get; set; }
        public string FromUsername { get; set; }
        public string ToUsername { get; set; }
        public byte[] Data { get; set; }
        public DateTime Timestamp { get; set; }

        public NetworkMessage()
        {
            Timestamp = DateTime.UtcNow;
        }
    }
}