using System;
using System.Threading;
namespace soko.Collections;


public class ConcurrentExpandingQueue<T> : IBucket<T>
{
    private T[] _buffer;

    private int _head;          // next item to dequeue
    private int _tailReserved;  // reserved slots (may not be written yet)
    private int _tailCommitted; // committed slots (definitely written)

    private readonly ReaderWriterLockSimple rwLock = new();

    public ConcurrentExpandingQueue(int initialCapacity = 32)
    {
        if ((initialCapacity & (initialCapacity - 1)) != 0)
            throw new ArgumentException("initialCapacity must be power-of-two");

        _buffer = new T[initialCapacity];
    }

    public int CommittedCount
    {
        get
        {
            int head = Volatile.Read(ref _head);
            int tailCommitted = Volatile.Read(ref _tailCommitted);
            return tailCommitted - head;
        }
    }

    public int ReservedCount
    {
        get
        {
            int head = Volatile.Read(ref _head);
            int tailReserved = Volatile.Read(ref _tailReserved);
            return tailReserved - head;
        }
    }
    public int Count => _tailCommitted - _head;

    public T GetAt(int i) => _buffer[(_head + i) & (_buffer.Length - 1)];

    public void Clear()
    {
        _buffer = new T[32];
        _head = _tailReserved = _tailCommitted = 0;
    }

    public void Enqueue(T item)
    {
        rwLock.AcquireReadLock();
        while (true)
        {
            int head = Volatile.Read(ref _head);
            int tail = Volatile.Read(ref _tailReserved);

            if (tail - head >= _buffer.Length)
            {
                rwLock.ReleaseReadLock();
                Resize();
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

            // got slot at index = tail & (capacity - 1)
            int idx = tail & (_buffer.Length - 1);
            _buffer[idx] = item;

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
            T candidate = _buffer[head & (_buffer.Length - 1)];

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

    private void Resize()
    {
        rwLock.AcquireWriteLock();

        int head = Volatile.Read(ref _head);
        int tailCommitted = Volatile.Read(ref _tailCommitted);
        int count = tailCommitted - head;

        var _capacity = _buffer.Length;

        if (count < _capacity * 3 / 4)
        {
            // another thread resized meanwhile → skip
            rwLock.ReleaseWriteLock();
            return;
        }

        soko.Prof.Inc(soko.Prof.C.QResize);
        int newCapacity = _capacity * 2;
        var newBuffer = new T[newCapacity];

        for (int i = 0; i < count; i++)
        {
            newBuffer[i] = _buffer[(head + i) & (_capacity - 1)];
        }

        _buffer = newBuffer;

        _head = 0;
        _tailReserved = count;
        _tailCommitted = count;

        rwLock.ReleaseWriteLock();
    }

}
