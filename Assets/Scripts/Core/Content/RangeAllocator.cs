using System;

namespace Sonoma.Core.Content
{
    // Ranges of one buffer, handed out and taken back in any order (M7d): a buddy allocator. Its pieces are
    // powers of two blocks long, each starting at a multiple of its length, so two freed halves always
    // join again and the buffer does not crumble over a long session. A range is found as one piece that
    // holds it, and what is over at the end goes straight back, so it costs only the last block's
    // rounding. All of the allocator's memory is made at the start.
    public sealed class RangeAllocator
    {
        public readonly int Block, Capacity;

        readonly int   _orders;        // sizes, from one block to the whole buffer
        readonly int[] _head;          // the first free range of each order, -1 for none
        readonly int[] _next, _prev;   // the free lists, by a range's first block
        readonly sbyte[] _free;        // the order of the free range starting at a block, or -1

        // In elements: what is out now, the last block's rounding included, and the most that ever was.
        public int Used { get; private set; }
        public int Peak { get; private set; }

        public RangeAllocator(int capacity, int block)
        {
            if (block < 1 || capacity < block || capacity % block != 0 || !IsPowerOfTwo(capacity / block))
                throw new ArgumentOutOfRangeException(nameof(capacity), "RangeAllocator: the capacity must be a power of two blocks.");
            Block    = block;
            Capacity = capacity;
            int blocks = capacity / block;
            while (1 << _orders < blocks) _orders++;
            _orders++;
            _head = new int[_orders];
            _next = new int[blocks];
            _prev = new int[blocks];
            _free = new sbyte[blocks];
            for (int i = 0; i < _orders; i++) _head[i] = -1;
            for (int i = 0; i < blocks; i++)  _free[i] = -1;
            Push(0, _orders - 1);
        }

        // The first element of a range that holds count, or -1 if there is none left.
        public int Allocate(int count)
        {
            if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
            int blocks = (count + Block - 1) / Block, want = OrderOf(blocks), order = want;
            while (order < _orders && _head[order] < 0) order++;
            if (order >= _orders) return -1;
            int at = _head[order];
            Remove(at, order);
            // Halve it down to size, giving back the upper half each time.
            while (order > want)
            {
                order--;
                Push(at + (1 << order), order);
            }
            // The end of the piece that the range does not need.
            Return(at + blocks, at + (1 << want));
            Used += Block * blocks;
            Peak  = Math.Max(Peak, Used);
            return at * Block;
        }

        // start and count as they were allocated.
        public void Free(int start, int count)
        {
            int blocks = (count + Block - 1) / Block, at = start / Block;
            if (count < 1 || start < 0 || start % Block != 0 || start + count > Capacity || at % (1 << OrderOf(blocks)) != 0 || _free[at] >= 0)
                throw new ArgumentException("RangeAllocator: not a range it gave out.");
            Return(at, at + blocks);
            Used -= Block * blocks;
        }

        // Blocks from..to, as the largest pieces that may start where each does.
        void Return(int from, int to)
        {
            while (from < to)
            {
                int order = 0;
                while (order < _orders - 1 && from % (2 << order) == 0 && from + (2 << order) <= to) order++;
                Join(from, order);
                from += 1 << order;
            }
        }

        // A piece back on its list, with its other half for as long as that is free too.
        void Join(int at, int order)
        {
            while (order < _orders - 1)
            {
                int buddy = at ^ (1 << order);
                if (_free[buddy] != order) break;
                Remove(buddy, order);
                at = Math.Min(at, buddy);
                order++;
            }
            Push(at, order);
        }

        static int OrderOf(int blocks)
        {
            int order = 0;
            while (1 << order < blocks) order++;
            return order;
        }

        void Push(int at, int order)
        {
            _free[at] = (sbyte)order;
            _prev[at] = -1;
            _next[at] = _head[order];
            if (_head[order] >= 0) _prev[_head[order]] = at;
            _head[order] = at;
        }

        void Remove(int at, int order)
        {
            if (_prev[at] >= 0) _next[_prev[at]] = _next[at]; else _head[order] = _next[at];
            if (_next[at] >= 0) _prev[_next[at]] = _prev[at];
            _free[at] = -1;
        }

        static bool IsPowerOfTwo(int n) => n > 0 && (n & (n - 1)) == 0;
    }
}
