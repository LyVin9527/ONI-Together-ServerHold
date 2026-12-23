#nullable enable
using System;
using Shared.Sync;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// HOST: the pieces of a live rollback (about 2 MB for each client) and when they go out. Clients in the host's own network
    /// get them as fast as the frames allow. The others share a part of the upload: all of it at once, the positions and cells
    /// of everybody would stand still behind the pieces for seconds.
    /// </summary>
    public sealed class SwapUploadSchedule
    {
        public const int RetryNextFrame = -2;
        public const int ChunksPerFrame = 4;
        public const double ShareOfUpload = 0.6;
        public const int MinBytesPerSecond = 64 * 1024;
        private const double BurstSeconds = 0.1;

        private readonly int _chunks;
        private readonly bool[] _paced;
        private readonly int[] _next;
        private readonly ByteBudget _budget;
        private int _turn;

        /// <param name="paced">For each client: reached over the internet.</param>
        /// <param name="uploadCapBytesPerSecond">What the server may send in all.</param>
        public SwapUploadSchedule(int chunks, bool[] paced, int uploadCapBytesPerSecond, double now)
        {
            _chunks = chunks;
            _paced = paced;
            _next = new int[paced.Length];
            _budget = new ByteBudget(RateFor(uploadCapBytesPerSecond), BurstSeconds, now);
        }

        public static int RateFor(int uploadCapBytesPerSecond) => Math.Max(MinBytesPerSecond, (int)(uploadCapBytesPerSecond * ShareOfUpload));

        public bool Done
        {
            get
            {
                for (int c = 0; c < _next.Length; c++)
                {
                    if (_next[c] < _chunks)
                        return false;
                }
                return true;
            }
        }

        /// <summary>One frame. The callback returns bytes sent, RetryNextFrame, or -1 when the client is gone.</summary>
        public void Frame(double now, Func<int, int, int> send)
        {
            _budget.Refill(now);
            for (int i = 0; i < _next.Length; i++)
            {
                int client = (_turn + i) % _next.Length; // not always the same one first
                for (int n = 0; n < ChunksPerFrame && _next[client] < _chunks && (!_paced[client] || _budget.CanSpend); n++)
                {
                    int bytes = send(client, _next[client]);
                    if (bytes == RetryNextFrame)
                        break;
                    if (bytes < 0)
                    {
                        _next[client] = _chunks;
                        break;
                    }
                    _next[client]++;
                    if (_paced[client])
                        _budget.Spend(bytes);
                }
            }
            _turn++;
        }
    }
}
