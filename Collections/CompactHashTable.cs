using System.Threading;

namespace soko.Collections;

// shared by ALL CompactHashTable instances (a static field in the generic class would be per TValue type)
internal static class CompactHashTableGlobal
{
    public static readonly object ResizeLock = new();
}

public class CompactHashTable<TValue>
{
    private const ulong LOCKED_STATE = 1;
    public const ulong MIN_SAFE_KEY = LOCKED_STATE + 1;
    private const int BucketSizeBits = 3;   // cache line size on modern CPUs is 64 bytes, that's 8x8 bytes, so 8 ulongs
    private const int BucketSize = 1 << BucketSizeBits;

    private readonly ReaderWriterLockSimple rwLock = new();
    private class Table
    {
        public readonly int bucketBits;
        public readonly ulong bucketMask;

        public readonly ulong[] keys;
        public readonly TValue[] values;

        public Table(int minimumSize)
        {
            var sizeBits = FindPowerOfTwoAbove(minimumSize);
            bucketBits = sizeBits;
            bucketMask = (1UL << bucketBits) - 1;

            keys = new ulong[1 << sizeBits];
            values = new TValue[1 << sizeBits];
        }
    }

    private int count = 0;
    private readonly float loadFactor;
    private int sizeTimesLoadFactor;

    private Table table;

    public int Count => count;

    public CompactHashTable(int minimumSize, float loadFactor = 0.9f)
    {
        this.loadFactor = loadFactor;
        table = new Table(minimumSize);
        sizeTimesLoadFactor = (int)(table.keys.Length * loadFactor);
    }


    /**
        Insert(key):
        - check if exists - FindEntryIdx()
        - yes => return false
        - no => need to insert (return true at the end)
        - AcquireReaderLock()
        - check if table changed (resized)!
        - insert...
        - Interlocked.Increment(ref count);
        - ReleaseReaderLock()

        - If need to resize:
        - AcquireWriteLock()
        - check if it has already been resized -> yes: exit
        - copy table to new_table
        - ReleaseWriteLock()

        Get(key):
        - snapshot table
        - FindEntryIdx(table, key)
        - return table[idx]

        FindEntryIdx(table, key):
        - does not need to lock        
    */

    /// <returns>true if inserted, false if already present</returns>
    public bool TryAdd(ulong key, TValue value/*, out TValue existingValue*/)
    {
        var _table = Volatile.Read(ref table);
        int idx = FindKeyOrEmpty(_table, key);
        if (_table.keys[idx] == key)
        {
            // existingValue = _table.values[idx];
            return false;
        }

        AcquireReadLockOrHelpResize();   // resize is blocked until we release the read lock

        // check if table changed (resized)
        var _table2 = Volatile.Read(ref table);
        if (_table != _table2)
        {
            _table = _table2;
            idx = FindKeyOrEmpty(_table, key);
            if (_table.keys[idx] == key)
            {
                rwLock.ReleaseReadLock();
                // existingValue = _table.values[idx];
                return false;
            }
        }

        while (true)
        {
            if (Interlocked.CompareExchange(ref _table.keys[idx], LOCKED_STATE, 0) == 0)
            {
                // Success! We own this slot now. Write the value FIRST.
                _table.values[idx] = value;

                // "Publish" the real key. This must be a volatile write
                // to ensure the value write is visible before the key. This also unlocks.
                Volatile.Write(ref _table.keys[idx], key);
                Interlocked.Increment(ref count);
                rwLock.ReleaseReadLock();

                if (count >= sizeTimesLoadFactor) Resize();
                // existingValue = default;
                return true;
            }
            soko.Prof.Inc(soko.Prof.C.HashTryAddSlotCasFail);
            Thread.SpinWait(1);

            // at this point, another thread might have inserted a key, so just retry with FindKeyOrEmpty()
            // TODO[optimize]: we don't need to start from the first probe index, we could continue!
            idx = FindKeyOrEmpty(_table, key);
            if (_table.keys[idx] == key)
            {
                rwLock.ReleaseReadLock();
                // existingValue = _table.values[idx];
                return false;
            }
        }
    }

    public bool ContainsKey(ulong key)
    {
        var _table = table;
        // Compare with the key, not just "!= 0": if the key is not present, FindKeyOrEmpty returns an EMPTY slot, and
        // another thread may insert a different key into that slot before we read it again here - "!= 0" would then
        // report a key that isn't in the table (that caused a bogus solution state and an endless PrintSolution loop).
        return _table.keys[FindKeyOrEmpty(_table, key)] == key;
    }

