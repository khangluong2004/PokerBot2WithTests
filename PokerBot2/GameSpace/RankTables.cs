using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace PokerBot2.GameSpace
{
    // Lookup tables for Game.EvalHandRank, built from Game.EvalHandValue, so the two evaluators always order hands
    // the same way. About 180 KB (Ranks 138 KB, RowOffsets 25 KB, Flush 16 KB), small enough to stay in the L2
    // cache while nothing else pushes it out.
    // The build takes about 0.6 s, so the first run saves the tables in a file next to the executable, and later
    // runs load that file instead (see TABLES_FILE).
    internal static class RankTables
    {
        // The rank sums of all multisets of 7 ranks are different, and with these keys Build below packs the rows
        // into the smallest Ranks + RowOffsets found (167,504 B). They come from a search started at the greedy
        // keys (each the smallest above the previous one that keeps the sums apart: 0, 1, 5, 22, ..., 1479181,
        // 250,888 B with rows of 1,024): EvaluatorBench/RankKeySearch, see README "How RANK_KEYS were found".
        // Rank 0 can be 0: with exactly 7 cards, its count is whatever the other ranks leave
        internal static readonly int[] RANK_KEYS = [0, 7, 35, 161, 1364, 5838, 19938, 48521, 247320, 365745, 804426, 1392250, 2262584];
        internal const int MAX_RANK_KEY = 4 * 2262584 + 3 * 1392250;
        // Perfect hash by displacement: the rank sum's high bits pick a row, and each row has its own offset into
        // Ranks, chosen when the table is built so that no two hands share a slot. Rows of 2,048 sums: the keys
        // above are tuned for that row size
        const int ROW_SHIFT = 11;
        // Ways to pick the ranks of 7 cards (at most 4 of each): the keys of the perfect hash
        const int NUM_RANK_MULTISETS = 49_205;

        // Each card (0-51): its key (rank key in bits 0-31, 1 in its suit's counter at bits 32 + 4 * suit) and its
        // Game.ToCardMask
        internal static readonly Vector128<ulong>[] CardKeyMasks = new Vector128<ulong>[Game.DECK_SIZE];
        // Rank of a flush (or straight flush) by the 13-bit rank mask of the flush suit (5-7 bits set)
        internal static readonly ushort[] Flush = new ushort[1 << Game.NUM_RANKS];
        // RowOffsets[key >> ROW_SHIFT] + key is the slot in Ranks (the row's offset minus the row's start)
        internal static readonly int[] RowOffsets;
        internal static readonly ushort[] Ranks;

        // Rank of a non-flush 7-card hand from its rank sum: 2 dependent loads (RowOffsets, then Ranks)
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Lookup(uint rankKey)
        {
            return Ranks[(int)rankKey + RowOffsets[rankKey >> ROW_SHIFT]];
        }

        // The four tables as raw bytes, one after the other, in the executable's folder (185 KB). Nothing checks
        // that the file matches the code: delete it after changing this class or Game.EvalHandValue, or the old
        // tables stay in use
        const string TABLES_FILE = "RankTables.bin";

        static RankTables()
        {
            string path = Path.Combine(AppContext.BaseDirectory, TABLES_FILE);
            if (File.Exists(path))
            {
                (RowOffsets, Ranks) = Load(path);
            }
            else
            {
                (RowOffsets, Ranks) = Build();
                Save(path);
            }
        }

        // Fills CardKeyMasks and Flush from the file and returns the perfect hash. Ranks is whatever follows the
        // other three tables
        private static (int[] rowOffsets, ushort[] ranks) Load(string path)
        {
            using var file = File.OpenRead(path);
            file.ReadExactly(MemoryMarshal.AsBytes(CardKeyMasks.AsSpan()));
            file.ReadExactly(MemoryMarshal.AsBytes(Flush.AsSpan()));
            var rowOffsets = new int[(MAX_RANK_KEY >> ROW_SHIFT) + 1];
            file.ReadExactly(MemoryMarshal.AsBytes(rowOffsets.AsSpan()));
            var ranks = new ushort[(file.Length - file.Position) / sizeof(ushort)];
            file.ReadExactly(MemoryMarshal.AsBytes(ranks.AsSpan()));
            return (rowOffsets, ranks);
        }

        private static void Save(string path)
        {
            using var file = File.Create(path);
            file.Write(MemoryMarshal.AsBytes(CardKeyMasks.AsSpan()));
            file.Write(MemoryMarshal.AsBytes(Flush.AsSpan()));
            file.Write(MemoryMarshal.AsBytes(RowOffsets.AsSpan()));
            file.Write(MemoryMarshal.AsBytes(Ranks.AsSpan()));
        }

        // Fills the card, suit and flush tables and returns the perfect hash. Compiled optimized from the start: a static
        // constructor runs only once, so the runtime would run it as unoptimized code (about 0.5 s instead of ms)
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static (int[] rowOffsets, ushort[] ranks) Build()
        {
            for (int card = 0; card < Game.DECK_SIZE; card++)
            {
                ulong key = (uint)RANK_KEYS[Game.GetRank(card)] | (1UL << (Game.SUIT_COUNTER_START + Game.SUIT_COUNTER_BITS * Game.GetSuit(card)));
                CardKeyMasks[card] = Vector128.Create(key, Game.ToCardMask(card));
            }

            // Every multiset of 7 ranks: its rank sum, and the EvalHandValue of a hand with those ranks and no flush
            var keys = new List<int>(NUM_RANK_MULTISETS);
            var values = new List<long>(NUM_RANK_MULTISETS);
            Span<int> counts = stackalloc int[Game.NUM_RANKS];
            AddRankMultisets(counts, 0, Game.HAND_SIZE, keys, values);

            // Flushes: every suit mask with 5-7 ranks, as an all-spade hand
            var flushValues = new long[Flush.Length];
            for (int mask = 0; mask < Flush.Length; mask++)
            {
                int numCards = BitOperations.PopCount((uint)mask);
                flushValues[mask] = numCards >= Game.BEST_HAND_SIZE && numCards <= Game.HAND_SIZE ? Game.EvalHandValue((ulong)mask) : -1;
            }

            // Replace each EvalHandValue by (type << HAND_RANK_TYPE_SHIFT) | its position among the values of that type
            // type = Game.WinHandType (eg: flush, straight, ...)
            // The low 12 bits store the offset (largest offset is 1,470 (for 1 pair))
            var distinct = values.Concat(flushValues.Where(v => v >= 0)).Distinct().Order().ToArray();
            var toRank = new Dictionary<long, ushort>(distinct.Length);
            for (int i = 0, typeStart = 0; i < distinct.Length; i++)
            {
                long type = distinct[i] >> Game.EVAL_VALUE_TYPE_SHIFT;
                if (i > 0 && type != distinct[i - 1] >> Game.EVAL_VALUE_TYPE_SHIFT)
                {
                    typeStart = i;
                }
                Debug.Assert(i - typeStart < 1 << Game.HAND_RANK_TYPE_SHIFT);
                toRank[distinct[i]] = (ushort)((type << Game.HAND_RANK_TYPE_SHIFT) | (long)(i - typeStart));
            }
            for (int mask = 0; mask < Flush.Length; mask++)
            {
                Flush[mask] = flushValues[mask] >= 0 ? toRank[flushValues[mask]] : (ushort)0;
            }

            // Displacement: place the rows with the most keys first, each at the lowest offset where all its slots
            // are still free. The search starts at the offset that puts the row's lowest column on the first free slot:
            // every lower offset puts it on a used slot
            int numRows = (MAX_RANK_KEY >> ROW_SHIFT) + 1;
            int rowSize = 1 << ROW_SHIFT;
            var rowStart = new int[numRows + 1];
            foreach (int key in keys)
            {
                rowStart[(key >> ROW_SHIFT) + 1]++;
            }
            for (int row = 0; row < numRows; row++)
            {
                rowStart[row + 1] += rowStart[row];
            }
            // Keys grouped by row, as their column inside the row
            var columns = new int[keys.Count];
            var filled = (int[])rowStart.Clone();
            foreach (int key in keys)
            {
                columns[filled[key >> ROW_SHIFT]++] = key & (rowSize - 1);
            }
            var rowOrder = Enumerable.Range(0, numRows).OrderByDescending(row => rowStart[row + 1] - rowStart[row]).ToArray();
            var used = new bool[4 * keys.Count + 2 * rowSize];
            var rowOffsets = new int[numRows];
            int size = 0, firstFree = 0;
            foreach (int row in rowOrder)
            {
                var rowColumns = columns.AsSpan(rowStart[row], rowStart[row + 1] - rowStart[row]);
                int offset = 0;
                if (rowColumns.Length > 0)
                {
                    while (used[firstFree])
                    {
                        firstFree++;
                    }
                    int minColumn = int.MaxValue;
                    foreach (int column in rowColumns)
                    {
                        minColumn = Math.Min(minColumn, column);
                    }
                    for (offset = Math.Max(0, firstFree - minColumn); ; offset++)
                    {
                        bool fits = true;
                        foreach (int column in rowColumns)
                        {
                            if (used[column + offset])
                            {
                                fits = false;
                                break;
                            }
                        }
                        if (fits)
                        {
                            break;
                        }
                    }
                    foreach (int column in rowColumns)
                    {
                        used[column + offset] = true;
                        size = Math.Max(size, column + offset + 1);
                    }
                }
                rowOffsets[row] = offset - row * rowSize;
            }
            var ranks = new ushort[size];
            for (int i = 0; i < keys.Count; i++)
            {
                ranks[keys[i] + rowOffsets[keys[i] >> ROW_SHIFT]] = toRank[values[i]];
            }
            return (rowOffsets, ranks);
        }

        // Enumerates the counts of ranks rank..12 that add up to cardsLeft (at most 4 each)
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void AddRankMultisets(Span<int> counts, int rank, int cardsLeft, List<int> keys, List<long> values)
        {
            if (rank == Game.NUM_RANKS)
            {
                if (cardsLeft > 0)
                {
                    return;
                }
                // Deal the suits in turn, card after card: the copies of a rank get different suits, and no suit
                // gets more than 2 of the 7 cards, so there is no flush.

                // We don't care about the suits for these hands, as long as there is no flush 
                // since this table deals with only non-flush hand.
                int key = 0, numCard = 0;
                ulong mask = 0;
                for (int r = 0; r < Game.NUM_RANKS; r++)
                {
                    key += counts[r] * RANK_KEYS[r];
                    for (int c = 0; c < counts[r]; c++, numCard++)
                    {
                        mask |= Game.ToCardMask(r * Game.NUM_SUITS + numCard % Game.NUM_SUITS);
                    }
                }
                keys.Add(key);
                values.Add(Game.EvalHandValue(mask));
                return;
            }
            for (int count = 0; count <= Math.Min(Game.NUM_SUITS, cardsLeft); count++)
            {
                counts[rank] = count;
                AddRankMultisets(counts, rank + 1, cardsLeft - count, keys, values);
            }
            // Backtrack
            counts[rank] = 0;
        }
    }
}
