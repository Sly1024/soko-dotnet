using System;
using System.Collections.Generic;
using System.Threading;

namespace soko.Collections;

// shared by ALL table instances: only one table resizes at a time (both the old and the new table are in memory meanwhile)
internal static class HashTableGlobal
{
    public static readonly object ResizeLock = new();
}

/*
 * Lock-free hash set of 64-bit keys with a 16-bit value, 8 bytes per slot (README Phase 20).
 *
 * Quotienting: a key can only be stored in a few slots, all of them determined by the key's bits, so the slot index
 * itself tells us some of those bits and we don't need to store them. With a table of 2^s slots:
 *
 *     b1 = key bits [0, s)      b2 = key bits [s, 2s)      upper = key bits [2s, 64)
 *
 * The key is tried in 4 windows of 8 consecutive slots, starting at these "home" indexes:
 *
 *     phase 0: b1      phase 1: b2      phase 2: b1 ^ b2      phase 3: (b1 + b2) mod 2^s
 *
 * A key goes into the first empty slot of its 4 windows, in this order. The slot (one ulong) holds:
 *
 *     bits  0-15: the value
 *     bits 16-17: the phase (which window)
 *     bits 18-20: the offset of the slot in the window (slot = home + offset), 0-7
 *     bits 21-63: the key bits that the home index doesn't give: phase 0 stores key >> s (b2 and upper),
 *                 the other phases store b1 | upper << s (b2 can be computed from the home index and b1).
 *     That's 64 - s bits, which fit in 43 bits if s >= 21 (minimum table: 2M slots).
 *
 * From the slot index and the stored bits the full key can be computed (home = index - offset, then b1/b2 from the
 * phase), so this is exact: no extra false matches compared with storing the whole key. To look up a key we compute,
 * for each slot of its windows, the entry it would have there (without the value) and compare it with the slot.
 *
 * 0 = empty slot. An entry can only be 0 in phase 0, with offset 0, value 0, and key >> s == 0. The caller guarantees
 * that the upper 32 bits of a key are never all 0 (see State.GetZHash), and s <= 32, so that can't happen.
 *
 * Slots never become empty again, and every key tries the same slots in the same order. So the first empty slot on
 * the way means the key is absent (a later window would only have been used if this slot had been full). An insert is
 * a single CAS of the whole entry into that empty slot; if it fails, someone else took the slot (maybe with the same
 * key), so we probe again.
 *
 * Overflow stash: if all 32 slots of a key are taken (measured with random keys: ~0.6% of the inserts at load 0.9,
 * almost all of them near the end), the key goes into a CompactHashTable (full key + value, 10 bytes per slot). It's
 * only checked when all 32 slots are full. It starts with 1/64 of the main table's slots; when it holds 75% of that,
 * the main table resizes (the stash can grow by itself too, but that's only a safety net). A resize moves the stash
 * entries into the new main table too (the new table is half empty, so almost all of them fit), the new stash starts
 * nearly empty. The stash is part of the Table object, so readers always see a matching pair of main table and stash.
 * The stash resizes under its own global lock (CompactHashTableGlobal.ResizeLock), not under HashTableGlobal's: the
 * threads copying into a new stash during a main resize could otherwise wait for the lock the main resizer holds.
 *
 * Inserts take the read side of a reader-writer lock, a resize takes the write side (cooperative resize, see below).
 */
public class QuotientHashTable
{
    private const int WindowSize = 8;
    private const int Windows = 4;
    private const int PhaseShift = 16;
    private const int OffsetShift = 18;
    private const int StoredShift = 21;
    private const ulong ValueMask = 0xFFFF;

    public const int MinSizeBits = StoredShift;     // the 64 - s stored key bits must fit in 64 - 21 bits
    public const int MaxSizeBits = 30;              // .NET array length limit (and 2s < 64)

