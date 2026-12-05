using System;
using System.Threading;

namespace soko.Collections;

/// <summary>
/// The default bucket of the priority queue: approximately LIFO ("LIFO in batches"), lock-free like
/// ConcurrentExpandingQueue, and without any extra memory per item. See README Phase 18 for why and the measurements.
///
/// A stack and a small FIFO ring of K items (K = 32) share ONE array:
///
///     buffer: [ stack: 0 .. top ) [ ring: top .. top+K ) [ free ... ]
///     ring slot of sequence number s:  top + (s &amp; (K-1))
///
/// Pushes and pops only use the ring, exactly like ConcurrentExpandingQueue (copied, not inherited, so the FIFO stays
/// untouched): enqueuers reserve a slot at the tail (CAS on _tailReserved), write it, then commit in order
/// (_tailCommitted); dequeuers read the item at the head before claiming it (CAS on _head). Pushers and poppers work at
/// different ends of the ring, so they don't contend with each other, and there is no per-slot state. Every operation
/// holds the reader-writer lock shared. Only the two slow paths take it exclusively (like a resize), and they move `top`:
///
///   ring full (spill):   the ring is rotated in place into push order (if the head isn't at the start of its span),
///                        then top += K/2: the oldest half becomes the top of the stack, the newest half stays in the
///                        ring, at the start of the new span. The array is doubled first if the new span wouldn't fit.
///   ring empty (refill): m = min(K/2, top); the top m stack items are reversed in place (the newest first) and
///                        top -= m: they are now at the start of the ring span.
///
/// So the newest items come out first, in batches of K/2, and the order within the ring is FIFO. Spill and refill copy at
/// most K items in place, once per K/2 net pushes or pops of a bucket.
///
/// Sequence numbers only increase: a spill or refill re-bases them to the next multiple of K (so head maps to `top`).
/// ReservedCount = top + (tail - head) is read without the lock (a hint for the lowest priority). The slow paths write
/// tail before head (the getter reads head before tail, so it never sees a new head with an old tail, i.e. never a
/// negative ring count), and: spill writes top first, refill writes top last, the getter reads top first - so a non-empty
/// bucket never reads as 0. During a re-base it can read up to K too high (old head, new tail, clamped to K): harmless,
/// the priority queue only tests for 0.
/// </summary>
public class ConcurrentHybridBucket<T> : IBucket<T>
{
    public const int DefaultRingSize = 32;

    private T[] _buffer;
    private readonly int _ringSize;     // K, power of two
    private readonly int _mask;         // K - 1
    private readonly int _half;         // K/2: items moved between ring and stack per spill / refill

    private int _top;           // stack size = start of the ring span
    private int _head;          // next item to dequeue (sequence number)
    private int _tailReserved;  // reserved slots (may not be written yet)
    private int _tailCommitted; // committed slots (definitely written)

    private readonly ReaderWriterLockSimple rwLock = new();

    public ConcurrentHybridBucket(int ringSize = DefaultRingSize)
    {
        if (ringSize < 2 || (ringSize & (ringSize - 1)) != 0)
            throw new ArgumentException("ringSize must be a power of two, at least 2");
        _ringSize = ringSize;
        _mask = ringSize - 1;
        _half = ringSize / 2;
        _buffer = new T[ringSize * 2];
    }

    public int ReservedCount
    {
        get
        {
            int top = Volatile.Read(ref _top);        // first, see the class comment
            int head = Volatile.Read(ref _head);
            int tailReserved = Volatile.Read(ref _tailReserved);
            // Never negative (head is read first and never passes the tail), but during a re-base an old head with the
            // new tail gives up to ~2K: clamp, the ring never holds more than K items.
            return top + Math.Min(tailReserved - head, _ringSize);
        }
    }

    public int Count => _top + (_tailCommitted - _head);

    public T GetAt(int i) => i < _top ? _buffer[i] : _buffer[_top + ((_head + i - _top) & _mask)];

    public void Clear()
    {
        _buffer = new T[_ringSize * 2];
        _top = _head = _tailReserved = _tailCommitted = 0;
    }

