using System;
using System.Threading;
using System.Threading.Tasks;

namespace soko.Collections;

/// <summary>
/// Bucket type: the approximately-LIFO hybrid bucket (default, ring size K = SOKO_HYBRID or 32), or the plain FIFO queue
/// (SOKO_FIFO_BUCKETS, for comparisons). See README Phase 18.
/// </summary>
public static class BucketConfig
{
    public static readonly bool Fifo = Environment.GetEnvironmentVariable("SOKO_FIFO_BUCKETS") != null;
    public static readonly int RingSize = int.TryParse(Environment.GetEnvironmentVariable("SOKO_HYBRID"), out var k) ? k : ConcurrentHybridBucket<int>.DefaultRingSize;
    public static string Describe => Fifo ? "FIFO" : $"hybrid K={RingSize}";
}

public class ConcurrentBucketedPriorityQueue<T>
{
    public readonly ConcurrentAutoCreateList<IBucket<T>> buckets;
    public int lowestPriority;

    private int count = 0;

    /// <param name="lowestPriorityDetector">
    /// start the background thread that fixes a too high lowestPriority hint (only needed with several threads)
    /// </param>
    public ConcurrentBucketedPriorityQueue(int initialMaxPriority = 100, bool lowestPriorityDetector = true)
    {
        buckets = BucketConfig.Fifo
            ? new(initialMaxPriority, () => new ConcurrentExpandingQueue<T>())
            : new(initialMaxPriority, () => new ConcurrentHybridBucket<T>(BucketConfig.RingSize));
        lowestPriority = initialMaxPriority;
        if (lowestPriorityDetector) Task.Factory.StartNew(LowestPriorityDetector, TaskCreationOptions.LongRunning);
    }

    public void Enqueue(T item, int priority)
    {
        buckets[priority].Enqueue(item);
        Interlocked.Increment(ref count);

        // If this priority is lower than the known min, try to update
        int current = lowestPriority;
        if (priority < current)
            Interlocked.CompareExchange(ref lowestPriority, priority, current);
    }

    public T Dequeue()
    {
        if (Count == 0)
        {
            return default!;
        }

        int initialLP = lowestPriority;

        for (int p = initialLP; p < buckets.Count; p++)
        {
            if (buckets[p].TryDequeue(out var result))
            {
                soko.Prof.Inc(soko.Prof.C.QEmptyBucketSkips, p - initialLP);
                Interlocked.Decrement(ref count);

                // Update lowestPriority lazily 
                while (p < buckets.Count && buckets[p].ReservedCount == 0) p++;

                if (p > initialLP)
                    Interlocked.CompareExchange(ref lowestPriority, p, initialLP);

                return result;
            }
        }

        return default;
    }

    public int Count => Volatile.Read(ref count);

    // public int lpd_counter = 0;
    private void LowestPriorityDetector()
    {
        while (true)
        {
            for (int p = 0; p < lowestPriority; ++p)
            {
                if (buckets[p].ReservedCount > 0)
                {
                    // try to lower hint
                    int cur = Volatile.Read(ref lowestPriority);
                    if (cur > p) Interlocked.CompareExchange(ref lowestPriority, p, cur);
                    // lpd_counter++;
                    break;
                }
            }
            Thread.Sleep(100); // tune
        }
    }
}
