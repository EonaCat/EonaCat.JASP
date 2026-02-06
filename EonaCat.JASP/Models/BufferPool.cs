using System;
using System.Collections.Concurrent;

namespace EonaCat.JASP.Models
{
    public class BufferPool
    {
        private readonly ConcurrentBag<byte[]> _pool;
        private readonly int _bufferSize;

        public BufferPool(int bufferSize, int initialCount = 100)
        {
            _bufferSize = bufferSize;
            _pool = new ConcurrentBag<byte[]>();

            for (int i = 0; i < initialCount; i++)
            {
                _pool.Add(new byte[bufferSize]);
            }
        }

        public byte[] Rent()
        {
            if (_pool.TryTake(out var buffer))
            {
                return buffer;
            }
            return new byte[_bufferSize];
        }

        public void Return(byte[] buffer)
        {
            if (buffer != null && buffer.Length == _bufferSize)
            {
                Array.Clear(buffer, 0, buffer.Length);
                _pool.Add(buffer);
            }
        }
    }
}