    public void Enqueue(T item)
    {
        rwLock.AcquireReadLock();
        while (true)
        {
            int head = Volatile.Read(ref _head);
            int tail = Volatile.Read(ref _tailReserved);

            if (tail - head >= _ringSize)
            {
                rwLock.ReleaseReadLock();
                Spill();
                rwLock.AcquireReadLock();
                continue;
            }

            // try reserve slot
            if (Interlocked.CompareExchange(ref _tailReserved, tail + 1, tail) != tail)
            {
                // lost race → spin + retry
                soko.Prof.Inc(soko.Prof.C.QEnqReserveCasFail);
                Thread.SpinWait(1);
                continue;
            }

            // got slot at index = top + (tail & mask); top and _buffer can't change while we hold the read lock
            _buffer[_top + (tail & _mask)] = item;

            // commit
            while (Interlocked.CompareExchange(ref _tailCommitted, tail + 1, tail) != tail)
            {
                soko.Prof.Inc(soko.Prof.C.QEnqCommitSpin);
                Thread.SpinWait(1);
            }
            break;
        }
        rwLock.ReleaseReadLock();
    }

    public bool TryDequeue(out T item)
    {
        while (true)
        {
            if (TryDequeueRing(out item)) return true;
            if (Volatile.Read(ref _top) == 0) return false;     // ring and stack empty
            Refill();
        }
    }

    private bool TryDequeueRing(out T item)
    {
        bool success = false;
        item = default!;

        rwLock.AcquireReadLock();
        while (true)
        {
            int head = Volatile.Read(ref _head);
            int tailCommitted = Volatile.Read(ref _tailCommitted);

            if (head == tailCommitted) break;   // empty

            // Read the item BEFORE claiming the slot: as soon as _head moves past it, an enqueuer may
            // reuse (overwrite) that slot. While _head == head the slot is committed and can't be reused,
            // and the successful CAS below proves nobody else took it in the meantime.
            T candidate = _buffer[_top + (head & _mask)];

            if (Interlocked.CompareExchange(ref _head, head + 1, head) != head)
            {
                soko.Prof.Inc(soko.Prof.C.QDeqHeadCasFail);
                Thread.SpinWait(1);
                continue;
            }

            item = candidate;
            success = true;
            break;
        }
        rwLock.ReleaseReadLock();

        return success;
    }

    /// <summary>Sequence numbers for a ring that holds `count` items at the start of its span (head maps to top).</summary>
    private void Rebase(int count)
    {
        int newHead = (_tailCommitted + _ringSize) & ~_mask;    // > every old sequence number, a multiple of K
        Volatile.Write(ref _tailReserved, newHead + count);     // tail before head, see the class comment
        Volatile.Write(ref _tailCommitted, newHead + count);
        Volatile.Write(ref _head, newHead);
    }

    /// <summary>The ring is full: its oldest half becomes the top of the stack.</summary>
    private void Spill()
    {
        rwLock.AcquireWriteLock();
        // no push or pop is in progress (they hold the read lock), so reserved == committed
        if (_tailCommitted - _head >= _ringSize)        // otherwise another thread spilled, or items were popped
        {
            soko.Prof.Inc(soko.Prof.C.QSpill);
            int top = _top;

            // The ring is full, so every slot of its span [top, top + K) holds an item. Rotate it left by the head's
            // offset (three reversals), so the physical order from `top` is the push order: then the first half
            // [top, top + K/2) holds the oldest items (they become stack) and the second half the newest ones (they stay
            // in the ring, at the start of the new span). Without this the order within a batch would be the physical
            // slot order, which cost a lot on orig_43 (2.7M instead of 635K deterministic expansions).
            int r = _head & _mask;
            if (r != 0)
            {
                Array.Reverse(_buffer, top, r);
                Array.Reverse(_buffer, top + r, _ringSize - r);
                Array.Reverse(_buffer, top, _ringSize);
            }

            if (top + _half + _ringSize > _buffer.Length)
            {
                soko.Prof.Inc(soko.Prof.C.QResize);
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }
            Volatile.Write(ref _top, top + _half);      // top first, see the class comment
            Rebase(_half);
        }
        rwLock.ReleaseWriteLock();
    }

    /// <summary>The ring is empty: the top K/2 stack items (or fewer) become the ring content.</summary>
    private void Refill()
    {
        rwLock.AcquireWriteLock();
        int top = _top;
        if (_tailCommitted == _head && top > 0)         // otherwise items were pushed meanwhile, or another thread refilled
        {
            soko.Prof.Inc(soko.Prof.C.QRefill);
            int m = Math.Min(_half, top);
            // the m stack items [top - m, top) are at the start of the new span [top - m, top - m + K)
            Array.Reverse(_buffer, top - m, m);          // the newest (top of the stack) comes out first
            Rebase(m);                                   // ring first, then top, see the class comment
            Volatile.Write(ref _top, top - m);
        }
        rwLock.ReleaseWriteLock();
    }
}