    private const int StashSizeShift = 6;           // initial stash slots = main slots / 64
    private const float StashLoadFactor = 0.75f;

    private sealed class Table
    {
        public readonly int sizeBits;
        public readonly ulong mask;
        public readonly ulong[] slots;

        public readonly CompactHashTable<ushort> stash;  // its keys are never 0 or 1 (LOCKED): their upper 32 bits aren't 0
        public readonly int stashLimit;                  // the main table resizes when the stash has this many keys

        public Table(int sizeBits)
        {
            if (sizeBits > MaxSizeBits) throw new InvalidOperationException($"Hash table too big: 2^{sizeBits} slots");
            this.sizeBits = sizeBits;
            mask = (1UL << sizeBits) - 1;
            slots = new ulong[1 << sizeBits];
            int stashSize = 1 << (sizeBits - StashSizeShift);
            stash = new CompactHashTable<ushort>(stashSize);
            stashLimit = (int)(stashSize * StashLoadFactor);
        }
    }

    private readonly ReaderWriterLockSimple rwLock = new();
    private readonly float loadFactor;
    private int sizeTimesLoadFactor;
    private int count = 0;
    private Table table;

    /// <summary>Number of keys (main table + stash)</summary>
    public int Count => count;
    /// <summary>Number of keys in the stash (diagnostics)</summary>
    public int StashCount => Volatile.Read(ref table).stash.Count;
    /// <summary>Number of slots of the main table (diagnostics)</summary>
    public int Capacity => Volatile.Read(ref table).slots.Length;

    public QuotientHashTable(int minimumSize, float loadFactor = 0.9f)
    {
        this.loadFactor = loadFactor;
        int bits = MinSizeBits;
        while ((1L << bits) < minimumSize) bits++;
        table = new Table(bits);
        sizeTimesLoadFactor = (int)(table.slots.Length * loadFactor);
    }

    /// <summary>A key is valid if its upper 32 bits are not all 0.</summary>
    public static bool IsValidKey(ulong key) => (key >> 32) != 0;

    // ------------------------------------------------------------------------------------------------ probing

    private enum Probe { Found, Empty, Full }

    /// <summary>
    /// Walks the 4 windows of the key. Found: idx is the key's slot. Empty: idx is the first empty slot, and entry is
    /// what the key's entry there would be (without the value). Full: all 32 slots are taken by other keys.
    /// </summary>
    private static Probe ProbeMain(Table t, ulong key, out int idx, out ulong entry)
    {
        int s = t.sizeBits;
        ulong m = t.mask;
        ulong b1 = key & m, b2 = (key >> s) & m;
        ulong stored0 = key >> s;                           // phase 0
        ulong stored1 = b1 | ((key >> (2 * s)) << s);       // phases 1-3 (2s <= 60, so the shift is fine)

        for (int p = 0; p < Windows; p++)
        {
            ulong home = p switch { 0 => b1, 1 => b2, 2 => b1 ^ b2, _ => (b1 + b2) & m };
            ulong expected = ((p == 0 ? stored0 : stored1) << StoredShift) | ((ulong)p << PhaseShift);
            for (int d = 0; d < WindowSize; d++, expected += 1UL << OffsetShift)
            {
                int i = (int)((home + (ulong)d) & m);
                ulong e = Volatile.Read(ref t.slots[i]);
                if (e == 0) { idx = i; entry = expected; return Probe.Empty; }
                if ((e & ~ValueMask) == expected) { idx = i; entry = expected; return Probe.Found; }
            }
        }
        idx = -1;
        entry = 0;
        return Probe.Full;
    }

