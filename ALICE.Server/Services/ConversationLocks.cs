using System.Collections.Concurrent;

namespace ALICE.Server.Services;

// Makes sure only ONE message per conversation is processed at a time.
// If two browser tabs send to the same chat at once, the second waits until the first is done,
// so they can't both fold the summary or interleave their messages.
// Registered as a singleton: one shared instance for the whole server.
public class ConversationLocks
{
    // One "turnstile" (a semaphore that lets 1 request through) per conversation Id.
    private readonly ConcurrentDictionary<int, SemaphoreSlim> locks = new();

    // Usage:  using (await locks.Acquire(conversationId)) { ...only one request at a time in here... }
    public async Task<IDisposable> Acquire(int conversationId)
    {
        SemaphoreSlim gate = locks.GetOrAdd(conversationId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        return new Releaser(gate);
    }

    // Lets the next waiting request in when the "using" block ends (even if it threw an error).
    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                gate.Release();
        }
    }
}
