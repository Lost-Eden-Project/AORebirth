using System;
using System.Diagnostics;

namespace Cell.Core
{
    /// <summary>
    /// An inbound budget: <c>capacity</c> units at once, refilled at <c>refillPerSecond</c>. Not thread safe; use it from
    /// one connection's receive loop, which handles one read at a time.
    /// </summary>
    public sealed class TokenBucket
    {
        private readonly double capacity;

        private readonly double refillPerSecond;

        private double tokens;

        private long lastTimestamp;

        public TokenBucket(double capacity, double refillPerSecond)
        {
            this.capacity = capacity;
            this.refillPerSecond = refillPerSecond;
            tokens = capacity;
            lastTimestamp = Stopwatch.GetTimestamp();
        }

        /// <summary>Spends one unit; false when none is left.</summary>
        public bool TryTake()
        {
            long now = Stopwatch.GetTimestamp();
            double elapsed = (now - lastTimestamp) / (double)Stopwatch.Frequency;
            lastTimestamp = now;
            tokens = Math.Min(capacity, tokens + (elapsed * refillPerSecond));
            if (tokens < 1)
            {
                return false;
            }

            tokens -= 1;
            return true;
        }
    }
}
