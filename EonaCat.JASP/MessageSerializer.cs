using EonaCat.JASP.Helpers;
using EonaCat.JASP.Models;
using System.IO;

namespace EonaCat.JASP
{
    public static class MessageSerializer
    {
        public static byte[] Serialize(NetworkMessage message, bool useAES = false, byte[] aesKey = null, byte[] aesIV = null)
        {
            using (var ms = new MemoryStream())
            using (var writer = new BinaryWriter(ms))
            {
                // Write message type
                writer.Write((byte)message.Type);

                // Write from username
                writer.Write(message.FromUsername ?? string.Empty);

                // Write to username
                writer.Write(message.ToUsername ?? string.Empty);

                // Write data length and data
                if (message.Data != null)
                {
                    writer.Write(message.Data.Length);
                    writer.Write(message.Data);
                }
                else
                {
                    writer.Write(0);
                }

                var payload = ms.ToArray();

                // Encrypt if needed
                if (useAES && aesKey != null && aesIV != null)
                {
                    payload = EncryptionHelper.EncryptAES(payload, aesKey, aesIV);
                }

                // Add length prefix for TCP
                using (var finalMs = new MemoryStream())
                using (var finalWriter = new BinaryWriter(finalMs))
                {
                    finalWriter.Write(payload.Length);
                    finalWriter.Write(payload);
                    return finalMs.ToArray();
                }
            }
        }

        public static NetworkMessage Deserialize(byte[] data, bool useAES = false, byte[] aesKey = null, byte[] aesIV = null)
        {
            // Decrypt if needed
            if (useAES && aesKey != null && aesIV != null)
            {
                data = EncryptionHelper.DecryptAES(data, aesKey, aesIV);
            }

            using (var ms = new MemoryStream(data))
            using (var reader = new BinaryReader(ms))
            {
                var message = new NetworkMessage
                {
                    Type = (MessageType)reader.ReadByte(),
                    FromUsername = reader.ReadString(),
                    ToUsername = reader.ReadString()
                };

                var dataLength = reader.ReadInt32();
                if (dataLength > 0)
                {
                    message.Data = reader.ReadBytes(dataLength);
                }

                return message;
            }
        }
    }
}