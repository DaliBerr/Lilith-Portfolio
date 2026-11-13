using System;
using System.Threading;
using System.Threading.Tasks;

namespace Vocalith.Persistence
{
    /// <summary>Track requested IO, including initial checkpoints and archive retirement, without waiting on the main thread.</summary>
    public static class BackgroundPersistence
    {
        private static int inFlight;
        public static bool HasPendingWrites => Volatile.Read(ref inFlight) > 0;

        public static Task<T> Run<T>(Func<T> detachedWork)
        {
            if (detachedWork == null) throw new ArgumentNullException(nameof(detachedWork));
            Interlocked.Increment(ref inFlight);
            try
            {
                return Task.Run(() =>
                {
                    try { return detachedWork(); }
                    finally { Interlocked.Decrement(ref inFlight); }
                });
            }
            catch
            {
                Interlocked.Decrement(ref inFlight);
                throw;
            }
        }
    }
}
