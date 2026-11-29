using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using PokerBot2.GameSpace;

// Why EvalHandRank under the JIT is behind OMPEval built with GCC (see PokerBot2/README.md, "EvalHandRank against
// OMPEval"). The same loop as bench mode's "EvalHandRank, from 7 cards", then the same loop with one more thing that
// GCC's code for OMPEval doesn't do taken out each time:
// - bounds checks: the 7 card reads and the 2 table reads
// - the table addresses, which the JIT reloads from their static fields for every hand
// - the loop's own bookkeeping: the slice of the 7 cards and the index arithmetic, where GCC walks a pointer
// Plus EvalHandRank's lookup through static readonly pointers, which the JIT compiles as constants, with the loop
// left as it is. Every variant returns the same ranks as EvalHandRank. Best of 7 passes after 2, like bench mode
public static unsafe class JitGapBench
{
    const ulong FLUSH_CHECK = 0x8888UL << 32;
    const int ROW_SHIFT = 11;

    public static void Run(string handsPath)
    {
        Game.BuildTables();
        byte[] hands = File.ReadAllBytes(handsPath);
        int numHands = hands.Length / 7;
        var results = new long[numHands];
        RuntimeHelpers.RunClassConstructor(typeof(Tables).TypeHandle);
        RuntimeHelpers.RunClassConstructor(typeof(PointerTables).TypeHandle);
        Console.WriteLine($"{numHands:N0} random 7-card hands, best of 7 passes, ns per hand (lower is better)\n");

        long reference = AsIs(hands, results);
        var variants = new (string name, Func<long> pass)[]
        {
            ("As in bench mode (Game.HandKeyMask + Game.EvalHandRank)", () => AsIs(hands, results)),
            ("- bounds checks (Unsafe.Add)", () => NoBoundsChecks(hands, results)),
            ("- reloading the table addresses (refs in locals)", () => TablesInLocals(hands, results)),
            ("- the loop's bookkeeping (pointers, x += 7)", () => PointersWalked(hands, results)),
            ("EvalHandRank on static readonly pointers, loop as is", () => StaticPointers(hands, results)),
        };
        foreach (var (name, pass) in variants)
        {
            pass();
            pass();
            double best = double.MaxValue;
            bool same = true;
            for (int r = 0; r < 7; r++)
            {
                var sw = Stopwatch.StartNew();
                same &= pass() == reference;
                best = Math.Min(best, sw.Elapsed.TotalNanoseconds / numHands);
            }
            Console.WriteLine($"{name,-62} {best,7:F2} ns  {(same ? "same ranks" : "DIFFERENT RANKS")}");
        }
    }

    // bench mode's PassRankFromCards
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    static long AsIs(byte[] hands, long[] results)
    {
        long sum = 0;
        var empty = Game.HandKeyMask(ReadOnlySpan<int>.Empty);
        for (int h = 0, i = 0; h < results.Length; h++, i += 7)
        {
            ReadOnlySpan<byte> x = hands.AsSpan(i, 7);
            var keyMask = empty + Game.HandKeyMask(x[0]) + Game.HandKeyMask(x[1]) + Game.HandKeyMask(x[2])
                + Game.HandKeyMask(x[3]) + Game.HandKeyMask(x[4]) + Game.HandKeyMask(x[5]) + Game.HandKeyMask(x[6]);
            int rank = Game.EvalHandRank(keyMask);
            results[h] = rank;
            sum += rank;
        }
        return sum;
    }

    // RankTables' 4 tables (the same arrays), held the way RankTables holds them: static readonly fields of a class
    // with a static constructor. RankTables is internal to PokerBot2, hence the reflection
    static class Tables
    {
        public static readonly Vector128<ulong>[] CardKeyMasks;
        public static readonly ushort[] Flush;
        public static readonly int[] RowOffsets;
        public static readonly ushort[] Ranks;

