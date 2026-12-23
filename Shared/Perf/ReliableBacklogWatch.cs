#nullable enable

namespace Shared.Perf
{
    /// <summary>
    /// HOST, one client: whether the reliable packets that wait for it only pile up. A burst (a join, a resync) is long for a
    /// moment and then gets shorter from second to second; a line that takes less than the world produces never catches up.
    /// </summary>
    public sealed class ReliableBacklogWatch
    {
        /// <summary>Fewer waiting packets are normal.</summary>
        public const int Floor = 300;
        public const int Flooded = 2000;
        public const double PatienceSeconds = 20.0;
        public const double FloodedPatienceSeconds = 10.0;
        /// <summary>Nothing heard for this long: the line is down, not slow. It empties the queue or drops the client when it is back.</summary>
        public const double SilentSeconds = 3.0;
        /// <summary>Not looked at for this long: the client was away, loading the world. What waited for it before does not count.</summary>
        public const double GapSeconds = 5.0;

        private double _since = -1.0;
        private double _lastAt;
        private int _lowest;

        /// <summary>About once a second. True when the client does not catch up any more.</summary>
        public bool Observe(int waiting, double silentSeconds, double now)
        {
            double step = now - _lastAt;
            _lastAt = now;
            if (waiting < Floor)
            {
                _since = -1.0;
                return false;
            }
            if (_since < 0.0 || waiting < _lowest || step > GapSeconds)
            {
                _since = now;
                _lowest = waiting;
                return false;
            }
            if (silentSeconds >= SilentSeconds)
            {
                _since += step; // this time does not count
                return false;
            }
            return now - _since >= (waiting >= Flooded ? FloodedPatienceSeconds : PatienceSeconds);
        }
    }
}
