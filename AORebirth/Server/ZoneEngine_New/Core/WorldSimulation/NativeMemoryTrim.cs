namespace ZoneEngine_New.Core.WorldSimulation
{
    using System;
    using System.Diagnostics;
    using System.Globalization;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;

    using ZoneEngine_New.Core.Logging;

    /// <summary>
    /// Hands the collision memory of unloaded playfields back to the operating system. glibc keeps freed blocks for the
    /// next allocation, so on Linux the process stays as large as its busiest moment until <c>malloc_trim</c> is called;
    /// Windows gives the memory back by itself. The call walks the whole native heap, so it runs on a pool thread, never
    /// on a tick, and once for all the unloads within <see cref="Delay"/>.
    /// </summary>
    internal sealed class NativeMemoryTrim
    {
        /// <summary>How long an unload waits for others to share its trim.</summary>
        static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);

        public static readonly NativeMemoryTrim Shared = new(OperatingSystem.IsLinux() ? TrimGlibc : null, Delay);

        readonly TimeSpan _delay;
        Action? _trim;
        int _pending;

        /// <param name="trim">The trim itself; null where there is none to do.</param>
        internal NativeMemoryTrim(Action? trim, TimeSpan delay)
        {
            _trim = trim;
            _delay = delay;
        }

        /// <summary>Asks for a trim after memory was freed. Returns at once; joins one already waiting.</summary>
        public void Request(IZoneLogger logger)
        {
            if (Volatile.Read(ref _trim) == null || Interlocked.Exchange(ref _pending, 1) != 0)
                return;

            _ = RunAsync(logger);
        }

        async Task RunAsync(IZoneLogger logger)
        {
            await Task.Delay(_delay).ConfigureAwait(false);

            // Cleared first: memory freed while the trim runs gets another one.
            Volatile.Write(ref _pending, 0);
            try
            {
                long before = Environment.WorkingSet;
                long started = Stopwatch.GetTimestamp();
                Volatile.Read(ref _trim)?.Invoke();
                logger.Info(string.Format(
                    CultureInfo.InvariantCulture,
                    "Native memory trimmed elapsedMs={0:F0} workingSetMb={1}->{2}",
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    before >> 20,
                    Environment.WorkingSet >> 20));
            }
            catch (Exception exception)
            {
                // No glibc (Alpine's musl has no malloc_trim): there is nothing to retry.
                Volatile.Write(ref _trim, null);
                logger.Warn("Native memory trim is unavailable and stays off: " + exception.Message);
            }
        }

        static void TrimGlibc() => _ = malloc_trim(0);

        [DllImport("libc.so.6")]
        static extern int malloc_trim(nuint pad);
    }
}
