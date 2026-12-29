using System.Collections.Generic;

namespace EnhancedMap
{
    // For tables keyed by two numbers packed into one long (chunk x and z, usually). A long's own hash is just one
    // half mixed with the other (x xor z), which gives neighboring chunks the same few values: thousands of
    // chunks end up in a few hundred slots, and every lookup walks a long chain. This spreads them evenly.
    public sealed class PairKeys : IEqualityComparer<long>
    {
        public static readonly PairKeys Even = new PairKeys();

        public bool Equals(long a, long b) => a == b;
        public int GetHashCode(long key) => (int)((ulong)key * 0x9E3779B97F4A7C15UL >> 32);
    }
}