    /// <summary>The full key of the entry e in slot idx (the inverse of ProbeMain's encoding).</summary>
    private static ulong DecodeKey(Table t, int idx, ulong e)
    {
        int s = t.sizeBits;
        ulong m = t.mask;
        int p = (int)(e >> PhaseShift) & 3;
        ulong d = (e >> OffsetShift) & 7;
        ulong stored = e >> StoredShift;
        ulong home = ((ulong)idx - d) & m;
        if (p == 0) return (stored << s) | home;
        ulong b1 = stored & m;
        ulong b2 = p switch { 1 => home, 2 => home ^ b1, _ => (home - b1) & m };
        return b1 | (b2 << s) | ((stored >> s) << (2 * s));
    }

    private static bool Find(Table t, ulong key, out ushort value)
    {
        switch (ProbeMain(t, key, out int idx, out _))
        {
            case Probe.Found:
                value = (ushort)Volatile.Read(ref t.slots[idx]);
                return true;
            case Probe.Full:
                return t.stash.TryGetValue(key, out value);
        }
        value = 0;
        return false;
    }

    // ------------------------------------------------------------------------------------------------ public API

    /// <returns>true if inserted, false if already present</returns>
    public bool TryAdd(ulong key, ushort value)
    {
        if (!IsValidKey(key)) throw new ArgumentOutOfRangeException(nameof(key), "the upper 32 bits of a key must not be all 0");

        // lock-free check first: most of the keys we see again are already there
        if (Find(Volatile.Read(ref table), key, out _)) return false;

        AcquireReadLockOrHelpResize();   // resize is blocked until we release the read lock
        var t = Volatile.Read(ref table);  // might have been resized meanwhile
        bool resize;
        while (true)
        {
            var r = ProbeMain(t, key, out int idx, out ulong entry);
            if (r == Probe.Found) { rwLock.ReleaseReadLock(); return false; }
            if (r == Probe.Empty)
            {
                if (Interlocked.CompareExchange(ref t.slots[idx], entry | value, 0) == 0)
                {
                    resize = Interlocked.Increment(ref count) >= sizeTimesLoadFactor;
                    break;
                }
                // someone else took the slot, maybe with our key: probe again
                Prof.Inc(Prof.C.HashTryAddSlotCasFail);
                continue;
            }

            // all 32 slots are taken (and they stay taken): the stash, which handles the races on the same key itself
            if (!t.stash.TryAdd(key, value)) { rwLock.ReleaseReadLock(); return false; }
            resize = Interlocked.Increment(ref count) >= sizeTimesLoadFactor || t.stash.Count >= t.stashLimit;
            Prof.Inc(Prof.C.HashStashInsert);
            break;
        }
        rwLock.ReleaseReadLock();

        if (resize) Resize(t);
        return true;
    }

    public bool ContainsKey(ulong key) => Find(Volatile.Read(ref table), key, out _);

    /// <summary>The value of a key that is in the table (throws if it isn't).</summary>
    public ushort this[ulong key]
    {
        get
        {
            if (!Find(Volatile.Read(ref table), key, out var value)) throw new KeyNotFoundException($"Key {key:X16} not in the hash table");
            return value;
        }
    }

    /*
     * Cooperative resize (same as the old CompactHashTable)
     *
     * Only one thread starts a resize (resizeInProgress flag). It takes the write lock, which waits for the inserts
     * already in progress and blocks new ones. Then it takes a static lock, so only one table (of all instances) resizes
     * at a time. It allocates the new table and publishes a ResizeJob.
     *
     * The copy is split into chunks: the main table's slots, then one chunk for the stash. Any thread that wants to
     * insert while the write lock is held claims chunks (Interlocked.Increment on nextChunk) and copies them, until
     * there are none left, and only then waits for the resize to finish.
     *
     * Every key is copied exactly once, so the copy just puts each key into the first empty slot of its windows in the
     * new table (CAS, because several threads copy at the same time), or into the new stash.
     *
     * Readers are not affected: they keep reading the old table (and its stash), which doesn't change while all writers
     * are blocked, until the new table is published.
     */

    private const int ResizeChunkSize = 1 << 16;    // slots per chunk