        static Tables()
        {
            var rankTables = typeof(Game).Assembly.GetType("PokerBot2.GameSpace.RankTables")!;
            T Get<T>(string name) => (T)rankTables.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            CardKeyMasks = Get<Vector128<ulong>[]>("CardKeyMasks");
            Flush = Get<ushort[]>("Flush");
            RowOffsets = Get<int[]>("RowOffsets");
            Ranks = Get<ushort[]>("Ranks");
        }
    }

    // EvalHandRank written out, with every table read through Unsafe.Add: no bounds checks, the tables still read
    // from static fields
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    static long NoBoundsChecks(byte[] hands, long[] results)
    {
        long sum = 0;
        var empty = Game.HandKeyMask(ReadOnlySpan<int>.Empty);
        for (int h = 0, i = 0; h < results.Length; h++, i += 7)
        {
            ReadOnlySpan<byte> x = hands.AsSpan(i, 7);
            ref Vector128<ulong> cards = ref MemoryMarshal.GetArrayDataReference(Tables.CardKeyMasks);
            var keyMask = empty + Unsafe.Add(ref cards, x[0]) + Unsafe.Add(ref cards, x[1]) + Unsafe.Add(ref cards, x[2])
                + Unsafe.Add(ref cards, x[3]) + Unsafe.Add(ref cards, x[4]) + Unsafe.Add(ref cards, x[5]) + Unsafe.Add(ref cards, x[6]);
            ulong handKey = keyMask.ToScalar();
            ulong flushSuit = handKey & FLUSH_CHECK;
            int rank;
            if (flushSuit != 0)
            {
                rank = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Tables.Flush),
                    (nint)((keyMask.GetElement(1) >> ((BitOperations.TrailingZeroCount(flushSuit) - 35) << 2)) & 0x1FFF));
            }
            else
            {
                uint key = (uint)handKey;
                rank = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Tables.Ranks),
                    (nint)key + Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Tables.RowOffsets), (nint)(key >> ROW_SHIFT)));
            }
            results[h] = rank;
            sum += rank;
        }
        return sum;
    }

    // The same, with the 4 table addresses read once, before the loop
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    static long TablesInLocals(byte[] hands, long[] results)
    {
        long sum = 0;
        var empty = Game.HandKeyMask(ReadOnlySpan<int>.Empty);
        ref Vector128<ulong> cards = ref MemoryMarshal.GetArrayDataReference(Tables.CardKeyMasks);
        ref ushort flush = ref MemoryMarshal.GetArrayDataReference(Tables.Flush);
        ref int rowOffsets = ref MemoryMarshal.GetArrayDataReference(Tables.RowOffsets);
        ref ushort ranks = ref MemoryMarshal.GetArrayDataReference(Tables.Ranks);
        for (int h = 0, i = 0; h < results.Length; h++, i += 7)
        {
            ReadOnlySpan<byte> x = hands.AsSpan(i, 7);
            var keyMask = empty + Unsafe.Add(ref cards, x[0]) + Unsafe.Add(ref cards, x[1]) + Unsafe.Add(ref cards, x[2])
                + Unsafe.Add(ref cards, x[3]) + Unsafe.Add(ref cards, x[4]) + Unsafe.Add(ref cards, x[5]) + Unsafe.Add(ref cards, x[6]);
            ulong handKey = keyMask.ToScalar();
            ulong flushSuit = handKey & FLUSH_CHECK;
            int rank;
            if (flushSuit != 0)
            {
                rank = Unsafe.Add(ref flush, (nint)((keyMask.GetElement(1) >> ((BitOperations.TrailingZeroCount(flushSuit) - 35) << 2)) & 0x1FFF));
            }
            else
            {
                uint key = (uint)handKey;
                rank = Unsafe.Add(ref ranks, (nint)key + Unsafe.Add(ref rowOffsets, (nint)(key >> ROW_SHIFT)));
            }
            results[h] = rank;
            sum += rank;
        }
        return sum;
    }

    // The same, as GCC compiles OMPEval's loop: pointers to the hands and the results moved along (x += 7), and the
    // flush check constant in a local
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    static long PointersWalked(byte[] hands, long[] results)
    {
        long sum = 0;
        var empty = Game.HandKeyMask(ReadOnlySpan<int>.Empty);
        ulong flushCheck = FLUSH_CHECK;
        fixed (Vector128<ulong>* cards = Tables.CardKeyMasks)
        fixed (ushort* flush = Tables.Flush)
        fixed (int* rowOffsets = Tables.RowOffsets)
        fixed (ushort* ranks = Tables.Ranks)
        fixed (byte* handsStart = hands)
        fixed (long* resultsStart = results)
        {
            byte* x = handsStart;
            for (long* result = resultsStart, end = resultsStart + results.Length; result != end; result++, x += 7)
            {
                var keyMask = empty + cards[x[0]] + cards[x[1]] + cards[x[2]] + cards[x[3]] + cards[x[4]] + cards[x[5]] + cards[x[6]];
                ulong handKey = keyMask.ToScalar();
                ulong flushSuit = handKey & flushCheck;
                int rank;
                if (flushSuit != 0)
                {
                    rank = flush[(keyMask.GetElement(1) >> ((BitOperations.TrailingZeroCount(flushSuit) - 35) << 2)) & 0x1FFF];
                }
                else
                {
                    uint key = (uint)handKey;
                    rank = ranks[(nint)key + rowOffsets[key >> ROW_SHIFT]];
                }
                *result = rank;
                sum += rank;
            }
        }
        return sum;
    }

    // bench mode's loop, with HandKeyMask and EvalHandRank reading copies of the tables through PointerTables
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    static long StaticPointers(byte[] hands, long[] results)
    {
        long sum = 0;
        var empty = Game.HandKeyMask(ReadOnlySpan<int>.Empty);
        for (int h = 0, i = 0; h < results.Length; h++, i += 7)
        {
            ReadOnlySpan<byte> x = hands.AsSpan(i, 7);
            var keyMask = empty + PointerTables.HandKeyMask(x[0]) + PointerTables.HandKeyMask(x[1]) + PointerTables.HandKeyMask(x[2])
                + PointerTables.HandKeyMask(x[3]) + PointerTables.HandKeyMask(x[4]) + PointerTables.HandKeyMask(x[5]) + PointerTables.HandKeyMask(x[6]);
            int rank = PointerTables.EvalHandRank(keyMask);
            results[h] = rank;
            sum += rank;
        }
        return sum;
    }

    // Copies of RankTables in pinned arrays, reached through static readonly pointers. Once the class is initialized,
    // the JIT compiles a static readonly pointer as a constant: no field read and no bounds check
    static class PointerTables
    {
        static readonly Vector128<ulong>* Cards;
        static readonly ushort* Flush;
        static readonly int* RowOffsets;
        static readonly ushort* Ranks;
        // The pinned copies, referenced here so the GC never frees them
        static readonly List<Array> Kept = [];

        static PointerTables()
        {
            Cards = (Vector128<ulong>*)Pin(Tables.CardKeyMasks);
            Flush = (ushort*)Pin(Tables.Flush);
            RowOffsets = (int*)Pin(Tables.RowOffsets);
            Ranks = (ushort*)Pin(Tables.Ranks);
        }

        static void* Pin<T>(T[] source) where T : unmanaged
        {
            var pinned = GC.AllocateArray<T>(source.Length, pinned: true);
            source.CopyTo(pinned, 0);
            Kept.Add(pinned);
            return Unsafe.AsPointer(ref pinned[0]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ulong> HandKeyMask(int card)
        {
            return Cards[card];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EvalHandRank(Vector128<ulong> keyMask)
        {
            ulong handKey = keyMask.ToScalar();
            ulong flushSuit = handKey & FLUSH_CHECK;
            if (flushSuit != 0)
            {
                return Flush[(keyMask.GetElement(1) >> ((BitOperations.TrailingZeroCount(flushSuit) - 35) << 2)) & 0x1FFF];
            }
            uint key = (uint)handKey;
            return Ranks[(nint)key + RowOffsets[key >> ROW_SHIFT]];
        }
    }
}
