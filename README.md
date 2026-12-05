# soko-dotnet
Sokoban solver in dotnet

Build:
```
dotnet build -c Release
```

Run:
```
.\bin\Release\net6.0\soko.exe .\levels\orig_1.sok
```

## Phase 1 - Simple Brute-force

In the first iteration I just wanted to create the simplest solver that can solve a level. I'll improve it later.

It is able to do it by reading in a `.sok` file in text format (passed as argument).
The `Level` class is responsible for parsing the text, building a table with Cells and extracting the box positions, 
goal positions and player position. Each "position" on the board is identified by a linear index starting from 0.


The `State` class is the key component - for now. It stores:
- boxPositions - an int array storing the box positions *always* in ascending order
- playerPosition - int, the smallest position the player can reach (calculated by `CalculatePlayerReachableMap`)
- table - int array, storing walls, boxes and player-reachable cells, also acts as a path finder for `FindPlayerPath`

The `Solver` uses a BFS (breadth first search) algorithm that stores the reached, but not processed states in a queue.
Takes a non-processed state, generates all possible "moves" and checks if any of those new states have been visited or not.
For efficiency I don't count each *player move* as a step, instead I consider a *box push* a valid step. 
This reduces the number of states I need to check. 

It stops when the end state is reached (boxPositions == goalPositions). To be able to track back the necessary steps for
the solution, we keep a `CameFrom` record for each new visited state we store in `visitedStates`. It contains the state
from which the new state was reached and also the move (box, direction).

## Phase 2 - Reverse solving

In this phase I tried reverse solving the levels. It means that the BFS search starts at the end state and goes backwards
until it finds the starting state.

The tricky part is that while there's only one start state, there can be multiple end states. That is because in the 
solved state there can be multiple isolated rooms, and it doesn't matter which room the player is in.
In my implementation the sate contains (roughly) which room the player is in, so I need to start from all possible end states
where the boxes are at the goal positions, and the player is in one of the rooms.

Each "move" is a **box pull**. It is a bit harder to imagine, but essentially it's the inverse of a box push. The conditions
for when a box can be pulled in a certain direction is different from the push conditions, but very similar.

Surprisingly, the reverse solve (without any deadlock detection) performs much better, becaue it avoids a lot of states where
the boxes would be in a deadlock position. Imagine pushing a box into a corner. You can never pull a box into a corner.
There are still room for improvement, but I'm hoping that the combined forward + reverse solve will perform even better.

## Phase 3 - Forward + Backward solving

I run both the forward and backward solving (on two different threads), and whenever one of them reaches a state that has
already been visited by the other thread then we have a solution. 

In theory this should be more efficient than both of the one-direction solves, but I need to use a ConcurrentDictionary to
facilitate accessing both `visitedStates` collection from the other thread.

An interesting side effect is that the solution is non-deterministic. Whichever thread finds the "common" state will exit 
from its main loop and set the `commonState` variable, which is tested in each loop cycle in the other thread, so it can
also exit as soon as a solution is found. The solution depends on the timing of the threads. 

However, since this (and all previous) iterations are based on a BFS in push moves, all solutions are push-optimal.
E.g. the number of pushes are always the same, but the number of moves may wary depending on thread timing.

Note: There's a bug, the demo0.sok (simplest level) has a one move solution and if the *wrong* thread finishes first, 
the program runs into an error trying to index a dictionary with a null key. I'm not going to fix this, this is not the 
final solution anyway.

## Phase 4 - Dead cell marking

A "dead cell" is a cell on the board that results in a deadlock (cannot solve the level) when a box is pushed into it.
The simplest example is a corner that is not a goal position. If a box is pushed into a corner, there is no way to move it
any further. Other dead cells are empty cells along a wall in case the run does not contain goal positions and 
both ends are dead cell corners.

Example: dead cells are marked with an 'x'.

```
########       # - wall
#xxxxxx#       @ - player
#x @ $ #       $ - box
#x    .#       . - goal
########       x - dead cell
```

These cells can be detected and marked once the level is loaded and we can prevent pushing a box into them by filtering out 
these in the `GetPossibleMoves` function. This only applies to *push moves*. A pull move can never move a box into a dead cell.

Note: Even though dead cell detection only filters out moves/states from a forward solve, it still affects the dual
forward + backward solve because the two threads reach the common state sooner with less visited states on both sides.

EDIT: I found another (better?) way to detect dead cells. A dead cell is a cell from which you cannot reach any of the goal 
positions with push moves. We can simulate pulling a box (on an empty board) from each goal position into all possible cells.
The cells that we cannot reach this way are the push-dead cells. The same idea works for detecting pull-dead cells, 
just try pushing boxes from each initial box position.

## Phase 5 - Zobrist hashes and some

This is quite a big change since the last phase. I introduced Zobrist hashing for states, MoveRanges for more efficient storage 
of move lists, improved the fill algorithm, and some logic to traverse the search tree without storing the states.