    private sealed class ResizeJob(Table oldTable, Table newTable)
    {
        public readonly Table oldTable = oldTable;
        public readonly Table newTable = newTable;
        public readonly int mainChunks = (oldTable.slots.Length + ResizeChunkSize - 1) / ResizeChunkSize;
        public int TotalChunks => mainChunks + 1;   // + the stash
        public int nextChunk = 0;
        public int chunksDone = 0;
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
                if (job != null && CopyChunks(job) > 0) Prof.Inc(Prof.C.HashResizeHelped);

                if (++spins < 50) Thread.SpinWait(4 << (spins & 7));
                else Thread.Yield();
            }
        }
    }

    /// <returns>the number of chunks this thread copied</returns>
    private static int CopyChunks(ResizeJob job)
    {
        var oldTable = job.oldTable;
        var newTable = job.newTable;
        int copied = 0;

        while (true)
        {
            int chunk = Interlocked.Increment(ref job.nextChunk) - 1;
            if (chunk >= job.TotalChunks) return copied;

            if (chunk < job.mainChunks)
            {
                var slots = oldTable.slots;
                int start = chunk * ResizeChunkSize;
                int end = Math.Min(start + ResizeChunkSize, slots.Length);
                for (int idx = start; idx < end; idx++)
                {
                    ulong e = slots[idx];
                    if (e != 0) InsertUnique(newTable, DecodeKey(oldTable, idx, e), (ushort)e);
                }
            }
            else
            {
                // nobody inserts into the old stash now: inserts only happen under our read lock
                foreach (var (key, value) in oldTable.stash.Entries()) InsertUnique(newTable, key, value);
            }

            copied++;
            Interlocked.Increment(ref job.chunksDone);
        }
    }

    // thread-safe insert of a key that is known not to be in the table (each old key is copied exactly once)
    private static void InsertUnique(Table t, ulong key, ushort value)
    {
        while (true)
        {
            var r = ProbeMain(t, key, out int idx, out ulong entry);
            if (r == Probe.Empty)
            {
                if (Interlocked.CompareExchange(ref t.slots[idx], entry | value, 0) == 0) return;
                continue;   // another copier took this slot first
            }
            if (r == Probe.Found || !t.stash.TryAdd(key, value))
                throw new InvalidOperationException($"Hash table resize: duplicate key {key:X16}");
            return;
        }
    }

    /// <param name="full">the table that is full: if it has already been replaced, there's nothing to do</param>
    private void Resize(Table full)
    {
        // only one thread starts the resize; the others return now and will help on their next TryAdd()
        if (Interlocked.CompareExchange(ref resizeInProgress, 1, 0) != 0) return;
        if (Volatile.Read(ref table) != full) { Volatile.Write(ref resizeInProgress, 0); return; }

        long _t0 = System.Diagnostics.Stopwatch.GetTimestamp();

        // Take our write lock FIRST: it waits for the in-progress inserts and blocks the new ones (those threads help
        // with the copy instead). This way the table can't fill up while we allocate or wait for another table's resize.
        rwLock.AcquireWriteLock();

        lock (HashTableGlobal.ResizeLock)
        {
            var oldTable = Volatile.Read(ref table);
            var newTable = new Table(oldTable.sizeBits + 1);

            var job = new ResizeJob(oldTable, newTable);
            resizeJob = job;
            CopyChunks(job);

            // the helpers may still be finishing their last chunks
            var spinner = new SpinWait();
            while (Volatile.Read(ref job.chunksDone) < job.TotalChunks) spinner.SpinOnce();

            sizeTimesLoadFactor = (int)(newTable.slots.Length * loadFactor);
            Volatile.Write(ref table, newTable);
            resizeJob = null;
        }

        rwLock.ReleaseWriteLock();
        Volatile.Write(ref resizeInProgress, 0);

        Prof.Inc(Prof.C.HashResize);
        Prof.Inc(Prof.C.HashResizeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - _t0);
    }
}