    public bool TryGetValue(ulong key, out TValue value)
    {
        var _table = table;
        int idx = FindKeyOrEmpty(_table, key);
        // the key is published after the value (and FindKeyOrEmpty reads it with Volatile.Read), so the value is valid
        if (_table.keys[idx] == key) { value = _table.values[idx]; return true; }
        value = default;
        return false;
    }

    /// <summary>
    /// All entries. Only call it while no other thread inserts (e.g. under an outer lock), otherwise entries being
    /// inserted may be missed.
    /// </summary>
    public System.Collections.Generic.IEnumerable<(ulong key, TValue value)> Entries()
    {
        var _table = table;
        for (int i = 0; i < _table.keys.Length; i++)
        {
            var key = _table.keys[i];
            if (key >= MIN_SAFE_KEY) yield return (key, _table.values[i]);
        }
    }

    /// <summary>
    /// Only use with known keys, otherwise this may return invalid values.
    /// </summary>
    public TValue this[ulong key]
    {
        get
        {
            var _table = table;
            return _table.values[FindKeyOrEmpty(_table, key)];
        }
    }

    /*
     * Cooperative resize
     *
     * Only one thread starts a resize (resizeInProgress flag). It takes the write lock, which waits for the inserts
     * already in progress and blocks new ones. Then it takes a static lock, so only one table (of all instances) resizes
     * at a time - both the old and the new table are in memory during a resize. It allocates the new table and publishes
     * a ResizeJob.
     *
     * The copy is split into chunks. Any thread that wants to insert while the write lock is held doesn't just spin: it
     * claims chunks (Interlocked.Increment on nextChunk, each chunk index is handed out exactly once) and copies them,
     * until there are none left, and only then waits for the resize to finish. We don't need to know how many threads
     * will help; with no helpers the starting thread copies all chunks itself.
     *
     * Since several threads write the new table at the same time, the copy uses the same slot "lock" as TryAdd:
     * CAS the key slot 0 -> LOCKED, write the value, publish the key. Every key of the old table is copied exactly once,
     * so there are no duplicates to worry about.
     *
     * Readers are not affected: they keep reading the old table, which doesn't change while all writers are blocked,
     * until the new table is published.
     */

    private const int ResizeChunkSize = 1 << 16;    // slots per chunk

    private class ResizeJob(Table oldTable, Table newTable)
    {
        public readonly Table oldTable = oldTable;
        public readonly Table newTable = newTable;
        public readonly int totalChunks = (oldTable.keys.Length + ResizeChunkSize - 1) / ResizeChunkSize;
        public int nextChunk = 0;     // next chunk index to claim
        public int chunksDone = 0;    // number of chunks finished
    }

    private volatile ResizeJob resizeJob;
    private int resizeInProgress = 0;

    private void AcquireReadLockOrHelpResize()
    {
        int spins = 0;
        while (!rwLock.TryAcquireReadLock())
        {
            // a resize is starting or running: help with the copy, then wait until it's done.
            // Only *read* the lock state while waiting, so we don't disturb the resizer waiting for the readers to drain.
            while (rwLock.IsWriterWaitingOrActive)
            {
                var job = resizeJob;
                if (job != null && CopyChunks(job) > 0) soko.Prof.Inc(soko.Prof.C.HashResizeHelped);

                if (++spins < 50) Thread.SpinWait(4 << (spins & 7));
                else Thread.Yield();
            }
        }
    }

    /// <returns>the number of chunks this thread copied</returns>
    private int CopyChunks(ResizeJob job)
    {
        var oldKeys = job.oldTable.keys;
        var oldValues = job.oldTable.values;
        var newTable = job.newTable;
        int copied = 0;

        while (true)
        {
            int chunk = Interlocked.Increment(ref job.nextChunk) - 1;
            if (chunk >= job.totalChunks) return copied;

            int start = chunk * ResizeChunkSize;
            int end = System.Math.Min(start + ResizeChunkSize, oldKeys.Length);
            for (int idx = start; idx < end; idx++)
            {
                var key = oldKeys[idx];
                if (key != 0) InsertIntoNewTable(newTable, key, oldValues[idx]);
            }

            copied++;
            Interlocked.Increment(ref job.chunksDone);
        }
    }

