namespace ZoneEngine_New.Core.Helpers
{
    using System;

    /// <summary>
    /// How fast one player may make the server tell others something: a burst, then a steady rate. The chat server's own
    /// limit for channels and tells is the same 20 and 4 per second. Used on the player's tick only.
    /// </summary>
    internal sealed class RateLimit(double burst, double perSecond)
    {
        double _left = burst;
        long _last;
        bool _started;

        public bool TryTake() => TryTake(Environment.TickCount64);

        internal bool TryTake(long nowMs)
        {
            if (_started)
                _left = Math.Min(burst, _left + Math.Max(0, nowMs - _last) / 1000.0 * perSecond);
            _started = true;
            _last = nowMs;
            if (_left < 1)
                return false;
            _left -= 1;
            return true;
        }
    }
}