### Zobrist Hashing
You can read about this on [the Wikipedia page](https://en.wikipedia.org/wiki/Zobrist_hashing). In the `Level` class we
pre-generate a 64bit random number (bitstring) for each position on the table that is empty - can be occupied by a box or the 
player. We generate another table for the player. Basically the Zobrist hash for a state is the XOR of the values where the
boxes are and where the normalized player position is. 

Theoretically it's a hash function, so it is possible that two different states have the same Z-hash value, but we're going to
ignore this for now. Essentially we can just use the Z-hash value to identify the state uniquely. 

### CompactHashTable
I can't just use an ordinary HashTable or Dictionary, right? That would be no fun. And wasting memory. A Dictionary, in addition
to the key and the value, it stores other pieces of information. The reference implementation of Dictionary&lt;TKey, TValue&gt; has 
extra [hashCode and next filed in its Entry](https://referencesource.microsoft.com/#mscorlib/system/collections/generic/dictionary.cs,61).
In addition it has a `buckets` array, which stores an int for each entry. In total that is 3x4 = 12 bytes extra for each entry.
If I only want to store a small struct (18 bytes at the moment) but millions of it, then a Dictionary would waste a lot of memory.

So I decided to do something about it. I implemented a hash table that stores my `HashState` (terrible name, I know) structs in
an array, so there's no overhead for each entry. It uses the already present `zHash` as hash code and indexes the array with it.
For collision resolution I tried [quadratic probing with alternating signs](https://en.wikipedia.org/wiki/Quadratic_probing), 
but it is actually slower than linear probing. It allows for a higher load factor while maintaining the speed, but I'm using
linear probing for now.

I also tried [Hopscotch hashing](https://en.wikipedia.org/wiki/Hopscotch_hashing), which keeps its performance with very high load factors,
but again, it is not much improvement, just complicates the code a lot.

I limited the load factor to 75% to keep the performance up, and it grows by a factor of 1.75 when more items are added.

Note: For the first original level, in phase 4, the solver needed ~1800MB RAM to store all the State objects, 
with this new hash table, it only needs ~100MB.

### Walking the Tree
Since we store the visited states in a hash table and it also stores the previous state (from where we arrived to the current state)
and the move that is needed to get to the state, we don't need to store the whole State object. The idea is that we only have 
**one active state object** which represents the state we're processing. After generating the possible moves, we apply each move
on our state, then we generate the Z-hash for that sate and store it in the `visitedStates` table. We can *undo* the move to get
back to the previous state so we can use it to process the next move.

When all moves are processed on the current state, we take the next state from the queue. Remember, it's just a Z-hash value, so
we need to "move" our only state object into that state. Fortunately we can do that by finding a path in the `visitedStates` 
table which stores our search tree. We know the Z-hash value for the current state and the one for the target state. We need to 
walk up the "parent" chain from both states (current and target) and eventually we'll find a common node on the paths. We
apply the steps in reverse (`ApplyPullMove`) when walking upward from the current state to the common node. Then
we apply the steps forward when going down on the common -> target path. This is done by the `MoveStateInto` function.

(Replaced in Phase 19: the queue entries now hold the packed state itself, so there is no walk, and the visited table
no longer stores the parent.)

### MoveRanges
First, I realized that when a state is reached by applying a move, we need to generate the Z-hash which requires the normalized 
player position, so we `CalculatePlayerReachableMap` and it is a costly operation. Then we add the state to our `statesToProcess`
queue and some time later we take that state out and need to generate the possible moves, which also needs to 
`CalculatePlayerReachableMap` - so we calculate the same reachable map twice for each state.

I had an idea that when we reach a state, we do have the reachable map, so we might as well generate the possible moves and store
them together with the sate (Z-hash) in our queue, so when we take the state from the queue we already have the moves list.

I am not sure if it is worth doing, however, because this increases the memory requirement and also we generate the possible 
moves for states that we might never need to process - if we reach the solution, then all states in the `statesToProcess` 
queue can be dropped without processing. I'll leave this in for now, the solving speed seems to be the same either way.

I didn't want to store many List&lt;Move&gt; objects (possibly millions) when a move list could be as small as 2-3 moves, each
of them a 2 byte struct, so that would need 3*2=6 bytes and a pointer to my List object is 8 bytes (with a x64 runtime).
The `MoveRanges` class can store multiple lists in a single array. When we generate a moves list it allocates a range from its 
underlying array and gives back the index. I didn't want to store the length of the list separately, so instead I sacrificed
one bit from the 16bit `ushort` that the move is encoded into, to indicate whether it's the last one in the list. This way
knowing the index where the range starts identifies the list, because we know when we reach the last move item.

Now, in order to be able to free up ranges and reuse them I had to do a little bit of maintenance logic. I know it sounds like 
I want to implement the Garbage Collector again, but my solution is more space efficient than allocating objects on the heap
(and it's fun, shhh..). When a range is freed up I store an index to it in the `firstFree` array, which is indexed by the size
of the range. Basically each size has a linked list starting at `firstFree[size]` and if there is a next range then its index
is encoded in the first two move items (needed two, because it's only 16bits and the index can be bigger). This also means I
can't allocte a 1-item range because I wouldn't be able to "reclaim" it, so the minimum size is 2.

### Fill algorithm improvements
I also wanted to improve the flood-fill algorithm which is used by `CalculatePlayerReachableMap`. I always knew that the naive
4-way fill was inefficient and it's on a hot path, so optimizing it would speed up the program a lot. 

I tried implementing a scanline fill, but surprisingly it was actually slower - maybe I'm doing it wrong? It's also possible
that the sokoban levels I'm feeding it have very narrow pathways, like a maze, and the scanline fill is only better in
cases where there are large empty spaces to fill.

I settled with a slightly improved 4-way fill - inlined the testing condition, which performs well for now. I have plans to 
reduce the use of flood-fill in the future.

## Phase 6 - Deadlocks and A* search

### Freeze deadlock detection

The basic idea is that we should detect a case when some boxes are not movable and the level cannot be solved.
See a [good description here](http://sokobano.de/wiki/index.php?title=Deadlocks#Freeze_deadlocks).
If we can detect a situation like this, we can ignore the current state, we don't need to expand it.
Deadlock detection is possible in both forward and backward solves.
First we need to detect if a box is immovable and then check if it rests on a goal position. There are cases when multiple 
boxes constitute a deadlock pattern.

#### Forward case - push deadlock

A box is not movable if it is blocked both horizontally and vertically. Blocking can occur either by a wall being next to it, 
or another box that cannot be moved. If the neighbor box can be moved, we treat it as if it was an empty cell. 
The opposite directions (left-right, up-down) have the same condition: the cell next to the box in both directions is empty. 
For example: if both the left and right neighbor of a box is empty, it is pushable in both left and right directions (horizontally).

Example deadlock: two boxes next to each other at a wall. If they are not on goal positions then this is a deadlock situation.
```
####
 $$
```
Let's assume we just pushed the left box, so we first examine if the box is movable:
- it is not movable vertically because of the wall above it
- it is movable horizontall ONLY IF the right box is movable
Next we need to check if the right box is movable:
- it is not movable vertically because of the wall above it
- it is movable horizontall ONLY IF the left box is movable

You can see that this is a circular dependency between the two boxes, and that means neither can be moved.

The deadlock check is implemented with a recursive function that does simple checks first (is there a wall blocking the box, 
or an empty cell on both sides), then if it finds that there is a box next to the current box, it needs to calculate if 
that neighbor box is movable by calling itself.

How do we avoid infinite recursion here? We mark the boxes that we're currently visiting - just like in a DFS (depth-first search) in a graph.
This means when the recursive calls circle back and ask `isBoxMovable(box)` for one of the boxes that we're currently evaluating (marked), 
then the answer is NO, it is not movable, they are stuck together (like in the example above).

After discovering that the box we just pushed is not movable, we need to look at *all the boxes* that are marked, because they participate in the deadlock.
Check each marked box and if any of them is not on a goal position, then this is a deadlock.

#### Backward case - pull deadlock

This is very similar to the push deadlock, but the is-pullable condition is not symmetric for opposite directions. For a direction there needs to be two empty
cells next to it. Pull deadlocks are less frequent, and can be unintuitively strange configurations, but they occur.

Example: the box can be pulled up and then right, but after it gets into the middle cell, it is a pull deadlock (actually a dead cell).

```
..#..      ..#..
.....      .....
#...#  =>  #.$.#
.$...      .....
..#..      ..#..
```

### A* search

I decided to try the [A* search algorithm](https://en.wikipedia.org/wiki/A*_search_algorithm) instead of 
[the BFS](https://en.wikipedia.org/wiki/Breadth-first_search) that we used this far.
The `statesToProcess` queue is responsible for the order we processed (expanded) each board state, and 
it made sure we process the states in their discovery order, which is basically a BFS. This finds the 
shortest path (push optimal solution) to an end state, but it needs to process a lot of states.

A* on the other hand tries to process the states first that are more promising to lead to a solution sooner.
However, it relies on a heuristic function that estimates the remaining distance from a state to the end state.
"Distance" here means the number of steps or box pushes.

How do we calculate the number of pushes required to "finish" the game from the current state?
A number of ways [are described here](http://sokobano.de/wiki/index.php?title=Solver#Pushes_Lowerbound_Calculation).

We start by calculating the absolute minimum pushes needed to move every box to one of the goal 
positions. We treat each box as if there were no other boxes on the board. We can pre-calculate the minimum 
push distance from every cell to every goal position and use a lookup table when doing the heuristic calculation.
We also need to match every box to one of the goal positions, and *exactly* one box for each goal.

The optimal minimum cost perfect matching can be calculated, but it's a very expensive algorithm, so instead I just
use a greedy approach: choose the box-goal pair that has the lowest cost (shortest push distance) and continue with 
the next lowest that includes a box and a goal that has not been selected yet. This is not optimal, but it is fast
enough that we can perform this for every state. (Needs sorting all possible k^2 pairs by distance)

This could still be improved in different ways:
* Incrementally update the matching since only one box is pushed at every step
* Handle [linear conflicts](http://sokobano.de/wiki/index.php?title=Solver#Linear_Conflicts)
* Handle [frozen boxes](http://sokobano.de/wiki/index.php?title=Solver#Frozen_Boxes)

Now we have a heuristic distance, we can calulate the `f(n) = g(n) + h(n)` value for the current state and use it as
the priority in a *priority queue*. This means we add the pushes required to reach the current state and the heuristic
distance, which gives us an estimated total push count. This resulted in finding the solution quicker in most cases.

I had an idea: why do we use the total distance, why not just the remaining (heuristic) distance `h(n)`? 
Picking the state with a lower remaining distance should take us closer to the end state, right? Indeed, it seems to 
find the solution even faster if I use just the heuristic distance instead of the total distance.
I am not entirely sure why it gives better results, but I have some ideas. Probably the fact that every "edge" in our 
graph has a cost of 1 push makes it a special case compared to a graph with arbitrary costs. Another fact is that
the number of states (graph nodes) is so big and there is a high chance that a solution exists going through
any specific state. This finds a less optimal solution, but does it quicker.

## Phase 7 - Multi-threading (2025)

In order to accomodate multi-threading, I need to use concurrent/thread-safe collections. 
There are two main collections that we need to handle:

### CompactHashTable
Since this is a custom implementation, I have the joy of making it thread-safe :)
There are multiple improvements since the first time I implemented it.

#### New probing algorithm
First, I decided that I needed something better than linear probing, but I was reluctant to use complicated 
algorithms that I considered earlier. The result is a relatively "simple" idea, it's a mix of double/multiple hashing with linear probing. 

Linear probing is fast, as long as there are only a few items to check. The main reason is that modern CPUs read a whole "cache line" into cache from memory at once. That's 64 bytes in most CPUs. I decided to split the single `HashEntry<TValue>[] entries` array I had into two parts: `ulong[] keys` and `TValue[] values`. This will be better for lock-free concurrency as well. I can fit 8 keys (8 ulong = 8*8 bytes) in a cache line, so it make sense to do linear probing in a 8 key "bucket". So we split the whole array into 8 key buckets and the first hash results in an index of one of the buckets, we do a linear search inside that bucket, and if we don't find the key there, then we generate a next hash with a (hopefully) different bucket index. 

How do I generate the multiple indexes? I realized that the Zobrist hash is already a 64 bit "random" bitstring that is evenly distributed on the whole target range, so why don't I just use the last N bits to index the array (buckets). This means I need the size of the array to be a power of two - previously it was a prime, but I think the Zobrist hash distribution is good enough, so we can use a bit of optimization: binary bitmasking to compute the index, instead of modulo. 

The 64 bits in the Zobrist hash is plenty enough to get two sets of N bits. I can get maximum 2x32 bits, but 32 bits equals 4 billion buckets, so 4x8=32 billion entries. Each hash entry is 18 bytes, so it would require 32*18=576 GB memory to fill a hashtable and this is only half of it, because we have a forward and backward hashtable. We're good for now! 

Ok, but that's only 2 independent indexes I can get from a 64 bit hash code, right? Yes, and since we need a way to continue probing if we don't find the key in the 2 buckets, I decided to use `index3 = index1 XOR index2` as the starting index for the final step, which is an unlimited linear probing. This algorithm results in **~4.5 probes** per key-lookup with **90% max load factor**!

UPDATE: I realized that I don't need to divide the array into disjunct 8-key buckets, I can just use the N-bit bitstring as a starting index of a 8-key contiguous strip that I scan. This way there are no "buckets", the strips overlap, but there is less chance that the first index I check is occupied. Previously, the second slot of the bucket would only be filled if the first slot was taken, but now there is a chance that another hash points to that index directly. With this change, the probes per key-lookup **went down from 4.5 to 2.5** keeping the 90% max load factor.

#### What about multi-thread access?
I was keen on doing this without locking. At least not using the traditional `lock (obj) {...}` construct. I heavily rely on the `Interlocked` functions. 

What can we say about our use-case of the hashtable, that makes it easier to implement thread-safe operations?
- We insert a key once
- Never remove a key
- Never update an existing entry

The most critical issue occurs if two threads try to insert the same key at the same time. For this, I use a per-slot "lock" mechanism. I use the `ulong[] keys` array entries as "indicators". I had to reserve two special values that can never be valid keys:
- 0 (zero) means the slot is empty  - same as before
- 1 (one)  means the slot is "locked" for writing

The thread that wants to write to the slot tries to "lock" it with `CompareExchange(ref keys[idx], 1, 0)`, which means "if it's 0 then write 1 there, otherwise fail". This guarantees that only one thread can lock the slot. If it's successful, it writes the value into `values[idx]` and then "commits" the write by writing the valid key into `keys[idx]`. Any other reader/writer thread will SpinWait() if the key slot is 1 (locked). This also guarantess that a reader will not read the payload from `values[]` while it's being written, only when the key is in its place.

What happens if the hashtable gets "full" ? We need to double the size to keep it as a power-of-two. The "only" issue is that we need to copy the entries into the new array and basically "re-hash" each item. While we do this, we **cannot allow any other thread to write** to the hashtable! Reads are OK, but we need some kind-of exclusive lock here to prevent threads from writing to it. With the per-slot locking, during normal operation, multiple threads can write, but when we need to resize, we have to stop them. This logic is very similar to *ReaderWriterLock*! In fact that is what I use here. I implemented my own `ReaderWriterLockSimple` which uses `Interlocked` functions. This is a "dumb" implementation, if the lock/release functions are not used in the correct order, it won't work! I know that the name is misleading, because it should be "WriterResizerLock", but I'll stick to the traditional naming.

All operations are thread-safe now, without using heavy locks. The threads will SpinWait if there is contention. 

### PriorityQueue
The other collection that is used heavily is the priority queue for the A* "working set". 
This far I used the built-in `System.Collections.Generic.PriorityQueue<TElement, TPriority>`, but there is no concurrent version of this. At least not in the BCL. There are third party libraries that implement this, but most just uses `lock ()`, which I wanted to avoid. Of course, I had to write my own! 

Assumptions / Requirements:
- The priority values are small-ish integers (0 - 1000) - this is because it's the number of pushes needed to solve the level and the levels I'm looking at are relatively small.
- Multiple threads will Enqueue/Dequeue 
- Need an efficient way to return "a lowest priority item". 

I implemented a `ConcurrentBucketedPriorityQueue`. The main idea is that because the priority values are low integers, we can use "buckets" to store items with the same priority. We can use an array and index it with the priority value. It stores the priority values implicitly in the index of the "bucket". Each bucket is a `ConcurrentExpandingQueue`. 

#### ConcurrentExpandingQueue
This also needs to be thread-safe and lock-free, of course! It uses an array as a ring buffer, similar to the normal `Queue<T>` implementation. There is a `head` index where `Dequeue()` takes the items from, but there are two "tail" indexes: `tailReserved` and `tailCommitted`. This is needed becuase the `Enqueue()` operation first needs to reserve a slot by incrementing `tailReserved` and then write the data into that index, and finally increment `tailCommitted`. The `Dequeue()` only reads what is already committed. 

If there was only one tail index, then the reader (Dequeue) would think that the data is already there if the index was increased, so it could happen that the writer had not finished writing the data, so the reader would read incorrect data. Again, all operations use `Interlocked` functions to guarantee atomicity for the threads. 

The "Expanding" in the name indicates that it auto-expands when the queue is full. It's using the exact same mechanism as CompactHashTable: `ReaderWriterLockSimple`.

NOTE: In theory, for the PriorityQueue, we don't necessarily need a FIFO, we just need to return *any* item with the lowest priority. For a bucket, we could use a stack (LIFO), but in that case the contention would be higher, because both the readers and writers would try to access the same side (tail or top) of the array.

#### ConcurrentAutoCreateList
The bucketed priority queue has a list of queues (`ConcurrentAutoCreateList<ConcurrentExpandingQueue<T>> buckets`). The queue implementation we discussed already, but the list that holds the queues is custom as well. Initially, the list starts "empty". It has an initial capacity (100) which gets expanded as soon as you index a bucket that is out of the capacity limit. Each "item" (queue) starts as `null` and only gets created when it is accessed. This requires some synchronisation, because if two threads try to create the bucket at the same index, then we need to make sure there's only one bucket/queue that gets used by both threads. This is done by providing a factory() function and the same thing as before : `Interlocked`.

#### Keeping track of the lowest priority bucket
Now, this one was a real challenge! And I used a dirty hack to work around it.

Let's say we want too keep an `int lowestPriority` that always tells us which bucket is the lowest, non-empty one. The `Enqueue()` needs to lower this if somebody puts a lower priority item in the PQ. The `Dequeue()` needs to increase the value if we took out the last item from that priority bucket. Simple, right?

The problem manifests when Dequeue() takes out the last value from a bucket, so it scans for the next non-empty bucket, but in the meantime another thread puts a new item into that same priority bucket. The value of `lowestPriority` - at this point - is still the same, so the writer does not try to update it, because the new item's priority is not lower. If Dequeue() determines the new (higher) value, it could use a `CompareExchange()` but since the value has not changed, it would commit the new value. At this point we have an item in the PQ with low priority which might not get dequeued because the `lowestPriority` is pointing to a higher bucket!

Dequeue() could re-check before the `CompareExchange()` if the bucket it took from is still empty at this point, but there is always a chance that another thread inserts an item to exactly that bucket between checking (Count=0) and updating the `lowestPriority`. The only solution - that I can see - is to lock the whole bucket while taking an item from it and updating `lowestPriority`, so no other thread could insert (Enqueue) an item. That is very restricting locking that I want to avoid!

How do we fix this? We don't! 

What happens if this issue manifests? The `lowestPriority` is incorrect, it's higher than the real lowest priority non-empty bucket. So the next Dequeue() will return an item which is not the real lowest priority. Is that a problem? Not really, as long as that item will get dequeued *eventually*. Yes, we might be processing non-optimal states for a while, but since the goal of the solver was never to find the optimal solution, just find one, "this is fine". 

OK, but we need to get to that state eventually, right? My dirty hack is to run a background "cleanup" thread that scans the `0..lowestPriority` range and adjusts the `lowestPriority` value if it finds a non-empty bucket. It could be tuned as needed, but I set it to run the check every 100ms. In most runs this issue never manifests, but sometimes I saw 1 or 2 adjustments during a run that processed 10 million states.

### Multiple State objects
The last thing we need to support multi-threading is clone the "full state" objects, because each thread will mutate its copy. The `State` class got a copy constructor so we can clone the starting and all the end states for each thread.


## Phase 8 - Heuristic Distance and Player Reachability Improvements (Claude)

### Where does the time go?
Before optimizing anything, we measured. Wall-clock time is a poor metric for this solver: with multiple threads 
the search takes a different path on every run (`orig_43` took anywhere between 1:38 and 2:18 with the same executable).
Instead, we look at *how the CPU time is split* between the parts of a state expansion, which is stable across runs.

`Prof.cs` is a tiny per-thread profiler. Each thread accumulates `Stopwatch` ticks per section and counts events
(CAS failures, spins, resizes) in its own arrays, so measuring doesn't add contention of its own. All methods are marked 
`[Conditional("PROFILE")]`, so in a normal build the calls are removed by the compiler. To enable it:
```
dotnet build soko.csproj -c Release -p:Profile=true -o bin/prof
```
The result for `orig_43` (49M expansions, 322M child states, 12 threads) was a surprise:

| Section                                 | Share of thread-time |
|-----------------------------------------|---------------------:|
| Heuristic distance                      | 41%                  |
| MoveStateInto (walking the tree)        | 19%                  |
| GetZHash (player reachability fill)     | 18%                  |
| CompactHashTable TryAdd + ContainsKey   | 10.5%                |
| Generating moves                        | 4.6%                 |
| Priority queue Enqueue + Dequeue        | 3.5%                 |

The concurrent collections are *not* the bottleneck, and the contention counters show that the lock-free design works:
less than 0.05 CAS retries/spins per expansion. A `dotnet-trace` sampling profile of the normal build agreed, and also 
showed that ~6.5% of the time was spent in `Array.Sort` inside the heuristic. So the heuristic is the place to start.

### How the heuristic worked
For every box that is not on a goal yet, and every goal that is still free:
1. look up the precomputed push distance from the box to the goal (`HeuristicDistances.Pushes[boxPos][goalIdx]`)
2. walk the "optimal" path from the box to the goal, cell by cell, following the decreasing distances, 
   and add +1 for each cell that has a box on it (that box will have to be moved out of the way)
3. add the `(box, goal, distance)` tuple to a list

Then sort the list by distance and do the greedy matching (see Phase 6).

With 9 boxes that's 81 box-goal pairs, each path is ~10-30 cells long and every step checks 4 neighbours in a jagged 
`int[][]` array. That's a lot of work to do for *every single state*, but notice that the path itself only depends on the 
(box position, goal) pair, which never changes during the search. Only the positions of the *other* boxes change.

### Path masks
So we precompute the paths once per level, as bitmasks. 

First, every non-wall cell gets a compact index (`HeuristicDistances.CellIndex`), walls get -1. This keeps the masks short: 
a level with 150 free cells needs only 3 `ulong`s (`MaskWords`) per mask, regardless of the table width.

Then for every (box position, goal) pair we do the same walk as before (same tie-breaking order: left, right, up, down) 
and set the bit of every cell we step on. The start cell (the box itself) is not included, the goal cell is. 
```
 board             path mask for box B -> goal G
#######            #######
#     #            #     #
#B $  #     =>     #B*** #     * = bit set (the start cell B is not part of the path)
#   G #            #   * #     G's cell is set as well
#######            #######
```
In this example the box `$` is on the path, so `B -> G` costs its push distance (4) + 1.

The masks are stored in one flat array: `PushPathMasks[(pos * numBoxes + goalIdx) * MaskWords + word]` (and the same for 
pulls). For `orig_43` (19x11 cells, 9 boxes) that is less than 100 KB per direction, shared read-only by all threads.

During the search, `GetHeuristicDistance()` first builds a bitmask of the current box positions (`boxMask`, 9 bits to set), 
and then the penalty for a pair is just:
```csharp
for (var i = 0; i < maskWords; i++)
    distance += BitOperations.PopCount(pathMasks[m + i] & boxMask[i]);
```
2-3 AND + POPCNT instructions instead of walking 20 cells with branches.

### Sorting
The old code sorted `(int box, int goal, int dist)` tuples with an `IComparer`, which means an interface call for every 
comparison and no vectorized sort. Now each pair is packed into a single `long`:
```
key = dist << 32 | box << 16 | goal
```
Sorting a primitive `long[]` with `Array.Sort` is a lot faster, and the box and goal are unpacked from the low bits during 
the greedy matching. (This limits us to 65535 boxes. We'll survive.)

A side effect: the old comparer only compared `dist`, and `Array.Sort` is not stable, so pairs with equal distances came 
out in an arbitrary order, and the greedy matching could choose a different pair, giving a different total. The packed 
key breaks ties by box, then goal, so the heuristic is now deterministic.

### Verification
While developing, the old and the new implementation ran side by side on every call, on 8 levels (~14M calls):
- every single (box, goal) distance + penalty was identical
- the final totals differed in 1-11% of the calls, purely because of the tie order. With the old comparer changed to 
  the same tie-break (dist, box, goal), the difference went to **zero**.

### Result
| `orig_43`                         | Before  | After       |
|-----------------------------------|--------:|------------:|
| Heuristic time per child state    | 1.48 µs | **0.41 µs** |
| Heuristic share of thread-time    | 41%     | 16%         |
| Total thread-time per expansion   | 23.7 µs | **16.2 µs** |
| Wall time (normal build)          | 1:38 - 2:18 | 1:21 - 1:23 |

The heuristic is ~3.6x faster and the whole expansion is ~32% cheaper. The new order of the hot spots: 
GetZHash flood fill (26%), MoveStateInto (25%), heuristic (16%), CompactHashTable (13%).

### Player reachability
Next on the list is the flood fill. A quick recap of how `PlayerReachable` works: the `table` holds `WALL` and `BOX` 
markers, and every cell the player can reach holds the current *watermark* value (`currentReachable`). Instead of clearing 
the table before every fill, the watermark is incremented, so all the old values automatically become "not reachable". 
`CalculateReachableMap()` does the (lazy) full fill when the table is not `valid`, and it also computes `playerPosition`, 
the *normalized* player position: the minimum cell index of the player's area. This goes into the Zobrist hash, so the 
fill is needed for every new state.

There was already some incremental logic in the push/pull functions: if the box moved inside a corridor in a way that 
obviously didn't open or close anything, only the two changed cells were updated and the table stayed valid. In every 
other case the table was invalidated, and the next lookup did a full fill. Counting what happens on `orig_43`:
- **87%** of the reachability lookups needed a full fill, ~65 cells each
- **64%** of the child moves started from an already invalid table, so no incremental rule could even be tried

Why the second one? For every child we apply the move, compute the hash, then *undo* the move. The undo is a move as well,
and it invalidated the table more often than not, so the next child started with an invalid table.

#### Restoring the parent's table
The parent's table is valid right after generating its moves (`GetPossiblePushMoves()` needs it). So we save a copy 
(`State.SaveReachable()` into the - until now unused - `prevReachable`), and when undoing a child, 
`State.UndoMoveRestoreReachable()` moves the box back and simply *copies* the saved table back with `PlayerReachable.CopyFrom()`.
That's a ~200 int `Array.Copy` instead of an incremental update or a fill. It restores the watermark too, which is safe, 
because the whole table is copied, there can't be any "newer" watermark values left in it.

(It seems this idea was there before: a commented-out `//bckState.StorePrevReachable();` from 2021 saved the table, but never restored it.)

Now every child starts from a valid table, so the incremental rules can be applied to every single child move.

#### Incremental update
A box move from cell **A** to cell **B** does two things to the player's area, and the same logic works for pushes and 
pulls (forward and backward search). All four move functions now call the same `UpdateIncrementally()` after updating the 
two cells.

**Opening (A becomes free)** is the easy part. If A is reachable - always true for a push, the player stands there; for a 
pull it's reachable if any neighbour other than B is - its other neighbours might belong to a room that was closed off 
before. We flood-fill from A with the *current* watermark. The fill only enters cells that are not reachable yet, so it 
costs exactly the size of the newly opened room(s), and nothing if no room opened. The watermark trick makes this 
incremental for free.

**Closing (B becomes a box)** is the hard part, because it can split the player's area in two. We can't know that without 
a search, but there are cheap cases where we know it *doesn't*:
1. B was not reachable (it was in another room) - nothing changes for the player
2. B is a *leaf*: besides A, it has at most one free neighbour. Before the move A was a box, so the player must have 
   reached B through that single neighbour, which is therefore connected to the player without B. This is the generalized
   version of the old corridor rule.
3. The *ring test*: look at the 8 cells around B. If all the free neighbours of B are in one continuous run of free cells
   around the ring, they are still connected to each other without B, so removing B can't disconnect anything.
```
 ring of B:     . . .           . # .
                A B .           A B #
                . . #           # . #
                one run         N and S only meet through B
                -> safe         -> full fill (they might still be connected around a loop)
```
The ring test is a lookup in a precomputed 256-entry table (one bit per ring cell). If none of the 3 cases apply, we 
fall back to the full fill, same as before.

Finally `playerPosition` is kept up-to-date: the fill from A returns the minimum cell it visited, and if the box covered 
the minimum cell, we scan forward to the next reachable one (there is always one: the player's cell).

#### Verification
Both changes were verified against the full fill while developing:
- after every undo, the restored table was compared with a fresh full fill (8 levels)
- after every incremental update that kept the table valid, the table was compared with a full fill started from the 
  player's actual cell: same reachable cells, same `playerPosition`. 37M updates on `orig_3`, 169M on `orig_43` and 
  18 other levels: **0 errors**. To make sure the check itself works, the opening fill was removed on purpose: it 
  reported mismatches immediately.

#### Result
Measured with the profiling build on `orig_43` (the per-cell fill counter makes this build slower, compare the rows, not 
with the tables above):

|                                         | Before  | Restore parent | + Incremental rules |
|-----------------------------------------|--------:|---------------:|--------------------:|
| Child moves starting from invalid table | 64%     | 0%             | 0%                  |
| Child moves that keep the table valid   | 10%     | 26%            | **48%**             |
| Full fills per expansion                | 7.34    | 5.74           | **4.34**            |
| Flood fill (GetZHash) per expansion     | 5.9 µs  | 5.0 µs         | **3.1 µs**          |
| Thread-time per expansion               | 20.3 µs | 18.1 µs        | **14.8 µs**         |
| Wall time (normal build)                | 1:21 - 1:23 | 1:01 - 1:05 | **0:41 - 1:01**    |

Over the whole of Phase 8, `orig_43` went from 1:38 - 2:18 to 0:41 - 1:01. The hot spots now: MoveStateInto (25%), 
flood fill (21%), heuristic (17%), CompactHashTable (14%).

### CompactHashTable: cooperative resize
The profile showed a smaller, but annoying issue: when a visited table gets full (90% load factor), it doubles its size,
and the resize was done by a single thread, while every other thread that wanted to insert just spun on the write lock.
On `orig_43` there are 4-6 resizes, 2-4 seconds in total, and the last ones copy ~60M entries.

The threads that are waiting anyway might as well help. The resize now works like this:
1. Only one thread starts the resize (`resizeInProgress` flag, `CompareExchange`). Other threads that also hit the load 
   factor limit just return and continue.
2. It takes the write lock. That waits for the inserts already in progress, and blocks the new ones.
3. It allocates the new table and publishes a `ResizeJob`. The old table is split into chunks of 64K slots.
4. Every thread that tries to insert now (`AcquireReadLockOrHelpResize()`) doesn't spin, it *claims* a chunk with
   `Interlocked.Increment(ref job.nextChunk)` and copies it. Each chunk index is handed out exactly once, so it doesn't 
   matter how many threads show up to help (with no helpers the starting thread copies everything itself). When there are 
   no chunks left, it waits until the resize is finished.
5. The starting thread copies chunks as well, then waits until `chunksDone == totalChunks`, publishes the new table and 
   releases the write lock.

The single-threaded copy didn't have to care about thread safety, but now several threads write the new table at the 
same time. Luckily we already have the per-slot "lock" from `TryAdd()`: CAS the key slot `0 -> LOCKED`, write the value, 
publish the key. Every key of the old table is copied exactly once, so we don't have to worry about duplicates.

Readers are not affected at all: nobody writes the old table during the resize, so they can keep reading it until the new
table is published.

A small but important detail: while a thread waits for the resize to finish, it must only *read* the lock state
(`IsWriterWaitingOrActive`). If it kept trying to get the read lock (increment + decrement `_readers`), the resizer, which 
is waiting for `_readers` to drop to zero, could be delayed again and again.

#### One resize at a time
During a resize both the old and the new table are in memory, and if the forward and the backward table happened to 
resize at the same time, the memory peak would be even higher. Resizes are rare and take many milliseconds, so this is 
a place where a plain `lock` on a static object (`CompactHashTableGlobal.ResizeLock`) is perfectly fine. (It's in a 
non-generic class on purpose: a static field in `CompactHashTable<TValue>` would exist once per `TValue` type.)

The order matters: the resizing thread takes **its own write lock first**, and only then the static lock. The other 
threads that reach the load factor limit don't block in `Resize()`: because of the `resizeInProgress` flag they return 
immediately (that's what lets them help with the copy later, in `AcquireReadLockOrHelpResize()`). So if the resizing 
thread waited for the static lock (or allocated the new table) without holding the write lock, the other threads would 
keep inserting into the 90% full table, and it could fill up completely - and then the probing in `FindKeyOrEmpty()` 
never finds an empty slot and loops forever. This is not just theory: an earlier version that let the table work while waiting 
hung immediately in the stress test, where the tables start at 16 slots.

#### Stress test
A standalone stress test compiles the real `CompactHashTable.cs`. 12 threads each insert *all* the keys, each thread in 
its own random order, into tables that start at 16 slots, so they resize ~20 times per round, with 1, 2 or 4 tables 
growing at the same time. It checks that every key was accepted by exactly one `TryAdd()`, that every key is present 
afterwards with its own value, and that a key is visible right after `TryAdd()` returned. Up to 360 resizes per run: 
no errors.

#### Result
| Resize time                                   | Single-threaded | Cooperative |
|-----------------------------------------------|----------------:|------------:|
| Stress test (30M keys, 12 threads, 42 resizes) | 1.65 s         | **0.60 s**  |
| `orig_43` (profiling build, 4-6 resizes)       | 2.0 - 4.0 s    | **1.28 s**  |

The resize was only 2-3% of the total run time, so this is not a big win for the solving time, but the pauses are 
~3x shorter. The memory peak during a resize is still the same: old + new table.

### Move generation without allocation
`GetPossiblePushMoves()` / `GetPossiblePullMoves()` used to be iterators (`yield return`), always called with `.ToArray()`:
an iterator object and an array for every expansion, which caused most of the ~750 gen-0 GCs per `orig_43` run. Now they
write into a `Move[]` buffer owned by the solver thread and return the count: 7 GCs per run, move generation 22% faster.

### Holding back the best child
Every dequeued state has to be re-created with `MoveStateInto()` (walking the search tree, ~50 steps on average), which is
the most expensive part of an expansion. But a child of the current state is just 1 step away. So the best child of an
expansion is not put into the queue: if its priority is not worse than the queue's lowest priority, the same thread
expands it next (1-step walk, no Enqueue/Dequeue). `HoldSlack` allows a bit worse children too, but that makes the search
greedier, and the effect on the number of visited states was lost in the run-to-run noise, so it's 0. The gain is
small (~3% more states/s): the best child is usually *worse* than the queue's best (a push that doesn't decrease `h`
increases the priority).

### Tunnels
A tunnel cell has walls on both sides (perpendicular to the movement). If a box is pushed onto a tunnel cell (not a goal),
and the next cell is a tunnel cell too, the only child of that state is pushing the same box further. Any position inside
the tunnel is equivalent for the rest of the board: the box blocks the tunnel the same way wherever it is, and pushing it
deeper only frees cells behind it. Two boxes can never be in the same tunnel (without goals in it): the player can never
get between them, so they can only be pushed towards each other, and the freeze deadlock check catches them when they touch.
We stop at the last tunnel cell (pushing the box out of the tunnel is a real choice), and on goals (the box might need to
stay there). The backward search does the same with pulls (initial box positions instead of goals).

The forced child is always "held back" (see above), so the search goes depth-first through the tunnel. The move generator
gets the continuation as a filter, so only that one move is checked instead of generating all moves.
`orig_3`: ~13M instead of ~18-19M visited states, 5.2-6.0s instead of 7.8-8.7s.

A side note: the same-box detection (`isSameBoxAsBefore`, used for `PunishNotSameBox`) only works if the cell beyond the
box was reachable before the push, so pushes along a corridor are punished as if the player switched boxes. That looks like
a bug, but the "fixed" version is much slower on the bigger levels (`orig_3`: 6s vs. >90s), so `PunishNotSameBox` seems to
be tuned with it. The fixed version is behind the `SOKO_NEW_SAMEBOX` environment variable.

### Faster flood fill
A benchmark on real boards (random push/pull walks with the solver's own `State`, all variants cross-checked) compared the
current fill, an optimized version of it, the scanline fill (`Filler.Fill3`) and two bitboard fills (`ulong` per 64 cells,
`R = (R | R<<1 | R>>1 | R<<w | R>>w) & free` until nothing changes):

| Level        | Filler2 | Filler2Opt | Fill3 | Bitboard |
|--------------|--------:|-----------:|------:|---------:|
| orig_3       | 277 ns  | 153 ns     | 246 ns| **108 ns** |
| orig_43      | 363 ns  | 219 ns     | 374 ns| **174 ns** |
| orig_4       | 450 ns  | **242 ns** | 292 ns| 257 ns   |
| maze 41x31   | 1700 ns | **938 ns** | 1321 ns | 3254 ns |
| room 30x30   | 4816 ns | 2628 ns    | 2658 ns | **1292 ns** |

The bitboard costs words x iterations (the longest walking distance), so it wins in open rooms and loses badly in mazes.
The optimized stack fill is 1.6-2.4x faster everywhere: the stack is a plain `int[]` with the stack pointer in a local
(register) instead of `DynamicList` (whose fields are read/written through memory on every `Add`/`Pop`, with a capacity
check), and no bounds checks (each cell is pushed at most once, and the wall perimeter keeps the fill inside the table).
In the solver: ~7-13% more states/s.

### ContainsKey false positives
`ContainsKey` did `keys[FindKeyOrEmpty(key)] != 0`. For a missing key the probe returns an empty slot, and another thread
can insert a *different* key into that slot before the second read, so it reported a key that wasn't in the table. Rare
(2-3 times in ~40M queries in a stress test), but the solver does hundreds of millions of these checks: once in a while it
took a non-existent state as the meeting point of the forward and backward search, and `PrintSolution` looped forever
(looking up key 0 matches any empty slot) until it ran out of memory. Fix: compare with the key.


## Phase 9 - Goal room packing

### Simple case: one goal room

* find a single "choke point" 
  *  a cell that when blocked, it cuts off all goal positions from all initial_box_positions (unreachable)
  * closest to the goal room: smallest goal room area
  * should not be on a goal position!
* find a "solution" to goal room packing using A* algorithm:
  * cut off the goal room: put (imaginary) walls around the player position which is just behind the choke point
```
Goal room of original level 1
   ###### 
####  ..#  @ - player
  W@C ..#  C - choke point
# ##  ..#  W - added wall
#########    
```
* _
  * special GetPossibleMoves(): Spawning a box at the choke point can be a possible move if 
    * the choke point and the cell ahead of it (relative to the player) are empty
    * there are less than `numBoxes` boxes in the goalroom
  * GetHeuristicDistance(): simpler than before - just add up the distances of each box to a goalposition, if the box is not spawned yet, then use the choke point as its location
  * mark the move (step) that spawns a box with a special flag 

* find a solution to the "main" part with A* algo:
  * Each box now has to land on the choke point: GetHeuristicDistance() is simpler, add up the distances of each "existing" box to the choke point
  * Once a box is pushed into the choke point, it is despawned - removed from the playing field, and we mark this step with a "despawn" flag
* finally we combine the two solutions:
  * (first box moves to choke point)(from choke point to final goal)(second box moves to choke point)(...)

### Multiple goal rooms
* similar to the simple case, but solve each goal room separately
* the "main" solve will have multiple choke points (sinks) and those will act as goal positions where we need to push boxes, but they have a capacity now.

### Implementation (Claude)
This implements the simple case, with one restriction: the choke point must be a **tunnel cell** (walls on both sides),
so a box can only go straight through it into the room.

#### Detecting the goal room (`GoalRoom.cs`)
For every candidate cell C (not a wall, goal, initial box or the player), treat it as a wall and flood-fill from one goal.
That's the room. C is valid if the room contains all goals, no initial box and not the player, and C is a tunnel cell
along some direction d with C+d inside the room and C-d (the entry cell E) and C-2d (where the player pushes from) outside.
The smallest valid room wins. `soko.exe level.sok --goal-room` draws the result. 5 of the test levels have one:
```
orig_2                     C = choke point, E = entry cell
##############             . = goal, , = other room cell
#..,,#     ###
#..,,# $  $  #
#..,,#$####  #
#..,,CE@ ##  #
#..,,# #  $ ##
```
Why a tunnel cell? A choke point with diagonal walls can have several push directions into the room, and then the two
phases interact: the main phase delivers the box from one side, but the room plan may need a push from the other side,
and the path there could be blocked by other boxes outside. With a tunnel cell there is exactly one way in, and after
pushing a box onto C the player stands on E, exactly where the push into the room starts. (The very first version took
the smallest room, and that was always one cell *inside* the room, next to the doorway.)

#### Room phase (`GoalRoomPacking.PlanRoom`)
A small, single-threaded A* over the room: the boxes are a bitmask over the room cells + C (at most 64 cells), plus the
normalized player position. Moves: pushes inside the room, and *spawn*: a box appears at C, if C is free, the player can
reach E and not all boxes are in yet. The player can only use the room, C and E. Heuristic: for each box not on a goal the
pushes to the nearest goal, for each not-yet-spawned box the distance from C (+1). Dead cells and 2x2 freeze deadlocks are
pruned. The result is a packing plan: for every box, the pushes between its spawn and the next spawn. It's cheap: 104 to
7,375 states, up to 1.9M for the 20-goal room of `orig_4` (2 seconds).

#### Main phase: the virtual corridor
Instead of teaching the solver to make boxes disappear ("despawn"), the main level is built so that it's a plain Sokoban
level: the room becomes walls, and behind C there is a straight, 1-wide **virtual corridor of N goal cells** (N = number
of boxes), the table is padded if it doesn't fit. Every box has to be pushed through C into the corridor, which is
exactly "push it onto C and it disappears", and the whole solver (bidirectional search, deadlocks, heuristic, tunnels)
works unchanged:
```
####################
############     ###
############ $  $  #
############$####  #
#..........  @ ##  #      orig_2's main level
############ #  $ ##
############ ##$ $ #
######### $  $ $ $ #
#########    #     #
####################
```
The corridor must not cross or touch the outside area; if it would, we fall back to the normal solver. The corridor
cells are goals, but the tunnel rule still pushes boxes along it (`Level.sinkCorridor`): all its cells have to be filled,
so a box that stops early would block the rest. That halved the main phase (`orig_3`: 1.07s -> 0.48s).

#### Combining the solutions
The main phase's pushes inside the virtual corridor are dropped, and after the k-th push onto C, the k-th segment of the
room plan is inserted. Then the walking moves are computed by replaying the pushes on the real level, and the result is
checked by the verifier. Why it's valid: after a box is pushed onto C the player is on E, where the room plan starts; the
room plan only uses cells that are the same in the real level; the main phase never touches the room, and when it
continues, C is free (the plan moves every box off C before the next spawn) and the player can walk out of the room (the
next spawn requires E to be reachable). If any step fails, the normal solver runs instead (`--no-goal-room` forces that).

#### Result
| Level   | Goal room packing | Normal solver |
|---------|------------------:|--------------:|
| orig_1  | 0.08s             | 0.05s         |
| orig_2  | 0.22s             | 0.22s         |
| orig_3  | **0.48s**         | 5.5s          |
| orig_17 | **0.97s**         | 3.2s          |
| orig_4  | main phase not solved in 6.5 min | out of memory after 4 min |

The room phase is never the problem. `orig_4` (20 boxes) is still out of reach: its main phase is simply hard.

## Phase 10 - PI-Corral pruning (Claude)

Based on the [Solver page of the Sokoban wiki](http://sokobano.de/wiki/index.php?title=Solver#PI-Corrals).

### Definitions
* **Corral**: an area the player can't reach, enclosed by boxes (and walls). The corral's boxes are the boxes next to the
  area (on its barrier, or inside it).
* **I-corral**: every push of a corral box that can be made from *outside* the corral goes *into* the corral. For this
  check all other boxes are treated as absent: they could be pushed away later, so a push they currently block still counts.
* **PI-corral**: an I-corral where the player can perform *all* legal inward pushes right now.

### The pruning rule
If a PI-corral still needs work (one of its boxes isn't on a goal, or there's an empty goal inside it), one of its boxes
has to be pushed inwards sooner or later. Such a push can't change anything outside the corral: the player's access to
the rest of the board doesn't shrink, so every push sequence outside is still possible afterwards. So we might as well
do it now: **only the pushes of the corral's boxes are generated**. It preserves solvability (and push optimality).

A nice side effect: if a PI-corral needs work but there is no legal inward push at all, it can never be solved - a
*corral deadlock*, and the state gets no children.

### Implementation (`PICorral.cs`)
After the forward search generated the moves of a state (the reachable map is valid at that point):
1. Find the corrals: connected components of the free cells the player can't reach.
2. For each corral, check the pushes of its boxes in all 4 directions, skipping pushes from inside the corral (not a first
   push), pushes with a wall or another corral box in the way, and pushes onto dead cells (illegal):
   * an outward push (target outside the corral) means it's not an I-corral,
   * an inward push whose player cell isn't reachable now (an outside box is in the way) means it's not a PI-corral,
   * if the target or the player cell is in *another* corral, the two are merged (multi-room corral) and checked again.
3. Of all PI-corrals that need work, take the one with the fewest boxes, and keep only the moves of its boxes.

Treating a push as legal when it isn't (e.g. it would create a freeze deadlock) only makes the check stricter, so the
simple dead cell test is enough for safety. The backward search (pulls) doesn't use it: there's no direct equivalent.

### Result
| Level   | Forward states with / without | Time with / without |
|---------|------------------------------:|--------------------:|
| orig_43 | **2.6M** / 54-62M             | **3.1-3.4s** / 52-60s |
| orig_17 | **0.93M** / 3.3M              | **1.7s** / 3.5s     |
| orig_3  | **4.5M** / 7.2M               | 5.1s / 5.6s         |
| small03 | 5.5K / 8.3K                   | ~same               |

`orig_43` - the level used for all the performance measurements so far - is now solved in ~3 seconds instead of a minute.
`orig_4` is still out of reach (out of memory after 3.5 minutes, 260M states).

### Other ideas from the wiki page
* **Lower bound**: minimum perfect matching (Hungarian method, O(N^3)) instead of the greedy matching; it also detects
  "bipartite deadlocks" (no perfect matching exists). Linear conflicts (+2 when two boxes block each other on the way to
  their goals). Frozen boxes on goals can be treated as walls, the distances have to be recomputed then.
* **Deadlocks**: closed diagonal deadlocks, bipartite deadlocks, deadlocks due to frozen boxes (a box frozen on a goal cuts
  off another box from all goals), precomputed deadlock patterns.
* **Temporary auxiliary pushes**, **parking**, **limited search**: not used here.


## Phase 11 - Minimum matching lower bound (Claude)

The heuristic matched boxes to goals greedily: sort all (box, goal) pairs by distance, take the shortest pair whose box
and goal are both still free. The wiki's recommendation is a **minimum-cost perfect matching** (Hungarian method, O(n^3)):
it finds the assignment of boxes to goals with the smallest total cost, which is a much better (and admissible) lower
bound. The costs are the same as before: push distance + the number of boxes on the box's path to the goal (path masks,
Phase 8). Only the boxes not on a target and the free targets take part, so the matrix is usually small.

Two more things come for free:
* **Bipartite deadlocks**: if there is no perfect matching with finite costs (every box may reach some goal, but not all
  of them at the same time), the state is a deadlock and is pruned.
* For the backward search (pulls) the targets are the *initial box positions* - the greedy version checked the goal
  positions for "target already has a box", which is only right for the forward search.

| Level   | Visited states, greedy | Hungarian | Time, greedy | Hungarian |
|---------|-----------------------:|----------:|-------------:|----------:|
| orig_3  | 10.5M                  | **0.5-1.1M** | 4.9-5.2s  | **0.39-0.46s** |
| orig_17 | 2.0M                   | 1.2-1.5M  | 1.5s         | 0.94s     |
| small03 | 12K                    | **2K**    | 0.05s        | 0.03s     |
| orig_1  | 8-14K                  | 3K        | 0.05s        | 0.04s     |
| orig_43 | 6.6M                   | 8.3M      | 3.2s         | 3.2-3.4s  |

The solutions also got shorter on some levels (small03: 114-116 pushes instead of 134-136).

With goal room packing + PI-corral pruning + the minimum matching, **`orig_4` is solved for the first time**: 2:13 (the room
phase takes 2s, the main phase with 20 boxes the rest), 387 pushes. Every other test level is solved in at most 3.4s.

`SOKO_HEURISTIC=greedy` selects the old greedy matching.

### Heuristic weight
The priority is `2 * h + g` (Phase 6). With the new heuristic the best weight depends on the level:

| Level   | weight 1 | weight 2 | weight 3 | weight 4 |
|---------|---------:|---------:|---------:|---------:|
| orig_43 | **1.0-1.4s** | 2.9-3.6s | 4.1-4.9s | 8.1s |
| orig_17 | 2.8s     | ~1s      | 0.77s    | **0.70s** |
| orig_3  | 2.7s     | 0.37s    | 0.12s    | **0.07s** |
| orig_2  | 11.8s    | 0.25s    | 0.12s    | **0.09s** |
| orig_4  |          | **2:13** | out of memory | |

There's no single best value, so it stays 2 (`Solver.HeuristicWeight`), which is the only one that solves `orig_4`.


## Phase 12 - Deadlock detection (Claude)

First, the cost of the existing checks: the freeze deadlock check (inside `ApplyMove`) is only ~4.6% of the solving time
on `orig_43`, so making it faster (e.g. with a lookup table) wouldn't gain much. The better lever is detecting *more*
deadlocks. Three of the wiki's deadlock types are covered now:
* **Corral deadlocks**: PI-corral pruning finds them as a side effect (a PI-corral that needs work but has no legal inward
  push), Phase 10.
* **Bipartite deadlocks**: the minimum matching finds them (no perfect matching with finite costs), Phase 11.
* **Deadlocks due to frozen boxes** (new): when a push freezes boxes on goals, the freeze check used to accept it. But
  those boxes are walls from now on, and they can cut off another box from all remaining goals. So in that case a reverse
  search from the free goals (with the frozen boxes as walls) finds the cells from which a box can still reach a goal,
  and any other box outside them means deadlock. The backward search does the same with pulls and the initial box
  positions. It only runs when a move freezes boxes on targets, so it costs nothing measurable - but it also fires rarely
  (`orig_43`: ~500 times, most levels: never).

Not done: closed diagonal deadlocks (mostly in checkerboard levels) and precomputed deadlock patterns.

### Where things stand
All test levels are solved and verified. `orig_43` takes ~3s (was ~1 minute before Phase 10), `orig_4` 1.5-2 minutes
(was never solved). `orig_13` (16 boxes, a goal area with several entrances, so no goal room packing) is not solved in
5 minutes.


## Phase 13 - Faster minimum matching: LAPJV (Claude)

After Phase 11 the heuristic was the biggest cost (28% of the time on `orig_43`, 46% on `orig_3`). A benchmark on real
states (random push and pull walks, every variant cross-checked against the Hungarian method on all samples) split it up:

| Level (boxes)   | Hungarian `int[,]` | flat array | build matrix only | warm start | **LAPJV** | greedy |
|-----------------|------:|------:|-----:|------:|---------:|------:|
| orig_43 (9)     | 2002  | 1929  | 383  | 1843  | **854**  | 1023  |
| orig_3 (11)     | 2795  | 2607  | 438  | 2544  | **1164** | 1302  |
| orig_13 (16)    | 6960  | 6156  | 931  | 6518  | **2461** | 4903  |
| orig_4 (20)     | 14636 | 13046 | 1340 | 13466 | **3511** | 3867  |

(ns per call)
* A flat `int[]` instead of `int[,]` (2D arrays are bounds-checked in both dimensions): ~10%.
* Building the cost matrix is only 15-25%, the matching itself is the expensive part.
* A fast path (if every box's cheapest goal is a different one, that's the optimum) is correct, but almost never applies:
  boxes tend to compete for the same goals.
* Warm start (row minima as potentials, pre-assign rows to their cheapest free column) doesn't help either, for the same reason.
* **Jonker-Volgenant (LAPJV)**: column reduction, reduction transfer and two passes of "augmenting row reduction" assign most
  rows cheaply, and only the remaining free rows need a shortest augmenting path. Same results on every sample,
  2.2-3.7x faster - the exact minimum matching is now as fast as the old greedy approximation.

In the solver: `orig_43` 2.8s instead of 3.2s, `orig_4` **1:03** instead of 1:23-2:13.


## Phase 14 - PI-corrals in the backward search? (Claude)

In the pull game there's no direct PI-corral: from outside, a barrier box can only be pulled *outwards*, which does change
the outside. But the backward search generates *predecessors*: a child S of the backward search is a state from which the
push S -> T leads to the parent T. If S has a PI-corral that needs work and the pushed box isn't one of its boxes, the
forward search would never use that edge, so the backward search doesn't need S either. That is valid: each direction stays
complete on its own (every solvable state keeps a solution path with the allowed edges), and the start state is in the
forward table from the beginning, so the two searches still meet.

It drops a lot of predecessors (orig_17: 1.2M), but it doesn't help, and on `orig_4` it's a disaster:

| Level   | with      | without   |
|---------|----------:|----------:|
| orig_43 | 2.8-3.2s  | 2.8-3.2s  |
| orig_3  | 0.45-0.51s| 0.24-0.60s|
| orig_4  | not solved in 400s (forward: 233M states) | **43s** |

The dropped predecessors are exactly the states with PI-corrals - and the forward search visits those all the time (it gets
there through other pushes). Every dropped state is a lost meeting point, so the frontiers meet much later. Pruning on one
side of a bidirectional search can be counterproductive. It's implemented (`PICorralPruner.Allows`) but switched off
(`Solver.PICorralPruningBackward`).


## Phase 15 - Smaller experiments (Claude)

* **Tie-breaking**: inside a priority bucket (FIFO), equally good states are expanded breadth-first. Preferring the lower `h`
  (key = `priority * 256 + h`) reduced the visited states on orig_3/orig_17 (orig_17: 0.75s instead of 1.05-1.19s), but
  orig_43 got slower (3.4-3.6s vs. 3.0-3.2s) and the small levels 3-4x slower (many more, sparsely used buckets). Not kept.
* **Heuristic weight 3 on orig_13**: still out of memory (like weight 2).
* **Incremental matching** (warm start from the parent's assignment for each child): doesn't pay with this architecture -
  the parent's matching isn't stored, and computing it once per expansion costs about as much as the warm starts save
  (~1.7 heuristic calls per expansion).
* **Tied-minimum fast path**: if the boxes' cheapest goals collide, try a perfect matching that uses only each box's
  minimum-cost goals (ties included, Kuhn's augmenting paths); it costs exactly the sum of the row minima, so it's optimal.
  Correct (verified against LAPJV), but it fires in only 0.1% (orig_43) to 12% (autosoko_15) of the heuristic calls: a
  collision is almost always two boxes with the same *unique* nearest goal, not a tie. LAPJV's cheap phases already resolve
  ties, ~15% of its calls on orig_43 need no shortest augmenting path (2.3 free rows on average in the rest). Not kept.
* **Dual bound instead of the shortest augmenting paths**: after LAPJV's cheap phases, `Σv + Σ_i min_j(c_ij - v_j)` is a
  valid lower bound for any `v` (weak duality), so the last phase could be skipped. Verified (never above the exact value,
  no missed deadlocks), but loose: 15 pushes below the optimum on average on orig_43 (13 on orig_3). The free rows are the
  boxes whose cheap goals are taken, and the bound charges them as if there were no conflict - resolving it is exactly what
  the augmenting paths compute. No linear conflicts either (no complete assignment). Deterministic expansions: orig_43 +31%,
  orig_3 +87%, orig_17 +60%, autosoko_15 +85%; orig_2 -17% and reddit01 -45% only because of the missing linear conflicts.
  Not kept.
* **PI-corral allocation**: the merged-corral list is reused (gen-0 GCs per orig_43 run: 35 -> 3).
* **Uneven thread split** (orig_13's backward search explores ~2x more states than the forward one): 9 forward + 3 backward threads ran out of memory after 3:06, 3 + 9 after 0:55. 6 + 6 stays.

A measurement note: Git Bash's `timeout` doesn't reliably kill the solver process on Windows - a timed-out run kept running
in the background (with 8GB) and disturbed the following measurements. Long runs are now started from PowerShell with
`WaitForExit(timeout)` + `Kill()`.


## Phase 16 - Deterministic mode (Claude)

The multi-threaded search is different on every run (`orig_43` visited anywhere from 70M to 250M states before Phase 10),
so comparing two versions of the search needed many runs. All of that nondeterminism comes from the threads: which
thread dequeues which state, whose `TryAdd` wins (and so which parent - and "last move" - is stored), a temporarily
stale `lowestPriority`, and when the two frontiers happen to meet. Everything else is already deterministic: the Zobrist
bitstrings use a fixed seed, the buckets are FIFO (since Phase 18: approximately LIFO, still only depending on the
order of pushes and pops), the PI-corral detection scans the cells in order.

`soko.exe level.sok --deterministic` uses `DeterministicSolver`, a subclass of `Solver`: one forward and one backward
solver object, alternating one expansion each, in a single task. With one thread the concurrent collections behave like
plain ones and `lowestPriority` is always exact, so the background thread that corrects it isn't started. The solver
prints the number of expansions and visited states, which are now an exact metric: one run per version is enough.
It also works for goal room packing (the main phase runs through the same solver).

The only changes to `Solver`: `Solve()` is split into `Setup()` (tables, queues, start/end states, solver objects) and a
virtual `Run()`; the thread counts and the `lowestPriority` detector are virtual properties; the solver thread classes are
`protected` and count their expansions.

| Level                     | expansions  | deterministic | normal (12 threads) |
|---------------------------|------------:|--------------:|--------------------:|
| orig_2                    | 37,605      | 0.43s         | 0.15s (goal room)   |
| orig_3 (no goal room)     | 102,932     | 0.75s         | 0.4s                |
| orig_17 (no goal room)    | 1,131,382   | 3.8s          | ~1s                 |
| orig_17 (goal room)       | 201,196     | 0.81s         | 0.5s                |
| orig_43                   | 6,102,179   | 45-50s        | ~3s                 |

Two runs of each level gave exactly the same expansions, visited states and solution. A deterministic run is still just
*one* sample of the search order (a change can win or lose by luck, e.g. an early tie), so for a decision look at several
levels, not just one.


## Phase 17 - Linear conflicts (Claude)

From the wiki: two boxes that are **neighbours along an axis** can't be pushed along that axis at all - towards each other
is blocked, and pushing one away needs the player to stand on the other box. So both can only be pushed perpendicularly.
If neither of them has a perpendicular push that brings it 1 push closer to its assigned goal (the goal from the minimum
matching), one of them has to step aside and come back later: at least 2 extra pushes, so the heuristic gets **+2** for
the pair. Each box is counted in at most one pair (three boxes in a row still cost only +2, see the wiki's pitfalls).
Forward search only: in the pull game, two neighbouring boxes can still be pulled apart along the axis.

It may overlap with the "boxes on the path" penalty (Phase 8) - the solver doesn't need an admissible heuristic, the
measurement decides. Measured with the deterministic mode (Phase 16), one run per level:

| Level                  | expansions without | with           |
|------------------------|-------------------:|---------------:|
| orig_43                | 6,102,179          | **4,681,641** (-23%) |
| orig_2 (no goal room)  | 37,605             | **26,461** (-30%) |
| autosoko_15            | 797                | **586** (-26%) |
| reddit01               | 1,897              | 3,478 (+83%)   |
| 13 other levels        | | within 2% / unchanged |

In the normal multi-threaded mode `orig_43` takes **1.4-2.0s** instead of 2.9-3.5s, and `orig_4` was solved in 1:23 (the
run without linear conflicts ran out of memory this time - its run time varies a lot). On by default,
`SOKO_NO_LINEAR_CONFLICTS` turns it off.


## Phase 18 - Approximately LIFO buckets (Claude)

### Where it started: the tree walk
The queue only stores a state's hash, and `MoveStateInto` walks the search tree from the current state to the next one
(up to the common ancestor, then down). On `orig_43` that's 22.6 steps per expansion and 17% of the time - every step is
a dependent hash table lookup, a cache miss on big tables. The idea was better locality: inside a priority bucket the
oldest state comes out first (FIFO), usually from a far away branch. LIFO would pop the newest one, often a sibling or
child of the state just expanded.

Measured in deterministic mode (Phase 16), the walk did *not* get shorter (`orig_43`: 11.1 vs. 11.2 steps per expansion)
- the newest entry at the lowest priority is usually not near the current state either. But the search itself changed a
lot: among equally good states LIFO continues the line the search is on (depth-first among ties) instead of going back
to an old one.

| Level       | FIFO      | LIFO      |
|-------------|----------:|----------:|
| orig_43     | 4,681,641 | 1,432,953 (-69%) |
| orig_3      | 35,309    | 16,752 (-53%) |
| reddit01    | 3,478     | 1,868 (-46%) |
| orig_2      | 19,075    | 15,337 (-20%) |
| orig_17     | 200,968   | 214,884 (+7%) |
| autosoko_15 | 586       | 666 (+14%) |
| 14 small levels | | within a few % |

(deterministic expansions; orig_2 and orig_3 with goal room packing, unlike the `--no-goal-room` rows in Phases 16-17)

### A concurrent LIFO
The FIFO bucket (`ConcurrentExpandingQueue`) is lock-free and keeps pushers and poppers apart: enqueuers work at the tail
(reserve a slot with a CAS, write it, commit in order), dequeuers at the head (read the item, then claim it with a CAS).
A slot is only reused after a full round of the ring. A stack has neither property: pushes and pops use the same end,
and a slot is reused immediately (a pop has claimed slot k but not read it yet, a push claims k again and overwrites it;
reading before claiming has the ABA problem instead). What was tried:
* a `lock` around a plain array stack: correct and no measurable contention, but not lock-free like the other collections.
* lock-free, with a state per slot (EMPTY - WRITING - FULL - READING, CAS on the state): correct (stress tested), but
  +4 bytes per item (+33% for the forward queue's 12-byte items) - and memory is what limits the hard levels.
* one 64-bit word with top + number of active pushes + number of active pops: no extra memory, but pushes and pops can
  never run at the same time, and a steady stream of one kind can starve the other.
* the state hidden in the item's `distance` field: no extra memory and pushes/pops run concurrently, but every push
  followed by a pop still meets on the same slot - inherent to a stack.

### The hybrid bucket
The solution (designed in discussion with the author): a long LIFO with a little FIFO at the end. Pushes and pops only use a
small FIFO ring of K = 32 items, exactly like `ConcurrentExpandingQueue` (so pushers and poppers keep working at
different ends). When the ring is full, its oldest half moves to the stack; when it's empty, the newest half batch of the
stack moves back. The stack and the ring share one array, the ring is simply the K slots after the stack:

    buffer: [ stack: 0 .. top ) [ ring: top .. top+K ) [ free ... ]

* **spill** (ring full): rotate the ring in place into push order, then `top += K/2`. The oldest 16 items are now the top
  of the stack, the newest 16 the start of the new ring. The array doubles if the new ring wouldn't fit.
* **refill** (ring empty): reverse the top `m = min(16, top)` stack items in place (the newest first), `top -= m`.
* both under the exclusive (write) lock, like a resize - once per 16 net pushes or pops of a bucket, at most 32 items
  moved in place. No extra memory per item, the fast path is the FIFO's CAS code unchanged.

Items come out newest first, in batches of 16 ("LIFO in batches"), FIFO within the ring. The rotate/reverse matters: the
first version took the physical halves (no copying at all), and `orig_43` needed 2.7M expansions instead of 635K. The
details (sequence numbers, the order of the writes that keeps the lock-free `ReservedCount` hint from reading 0 for a
non-empty bucket) are in the comment of `Collections/ConcurrentHybridBucket.cs`.

The ring size, deterministic expansions:

| Level       | FIFO      | LIFO      | K=16      | **K=32**  | K=64      | K=256     |
|-------------|----------:|----------:|----------:|----------:|----------:|----------:|
| orig_43     | 4,681,641 | 1,432,953 | 635,013   | **635,291** | 637,467 | 5,017,791 |
| orig_3      | 35,309    | 16,752    | 30,158    | 30,524    | 31,522    | 35,444    |
| orig_17     | 200,968   | 214,884   | 216,604   | 210,216   | 214,408   | 215,268   |
| orig_2      | 19,075    | 15,337    | 10,294    | 10,264    | 10,450    | 10,428    |
| reddit01    | 3,478     | 1,868     | 1,918     | 1,916     | 1,926     | 3,478     |
| autosoko_15 | 586       | 666       | 1,146     | 1,150     | 586       | 586       |

K=16..64 are nearly the same, K=256 behaves like FIFO (small buckets never fill the ring). In the normal mode
(12 threads, 5 runs, median and range):

| Level   | FIFO              | hybrid K=32           |
|---------|-------------------|-----------------------|
| orig_43 | 1.99s (1.87-2.35) | **0.78s** (0.72-1.60) |
| orig_3  | 0.24s (0.17-0.28) | 0.16s (0.13-0.21)     |
| orig_17 | 0.48s (0.43-0.58) | 0.44s (0.36-0.54)     |
| orig_2  | 0.16s (0.15-0.18) | 0.15s (0.15-0.20)     |
| orig_4  | >4:00, 1:39, >4:00 | **1:42, 0:27, 1:04** |

Tested with a stress test (12 threads on one bucket, K = 2..64, mixed bursts of pushes and pops: every item exactly
once, `ReservedCount` always in range), single-threaded random sequences (exact count after every operation) and a
LIFO check (push N, pop N: every item within K of its perfect LIFO position). Deterministic mode gives exactly the same
expansions as a single-threaded simulation of the same order.

The hybrid bucket is the default; `SOKO_FIFO_BUCKETS=1` switches back to the FIFO buckets, `SOKO_HYBRID=K` sets the ring
size (a power of two). The first output line shows which one is used (`buckets: hybrid K=32`).


## Phase 19 - The state in the queue, no parent in the visited table (Claude)

Memory is what stops the hard levels (orig_13, sometimes orig_4). Where it went (the orig_13 run from Phase 18,
stopped at 9 minutes with 9.5 GB): the visited tables hold every generated state, a slot was the key (8 bytes) + the
parent's hash (8) + the move (2) = **18 bytes**, at 45-90% load; the queues hold 12/16-byte entries (the hash +
distance) for about 40-60% of the states. The parent's hash was only needed for walking the search tree
(`MoveStateInto`, 17% of the time on orig_43): the queue only had the hash of the next state, so the thread's state had
to be moved there through the common ancestor.

The change: the queue entry holds the **packed state** itself (no hash), and the visited table only the **move** that
led to the state.
* **Dequeue**: unpack the boxes and the player position into the thread's working state (`State.Load`), compute the hash
  (one flood fill), and look up the last move in the visited table (tunnels and the same-box rule need it). No walk.
* **The held child** (Phase 8): the working state is still its parent, so its move is simply applied again.
* **The solution**: the thread that finds the meeting state packs it too. From there the parents are recomputed: look up
  the move, undo it, hash the state - one fill per solution step instead of a stored 8-byte parent per visited state.
* A visited slot is now **10 bytes** instead of 18 (`CompactHashTable<Move>`).

### Packing a state: the combinatorial number system
The cells a box can ever be on (not dead in at least one of the two searches) get indexes 0..D-1. With the box indexes
sorted, b1 < b2 < ... < bn, the **rank** C(b1, 1) + C(b2, 2) + ... + C(bn, n) numbers every set of n boxes on D cells from
0 to C(D, n) - 1 without gaps, so it needs only log2 C(D, n) bits, much less than a bitmask:

| Level   | boxes | bitmask + player | rank + player | queue entry |
|---------|------:|-----------------:|--------------:|------------:|
| orig_43 | 9     | 95 bits          | 45 bits       | 12 bytes    |
| orig_13 | 16    | 125 bits         | 71 bits       | 16 bytes    |
| orig_4  | 20    | 119 bits         | 80 bits       | 16 bytes    |

Packing is n table lookups and additions (`UInt128`: orig_4's rank needs 73 bits). Unpacking is greedy from the highest
box down: box k is on the largest x with C(x, k) <= rank, then rank -= C(x, k); x only decreases, so it's one pass over
the cells. The player is a separate field (its index among the cells the player can reach). See `StateCodec.cs`.

### Queue entries of different sizes: a generic solver
The entry size depends on the level, so the solver is generic in the entry type: `Solver<TEntry>`, with a few size
classes (`Entry12`, `Entry16`, `Entry20`, `Entry24`, `Entry32`: `[InlineArray(N)]` structs of N uints). `Solver.Create`
picks the smallest one that fits. The JIT compiles separate code for each struct type, so this costs nothing at run time;
the collections are unchanged (they were already generic). The non-generic base class `Solver` keeps the settings and
what `Program` needs (statistics, the solution). Word 0 of an entry is `distance << 1 | 1` (the 1 marks a valid entry,
an empty dequeue returns all zeros), the packed state follows.

The backward queue entries don't need the index of their end state any more (the walk had to start from the right end
state's tree): any `State` object can load any state, so each backward thread has a single working state.

### Verification
A state loaded from the queue has its boxes sorted by cell, while the walk left them in an order that depended on the
path. The box order decides the order of the generated moves, so the search is slightly different (deterministic
expansions: orig_43 637K instead of 635K, orig_3 18.1K instead of 30.5K, orig_2 15.5K instead of 10.3K). For an exact
check, the old version was changed to sort its boxes after every walk from the queue: on all 20 levels, the new version
gives exactly the same expansions, visited states and solutions in deterministic mode. The codec was also checked with
~14,000 round trips (pack, unpack, compare boxes, player and hash) on random push/pull sequences of orig_4, orig_13,
orig_43 and demo0.

With exactly the same search (deterministic mode, vs. the sorted old version): orig_43 **2.49s instead of 2.91s**,
orig_17 **0.64s instead of 0.95s** - the walk's chain of hash lookups is gone.

Memory, 12 threads, until the 12 GB guard: `orig_13` now gets to **430M visited states** (147.6M + 282.9M, after 3:40)
instead of 316M (99.6M + 216.0M, after 2:25) - about 29 instead of 39 bytes per visited state (-27%, queues included).
Still not enough for orig_13. `orig_4` was solved in all 3 runs (1:33, 2:26, 0:27; the slowest peaked at 9.2 GB with
300M states).

### Limits and a fix found with the new test levels
The end states of the backward search used to include every empty area around the goals, also pockets sealed off by
walls that the player can never reach from the start (harmless before, just a few useless states). The codec only
encodes player cells reachable from the start, so these areas are now skipped.

The rank must fit in 128 bits (`UInt128`): 19 of the new test levels (`levels/<pack>/`) need 133-389 bits (34-162
boxes on 149-405 box cells, mostly Sasquatch II/III) and are rejected with "Level too big for the state encoding".

## Phase 20 - Quotient hash table: 8 bytes per visited state (Claude)
The visited tables stored a 64-bit key and a 16-bit move per slot: 10 bytes. `QuotientHashTable` stores both
in a single `ulong`, without losing any key bits. The idea (from the author): a key can
only be in a few slots, all of them computed from the key's bits, so the slot index itself tells us some of those bits.

With a table of 2^s slots, b1 = key bits [0, s), b2 = bits [s, 2s). A key is tried in 4 windows of 8 slots, starting at
b1, b2, b1 ^ b2 and (b1 + b2) mod 2^s, and goes into the first empty slot. The slot holds:

| Bits  | Content                                                                                              |
|-------|------------------------------------------------------------------------------------------------------|
| 0-15  | the move                                                                                             |
| 16-17 | the phase (which window)                                                                             |
| 18-20 | the offset in the window (slot = home + offset)                                                      |
| 21-62 | the key bits the home index doesn't give: phase 0 stores key >> s, the others b1 and bits [2s, 64)   |
| 63    | a mark for the memory wipe (Phase 21), not part of the entry                                         |

That's 64 - s stored key bits, they fit if s >= 22 (minimum table: 4M slots). Given the slot index, the home is
index - offset, and b2 can be computed from the home and b1 in every phase (b2 = home, home ^ b1, home - b1). So the
full key can be rebuilt, the comparison is exact: no extra false matches. A lookup computes, for each slot of the key's
windows, the entry the key would have there (without the move), and compares it with the slot.

A slot of 0 means empty. An entry can only be 0 in phase 0 with offset 0, move 0 and key >> s == 0, so
`State.GetZHash` now guarantees that the upper 32 bits of a hash are never all 0 (instead of avoiding 0 and 1).

Slots never become empty again and every key tries the same slots in the same order, so the first empty slot on the way
means the key is absent. An insert is a single CAS of the whole entry, no more LOCKED state and key-then-value publishing.

**Overflow stash.** Without an unbounded probe, an insert fails when all 32 slots of a key are taken. Simulated with
random keys up to load 0.9: 1.6% of the inserts with 3 windows, 0.7% with 4, 0.34% with 5 (each window halves it, so we
stopped at 4). Measured on the real table: **0.61%** at load 0.9. Those keys go into a stash: a `CompactHashTable<ushort>`
(full key + move, 10 bytes per slot), part of the same `Table` object so readers always see a matching pair. It's only
checked when all 32 slots are full. It starts with 1/64 of the main table's slots, and when it holds 75% of that, the
main table resizes (same as reaching the load factor; the stash could also grow by itself, that's just a safety net).
A resize moves the stash entries into the new, half empty main table, so the stash starts over (nearly) empty. Inserts
into the stash happen under the main table's read lock, a main resize takes the write lock (the cooperative resize of
Phase 8 is unchanged, the stash is one more chunk to copy). The stash resizes under `CompactHashTable`'s own global lock:
with a shared one, a thread copying into the new stash during a main resize could wait for the lock that the main
resizer holds while it waits for that thread.

**Verification.** A stress test (in the scratchpad, like the bucket test) checks:
* single thread, 20M random keys + 40K "crowded" keys (same low 42 bits, so they all compete for the same windows and
  force the stash and a stash-triggered resize) + edge keys (windows wrapping around the end of the table, b1 == b2,
  b1 + b2 overflowing): every key is found with its value after all the resizes, none of 20M absent keys is found;
* 12 threads, each inserting *every* key (6M or 300K, incl. crowded ones) in its own order while 3 readers check the
  keys that are already in: every key is added exactly once, readers never miss a key or get a wrong move. 6 rounds OK.

(The crowded keys are slow in the stash: they share their low bits, so in `CompactHashTable` they end up in one long
linear chain. Zobrist hashes don't do that.)

Deterministic mode: all 20 levels and 5 bigger ones from the new packs (sasquatch3_21, microban4_96, boxxle1_40,
original_51, sokhard_160: 1.8M-8.6M expansions) give exactly the same expansions, visited states and solutions as
before, at the same speed.

**Memory.** The visited tables are exactly 20% smaller (8 instead of 10 bytes per slot; the stash adds at most 1/64 of
the slots at 10 bytes). On orig_13 (2x4 threads) the tables and stashes behaved as expected: the stash held ~0.1-0.6% of
the keys before each resize, resizes happened at load 0.9, at the end 2^28 + 2^29 slots = 6.4 GB instead of 8.1 GB.
The number of visited states at the 12 GB guard is not a good measure of this: the guard looks at the process working
set, which the OS trims and which includes the old tables and queue arrays until a GC frees them. The same old build gave
432M (2x6 threads) and 674M (2x4 threads), three runs of the new one 668M, 276M and 490M.

## Phase 21 - Partial expansion (experiment, off) (Claude)
Idea (Partial Expansion A*, Yoshizumi, Miura and Ishida 2000): most stored states are children that are never
expanded (at the 12 GB limit, the queues hold ~2/3 of the visited states). A state popped at priority P only stores its
children with priority <= P; the parent goes back into the queue at the lowest priority of the rest, and generates its
children again when it's popped from there. Switches: `SOKO_PEA=k` (also store children up to P + k right away),
`SOKO_PEA_CLAIM=1` (the deferred children go into the visited table right away, only their queue entries are deferred;
the parent recognizes its own deferred children by the stored move). The queue entry got a "put back" flag
(word 0 = `distance << 2 | requeued << 1 | 1`), `Dequeue` returns the priority it came from.

Deterministic mode, k = 0 (visited = both sides, queue = what's left at the solution):

| Level        | Baseline visited / queue / heuristic / time | Partial expansion            | + claim                      |
|--------------|---------------------------------------------|------------------------------|------------------------------|
| orig_43      | 0.90M / 0.26M / 0.9M / 2.6 s                | 4.70M / 1.83M / 24.0M / 51.6 s | 5.95M / 1.17M / 14.1M / 27.3 s |
| orig_17      | 266K / 53K / 266K / 0.72 s                  | 187K / 39K / 615K / 1.07 s   | 245K / 37K / 527K / 0.98 s   |
| orig_2       | 35.7K / 20.2K / 35.7K / 0.29 s              | 25.1K / 11.5K / 131K / 0.43 s | 36.1K / 7.6K / 79K / 0.37 s |
| sokhard_92   | 4.86M / 0.41M / 4.9M / 12.9 s               | 4.32M / 0.48M / 16.0M / 29.9 s | 4.91M / 0.31M / 13.9M / 26.4 s |
| original_12  | 12.37M / 8.91M / 12.4M / 32.0 s             | **0.37M / 0.28M** / 4.2M / 7.5 s | 1.90M / 0.33M / 3.5M / 7.0 s |
| grigr2001_15 | 8.29M / 1.72M / 8.3M / 18.6 s               | 6.58M / 1.84M / 23.6M / 38.5 s | 6.40M / 1.21M / 14.8M / 25.7 s |
| sasquatch_19 | 2.88M / 0.55M / 2.9M / 5.3 s                | 2.33M / 0.40M / 7.0M / 11.1 s | **1.91M / 0.28M** / 4.3M / 6.6 s |

Usually 10-35% fewer stored states for 1.5-3x the heuristic calls (1.3-2.3x the time), and huge swings both ways
(original_12 30x smaller, orig_43 5x bigger): changing which states are expanded when changes where the two searches
meet, and with the LIFO buckets that's close to chaotic. With FIFO buckets orig_43 gets 58% smaller. Off by default.

## Phase 22 - Memory wipe: continue instead of running out of memory (Claude)
When memory gets tight, the solver doesn't stop any more: it forgets about half of its work and continues. (Idea and
design: the author.) `MemoryWipe.cs`, on by default.

All solver threads pause (each puts its held child back into the queue), then:
1. **Drop**: each queue keeps its best buckets (the lowest priorities, `SOKO_WIPE_KEEP` = 0.5 of its states); the other
   buckets are dropped whole, so their buffers are released (`IBucket.Clear`).
2. **Mark**: from every kept queue state, the path back to its root is marked in the visited table (look up the move,
   mark, undo the move - the same walk as rebuilding a solution), until a state that is already marked. These states
   are needed to rebuild a solution. The mark is bit 63 of the quotient table's slot (that's why the minimum table is
   2^22 slots now), the stash keeps its marks in a small set.
3. **Wipe**, in place, without a second table (there's no memory for one):
   * sweep: unmarked slots become empty, marked ones lose their mark;
   * repair: the empty slots break the rule "the first empty slot on the way means the key is absent". So, in passes:
     if a key has an empty slot before its own slot in its probe sequence, it moves there (re-encoded for its new
     window/offset). Every move puts a key strictly earlier in its own sequence, so this ends; when a pass moves
     nothing, lookups work again. Usually 2-4 passes;
   * stash: a new stash, the marked keys of the old one are inserted again (most of them fit in the main table now).
4. The solver continues. The tables keep their size, but have room again: no resize.

The paused solver threads do steps 2-3 together with the thread that started the wipe (a small stop-the-world job
runner: chunks of queue entries / table slots, claimed with `Interlocked.Increment`). While a wipe runs, the status line
shows it: `WIPE #3: mark 45%, 6.2s`. After it, one line: `Memory wipe #11 (working set 8.0 GB): queues -31% (fwd -47%,
bck -25%), visited -22% (fwd -32%, bck -17%), working set 8.0 GB -> 5.7 GB, 11.1 s (mark 9.1, wipe 1.7, GC 0.3)`.

What's lost: the dropped queue states (and whatever is only reachable through them), and the duplicate detection for the
wiped states (if they're reached again, they're expanded again).

**When.** A watcher checks every 20 ms:
* a visited table wants to double (load 0.9) and the new array wouldn't fit in the budget (the old and the new array are
  both in memory during the copy): the tables ask before every resize (`QuotientHashTable.CanGrow`). If the answer is
  no, the table doesn't grow (it runs fuller for a moment, the stash takes the overflow) and the watcher wipes at once.
  A first version only watched the load from outside: a resize started just before the pause, and the working set went
  over 12 GB during the wipe. Without the wipe, the same doubling (2^29 -> 2^30 slots, +8.6 GB on a 16 GB machine)
  made the solver swap for minutes ("stuck");
* the working set reaches the budget (at least 1M new states after the last wipe, so the GC can return the memory).

Continuing is always better than stopping, so there is no limit on the number of wipes, and the hard 12 GB guard in
Program only applies when the wipe is off. Switches: `SOKO_MEM_GB` (budget, default 11), `SOKO_WIPE_KEEP` (default
0.5), `SOKO_NO_WIPE=1` (off, as before), `SOKO_WIPE_AT=x` (testing: wipe every time there are x million visited states).

**Measurements.**
* How much a wipe frees (orig_13, the better half of each queue kept, at 100M and 250M visited states): the kept
  frontier plus its ancestors is ~51% of the visited states on both sides (the ancestors add only 17-23%), so a wipe
  frees ~49% of the visited states and half of the queue entries. Marking took 2-14 s with 10 threads.
* Correctness: no kept state ever lacked a path to its root. Deterministic mode with 1-2 forced wipes near the natural
  size: orig_43 637,173 / 729,493 expansions instead of 637,133, orig_17 214K / 216K instead of 213K, solutions OK.
  Wiping much too often (every 0.3M states on orig_43, which needs 0.9M) never finishes: the search keeps forgetting.
* orig_13 (2x4 threads, 11 GB): 15 minutes with 10 wipes, not solved; later wipes keep 60-70% of the visited states, so
  they come more often (every ~45 s, ~15-20 s each).
* **orig_15: solved** (136 pushes, 586 moves) in 8:36 after 11 wipes, with the wipes at an 8 GB working set.

**No solution.** A side whose queue is empty while none of its threads is expanding or holding a state has nothing
left to search: the solver stops with "No solution found". (Not "there is none": a wipe may have dropped states, and in
theory a hash collision can hide a state.) Each side counts its busy threads: a thread counts itself before it dequeues,
and the check reads the busy count before the queue count, so a thread that just took the last state can't be missed.

Status line: the visited tables' fill (`Visited: 57.4M| 120.6M,  43%| 45% full`) replaced the "Slots/stash" field;
a table doubles at 90%.

## Phase 23 - Deadlock patterns from corral deadlocks (Claude)
The idea (the author's): store the box positions that make a corral deadlock, and check new states against them,
instead of finding the same deadlock again and again.

**Measured first** (deterministic, profiling build; new: the PI-corral time is its own section, freeze check counters):

| | original_12 | original_9 | orig_43 |
|---|---:|---:|---:|
| PI-corral pruning, share of the thread time | 5.1% | 7.6% | 9.9% |
| corral deadlocks found / expansion | 1.2% | 2.0% | 1.4% |
| freeze checks / expansion | 4.7 | 1.3 | 2.1 |
| freeze recursion steps / check | 3.6 | 1.8 | 2.0 |

The freeze check is cheap (it starts at the moved box and stops after a few steps), so storing its patterns isn't worth
it. The PI-corral pruning isn't expensive either, so computing the corrals incrementally wouldn't gain much (and an
expanded state comes from the queue, not from its parent, so there is usually nothing to update). But the corral
deadlocks are found again and again: a deterministic run finds the same 3-4 deadlocks 40-70 thousand times (orig_12,
orig_9), original_11 1.4M times (64 distinct). Each time, a dead state was generated, hashed, evaluated by the
heuristic, stored in the visited table, queued, and expanded, only to find out it has no children.

**Before that, three smaller changes:**
* PI-corral refactor: the corral areas come from `PlayerReachable.CalculateRooms` (now numbering the rooms in a copy of
  the reachable table, so the table stays valid), the sets are `MarkedList`s (list + lookup, O(1) reset), no
  try/finally. Identical search, 2-5% faster.
* The freeze check's dead-cell rule (from the wiki): a box is also blocked along an axis if both sides are dead cells;
  a pull that would put the box on a (pull) dead cell is impossible. Rarely fires (a box with dead cells on both sides
  is usually on a dead cell itself): 23 of 25 levels identical, original_72 -1.3%.
* A bug in `MarkedList.UnmarkPos`: removing the last item left it marked. The freeze check unmarks a box it found
  pushable; the "ghost" then counted as blocked, which could make a neighbour look frozen (a false deadlock). 22 of 25
  levels identical, original_12 -0.3%.

**The pattern.** A set of box cells B and an area A (the corral: enclosed by B and walls). If every cell of B holds a box
and the player is outside A, the state is dead:
* no box of B can ever be pushed: a push from outside goes onto a wall, a box of B or a dead cell, and the player can't
  get into A while B stands (only walls and boxes of B are next to A);
* at least one box of B is off a goal (only such deadlocks are stored: if the only work left is an empty goal inside A,
  a box standing inside A in another state could fill it).

Other boxes don't matter, they could only block more - not even boxes inside A. So a pattern also matches states where
the corral isn't a PI-corral, or isn't the smallest one.

**Learning.** Every PI-corral that needs work is now checked, not only the one with the fewest boxes: if it has no legal
inward push, the state is dead. Then the pattern is **shrunk**: a box is removed while (1) the area stays enclosed
without it (none of its neighbours is outside: its cell joins the area), (2) the rest is still dead (every push from
outside goes onto a wall, a pattern box or a dead cell), and (3) a box off a goal is left. Without this, original_44 had
667 patterns, 659 of them the same one-box corral (the box at (8,5) sealing off the left half of the level), each with
1-3 other boxes that happened to stand inside the area and so counted as corral boxes. With shrinking: 9 patterns.

**Checking.** For every new forward child (after the freeze check, before the hash and the heuristic): the patterns
that contain the cell the box was pushed to. All their cells must hold a box (the box marks of the child's reachable
table, no bitmap to build), and the cell the box came from - where the player stands now - must be outside the area (a
bitmap per pattern). The backward search doesn't need them: every backward state can reach the goal.

**The store** (`DeadlockPatterns.cs`) is shared by the forward threads: per cell, an immutable array of the patterns
that contain it. Adding a pattern replaces the arrays of its cells (copy + CAS, retried if another thread was faster);
readers read the array once and never wait. A reader may see a new pattern on some cells and not yet on others: it only
misses a pruning, a pattern is valid whenever it's seen. The levels have 0-21 patterns, ~100 bytes each.
`SOKO_NO_PATTERNS=1` turns it off; the end of a run prints `Deadlock patterns: 21 learned, 15,457 children pruned`.

**Result** (deterministic, 25 levels, all solutions verified): fewer expansions on 10 levels (original_7 -19%,
original_2 -9%, original_80 -9%, original_5 -7%, the others -0.05% to -5%), identical on 15; original_44 +2.6%. Time
about the same (229.6 s -> 232.0 s in total: the check costs about what it saves on these small levels). The bigger effect is memory: many dead
states used to sit in the visited table and the queue without ever being expanded:

| Level | children pruned | forward visited | forward queue at the end |
|---|---:|---:|---:|
| original_51 | 3.6M | 6.24M -> 5.45M (-13%) | 3.82M -> 3.03M (-21%) |
| original_26 | 648K | 4.32M -> 4.16M (-4%) | 1.42M -> 1.31M (-8%) |
| original_44 | 3.2M | 34.5M -> 32.3M (-6%) | |

("children pruned" counts repeats too: a dead state generated again used to be rejected by the visited table.)

**Next:** corral deadlocks that a PI-corral check can't prove (I-corrals that aren't PI, corrals that can be entered but
not solved): a small search over the corral's boxes alone, as YASS does. Expensive, so its results would go into the
same pattern store.

## Test levels
`levels/<pack>/` holds 18 popular level collections (1463 levels, downloaded as text from sourcecode.se): Microban I-IV,
Sasquatch I-III, Grigr 2001, SokEvo, SokHard, the Cosmos sets, Yoshio Murase's, Original & Extra and Boxxle 1. One run
each (12 threads, 30 s limit): 1055 solved in < 0.5 s, 123 in 0.5-2 s, 61 in 2-10 s, 23 in 10-30 s, 182 timed out,
19 too big for the encoding. `sokhard` is the best source of mid-range levels (122 of 169 take 0.5-10 s).

## Benchmark
`tools/benchmark.ps1` runs a level collection one level at a time with a time limit per level. The default is the
standard benchmark: the 90 original (XSokoban) levels, 10 minutes each (statistics of other solvers:
[sokoban-solver-statistics](https://sokoban-solver-statistics.sourceforge.io/statistics/XSokoban/Charts.html)).
One tab-separated line per level goes to `benchmarks/` (status, solve time, pushes, moves, wipes, peak working set),
`-Resume` continues an interrupted run, `-Levels 1,2,3` runs only those, any other argument goes to the solver
(`--deterministic`).

First run: **44 of 90 solved** in 8.3 hours (28 under 10 s; the 46 timeouts took 7.7 h of it), no crashes, no wrong solutions; peaks 8-9.1 GB (the budget triggers a wipe, it's not a hard limit). For comparison:
Festival, Sokolution and Takaken solve 90, YASS 89, Rolling Stone 57. The multithreaded times are noisy (original_55:
0.5 s in one run, not solved in 120 s in the next), so changes that keep the search the same are compared in
deterministic mode, on the levels that finish in reasonable time there (`tools/fast_levels.txt`).
