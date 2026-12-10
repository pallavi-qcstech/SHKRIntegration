using System.Collections.Concurrent;

namespace SHKRIntegration.Services;

public static class ShkrSyncRunLock
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);

    public static IDisposable? TryAcquire(string syncName)
    {
        var semaphore = Locks.GetOrAdd(syncName, _ => new SemaphoreSlim(1, 1));
        return semaphore.Wait(0) ? new Releaser(semaphore) : null;
    }

    public static string AlreadyRunningMessage(string syncName) =>
        $"A {syncName} sync is already running. Try again when it has finished.";

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
