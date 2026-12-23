using System;

namespace WarcryBot
{
    // What the search has worked out so far: a fixed-size table from a position (and how many steps
    // it was looked at) to its value. Kept for the whole match, so work done on an earlier turn, or
    // during the opponent's, still counts. A new entry replaces whatever was in its place.
    // Many threads use it at once without waiting for each other: each entry's check is mixed with
    // its value, so one that two threads wrote halves of doesn't match any position.
    public sealed class BotMemory
    {
        // A search that skips turns which can't matter may only learn that a value is at least or at most this
        public const int Exact = 0, AtLeast = 1, AtMost = 2;

        private readonly long[] checks;
        private readonly long[] values;
        private readonly int mask;

        public BotMemory(int sizeBits = 20)     // 16 MB
        {
            checks = new long[1 << sizeBits];
            values = new long[1 << sizeBits];
            mask = (1 << sizeBits) - 1;
        }

        // The position's value, if what's known about it settles the question between floor and ceiling
        public bool Find(long key, double floor, double ceiling, out double value)
        {
            int slot = (int)(key >> 32) & mask;
            long bits = values[slot];
            long match = checks[slot] ^ bits ^ (key & ~3L);
            value = BitConverter.Int64BitsToDouble(bits);
            if ((match & ~3L) != 0 || (bits == 0 && checks[slot] == 0)) { return false; }
            int bound = (int)(match & 3);
            return bound == Exact || (bound == AtLeast && value >= ceiling) || (bound == AtMost && value <= floor);
        }

        public void Store(long key, double value, int bound)
        {
            int slot = (int)(key >> 32) & mask;
            long bits = BitConverter.DoubleToInt64Bits(value);
            values[slot] = bits;
            checks[slot] = (key & ~3L | (long)bound) ^ bits;
        }
    }
}
