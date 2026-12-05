namespace soko.Collections;

/// <summary>A bucket of the bucketed priority queue: FIFO (ConcurrentExpandingQueue) or hybrid (ConcurrentHybridBucket).</summary>
public interface IBucket<T>
{
    void Enqueue(T item);
    bool TryDequeue(out T item);
    /// <summary>Number of items (including ones being added right now), read without locking. Only a hint.</summary>
    int ReservedCount { get; }

    // Only while no other thread uses the bucket (the solver is paused, see MemoryWipe):
    /// <summary>The exact number of items.</summary>
    int Count { get; }
    /// <summary>The i-th item (0 &lt;= i &lt; Count), without removing it. The order is unspecified.</summary>
    T GetAt(int i);
    /// <summary>Removes all items and releases the buffer.</summary>
    void Clear();
}
