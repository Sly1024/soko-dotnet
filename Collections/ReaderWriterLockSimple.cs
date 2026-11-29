using System.Threading;

namespace soko.Collections;

public class ReaderWriterLockSimple
{
    // number of active readers (>=0)
    private int _readers = 0;

    // number of writers waiting (>=0). When >0, new readers must not start.
    private int _writersWaiting = 0;

    // 0 = no active writer, 1 = active writer
    private int _writerActive = 0;

    // tuning: how many spin iterations before yielding
    private const int SPIN_BEFORE_YIELD = 50;

    public void AcquireReadLock()
    {
        int spins = 0;
        while (true)
        {
            // Announce ourselves FIRST, then check for writers. If we checked first and incremented after,
            // a writer could slip in between (see _writersWaiting == 0, then the writer sees _readers == 0)
            // and both the reader and the writer would be inside at the same time.
            // Interlocked.Increment is a full fence, so the read below cannot be reordered before it.
            Interlocked.Increment(ref _readers);
            if (Volatile.Read(ref _writersWaiting) == 0) return;

            // a writer is waiting or active: back off so it can drain the readers, then retry
            Interlocked.Decrement(ref _readers);
            soko.Prof.Inc(soko.Prof.C.RwReadBackoff);
            while (Volatile.Read(ref _writersWaiting) != 0)
            {
                spins++;
                if (spins < SPIN_BEFORE_YIELD) Thread.SpinWait(4 << (spins & 7));
                else Thread.Yield();
            }
        }
    }

    /// <summary>Like AcquireReadLock(), but returns false instead of waiting if a writer is waiting or active.</summary>
    public bool TryAcquireReadLock()
    {
        Interlocked.Increment(ref _readers);
        if (Volatile.Read(ref _writersWaiting) == 0) return true;
        Interlocked.Decrement(ref _readers);
        return false;
    }

    /// <summary>A writer is waiting for or holding the lock. Read-only, so waiting on this doesn't disturb the writer.</summary>
    public bool IsWriterWaitingOrActive => Volatile.Read(ref _writersWaiting) != 0;

    public void ReleaseReadLock()
    {
        // simple decrement; readers should not go negative
        Interlocked.Decrement(ref _readers);
    }

    public void AcquireWriteLock()
    {
        // Announce we're waiting. This prevents new readers from starting.
        Interlocked.Increment(ref _writersWaiting);

        int spins = 0;
        // Acquire exclusive writerActive flag (only one writer may hold it).
        while (true)
        {
            // Try to become the active writer (0 -> 1)
            if (Interlocked.CompareExchange(ref _writerActive, 1, 0) == 0)
            {
                // Wait for all active readers to drain
                while (Volatile.Read(ref _readers) != 0)
                {
                    // spin until readers go away
                    soko.Prof.Inc(soko.Prof.C.RwWriteWaitSpins);
                    spins++;
                    if (spins < SPIN_BEFORE_YIELD) Thread.SpinWait(4 << (spins & 7));
                    else Thread.Yield();
                }
                // We are the active writer and no readers remain.
                return;
            }

            // Someone else is the active writer; wait for them to finish
            spins++;
            if (spins < SPIN_BEFORE_YIELD) Thread.SpinWait(4 << (spins & 7));
            else Thread.Yield();
        }
    }

    public void ReleaseWriteLock()
    {
        // Release writerActive and allow others to proceed.
        Volatile.Write(ref _writerActive, 0);

        // We are no longer waiting as a writer (decrement waiting count).
        Interlocked.Decrement(ref _writersWaiting);
    }
}
