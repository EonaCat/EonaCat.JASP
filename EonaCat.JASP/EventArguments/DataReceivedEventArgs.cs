using EonaCat.JASP.Models;
using System;

namespace EonaCat.JASP.EventArguments
{
    public class DataReceivedEventArgs : EventArgs
    {
        public string FromUsername { get; set; }
        public byte[] Data { get; set; }
        public NetworkMessage Message { get; set; }
    }
}