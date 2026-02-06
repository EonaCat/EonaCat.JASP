namespace EonaCat.JASP
{
    public enum MessageType : byte
    {
        Authentication = 1,
        Data = 2,
        DirectMessage = 3,
        Disconnect = 4,
        Acknowledgment = 5
    }
}