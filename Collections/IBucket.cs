namespace soko.Collections;

/// <summary>A bucket of the bucketed priority queue: FIFO (ConcurrentExpandingQueue) or hybrid (ConcurrentHybridBucket).</summary>
public interface IBucket<T>
{
    void Enqueue(T item);
    bool TryDequeue(out T item);
    /// <summary>Number of items (including ones being added right now), read without locking. Only a hint.</summary>
    int ReservedCount { get; }
}
