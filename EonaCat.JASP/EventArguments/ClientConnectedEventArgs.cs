using System;

namespace EonaCat.JASP.EventArguments
{
    public class ClientConnectedEventArgs : EventArgs
    {
        public string Username { get; set; }
        public string ClientId { get; set; }
    }
}