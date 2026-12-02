// Metrix core: open-addressing hash table (linear probing), tile key -> pool slot.
// Engine-independent. Memory O(occupied tiles). Missing keys read as slot 0 (the
// all-zeros sentinel tile). Load factor kept <= 1/2; deletions leave
// tombstones, cleared on the next rehash. Reads are thread-safe while no
// writer is active (the solver only writes between parallel phases).

using System;
using System.Collections.Generic;

namespace Metrix.Core {
public sealed class TileHash {
  const long Empty = -1;
  const long Dead = -2;
  long[] keys;
  int[] vals;
  int mask;
  int shift;
  public int Count { get; private set; }
  int dead;

  public TileHash(int capacity = 64) { Alloc(capacity); }

  void Alloc(int capacity) {
    int cap = 16;
    while (cap < capacity) {
      cap <<= 1;
    }
    keys = new long[cap];
    for (int i = 0; i < cap; ++i) {
      keys[i] = Empty;
    }
    vals = new int[cap];
    mask = cap - 1;
    int bits = 0;
    while ((1 << bits) < cap) {
      ++bits;
    }
    shift = 64 - bits;
    Count = 0;
    dead = 0;
  }

  int Hash(long k) {
    unchecked {
      ulong x = (ulong)k * 0x9E3779B97F4A7C15UL; // Fibonacci hashing
      return (int)(x >> shift);
    }
  }

  public int Get(long key) {
    int pos = Hash(key);
    while (true) {
      long k = keys[pos];
      if (k == key) {
        return vals[pos];
      }
      if (k == Empty) {
        return 0;
      }
      pos = (pos + 1) & mask;
    }
  }

  /// Insert a key that is not already present.
  public void Put(long key, int val) {
    if (2 * (Count + dead + 1) > keys.Length) {
      Rehash(4 * (Count + 1));
    }
    int pos = Hash(key);
    while (true) {
      long k = keys[pos];
      if (k == Empty || k == Dead) {
        if (k == Dead) {
          --dead;
        }
        keys[pos] = key;
        vals[pos] = val;
        ++Count;
        return;
      }
      pos = (pos + 1) & mask;
    }
  }

  public void Remove(long key) {
    int pos = Hash(key);
    while (true) {
      long k = keys[pos];
      if (k == key) {
        keys[pos] = Dead;
        --Count;
        ++dead;
        return;
      }
      if (k == Empty) {
        return;
      }
      pos = (pos + 1) & mask;
    }
  }

  public void Items(List<long> outKeys, List<int> outVals) {
    outKeys.Clear();
    if (outVals != null) {
      outVals.Clear();
    }
    for (int i = 0; i < keys.Length; ++i) {
      if (keys[i] >= 0) {
        outKeys.Add(keys[i]);
        if (outVals != null) {
          outVals.Add(vals[i]);
        }
      }
    }
  }

  void Rehash(int capacity) {
    long[] k = keys;
    int[] v = vals;
    Alloc(Math.Max(capacity, 16));
    for (int i = 0; i < k.Length; ++i) {
      if (k[i] >= 0) {
        Put(k[i], v[i]);
      }
    }
  }

  public long Bytes { get { return (long)keys.Length * 12; } }
}
}
