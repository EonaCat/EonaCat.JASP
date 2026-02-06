using System;

namespace EonaCat.JASP.EventArguments
{
    public class ErrorEventArgs : EventArgs
    {
        public Exception Exception { get; set; }
        public string Message { get; set; }
    }
}