    // thread-safe insert of a key that is known to be unique (each old key is copied exactly once)
    private void InsertIntoNewTable(Table newTable, ulong key, TValue value)
    {
        while (true)
        {
            int idx = FindKeyOrEmpty(newTable, key);
            if (Interlocked.CompareExchange(ref newTable.keys[idx], LOCKED_STATE, 0) == 0)
            {
                newTable.values[idx] = value;
                Volatile.Write(ref newTable.keys[idx], key);
                return;
            }
            // another copier took this slot first, find the next empty one
        }
    }

    private void Resize()
    {
        // only one thread starts the resize; the others return now and will help on their next TryAdd()
        if (Interlocked.CompareExchange(ref resizeInProgress, 1, 0) != 0) return;

        long _t0 = System.Diagnostics.Stopwatch.GetTimestamp();

        // Take our write lock FIRST: it waits for the in-progress inserts and blocks the new ones (those threads help
        // with the copy instead). This way the table can't fill up while we allocate or wait for another table's resize.
        rwLock.AcquireWriteLock();

        // only one table resizes at a time (of all instances), because during a resize both the old and the new table
        // are in memory. Resizes are rare and take many milliseconds, so a plain lock is fine here.
        lock (CompactHashTableGlobal.ResizeLock)
        {
            var oldTable = Volatile.Read(ref table);
            var newTable = new Table(oldTable.keys.Length * 2);

            var job = new ResizeJob(oldTable, newTable);
            resizeJob = job;
            CopyChunks(job);

            // the helpers may still be finishing their last chunks
            var spinner = new SpinWait();
            while (Volatile.Read(ref job.chunksDone) < job.totalChunks) spinner.SpinOnce();

            sizeTimesLoadFactor = (int)(newTable.keys.Length * loadFactor);
            Volatile.Write(ref table, newTable);
            resizeJob = null;
        }

        rwLock.ReleaseWriteLock();
        Volatile.Write(ref resizeInProgress, 0);

        soko.Prof.Inc(soko.Prof.C.HashResize);
        soko.Prof.Inc(soko.Prof.C.HashResizeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - _t0);
    }

    /** static functions **/


    private static int FindPowerOfTwoAbove(int minSize)
    {
        int bits = 4;
        while ((1 << bits) < minSize) bits++;
        return bits;
    }

    // public int _probe_count = 0;
    // public int _findKeyOrEmpty_count = 0;


    private int FindKeyOrEmpty(Table table, ulong key)
    {
        int table_len = table.keys.Length;
        // _findKeyOrEmpty_count++;

        // Probe b1
        int b1bucketIdx = (int)(key & table.bucketMask);
        int idx = b1bucketIdx;
        for (int i = 0; i < BucketSize; i++)
        {
            while (true)
            {
                // _probe_count++;
                ulong foundKey = Volatile.Read(ref table.keys[idx]);

                if (foundKey == 0 || foundKey == key) return idx;
                if (foundKey != LOCKED_STATE) break;
                // Someone is inserting here —> spin 
                soko.Prof.Inc(soko.Prof.C.HashLockedSpin);
                Thread.SpinWait(1);
            }
            if (++idx >= table_len) idx = 0;
        }
        // Probe b2
        int b2bucketIdx = (int)((key >> table.bucketBits) & table.bucketMask);
        idx = b2bucketIdx;
        for (int i = 0; i < BucketSize; i++)
        {
            while (true)
            {
                // _probe_count++;
                ulong foundKey = Volatile.Read(ref table.keys[idx]);

                if (foundKey == 0 || foundKey == key) return idx;
                if (foundKey != LOCKED_STATE) break;

                // Someone is inserting here —> spin 
                soko.Prof.Inc(soko.Prof.C.HashLockedSpin);
                Thread.SpinWait(1);
            }
            if (++idx >= table_len) idx = 0;
        }
        // Linear Probe b3
        idx = (b1bucketIdx ^ b2bucketIdx);
        while (true)
        {
            // _probe_count++;
            ulong foundKey = Volatile.Read(ref table.keys[idx]);

            if (foundKey == 0 || foundKey == key) return idx;

            if (foundKey == LOCKED_STATE)
            {
                // Someone is inserting here —> spin 
                soko.Prof.Inc(soko.Prof.C.HashLockedSpin);
                Thread.SpinWait(1);
                continue;
            }

            if (++idx >= table_len) idx = 0;
        }
    }


}
