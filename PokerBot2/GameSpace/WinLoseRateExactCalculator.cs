using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;


namespace PokerBot2.GameSpace
{
    internal static class WinLoseRateExactCalculator
    {
        public const ushort NUM_HANDS_PER_RIVER = 1081; // = 47C2
        public const ushort NUM_OPP_HANDS_PER_RIVER = NUM_HANDS_PER_RIVER - (2 * (Game.DECK_SIZE - Game.HAND_SIZE) + 1); // Ignore all combo of opp. hand containing our own hole card
        // Filled by LoadOrBuildTables, which must run before the preflop and flop lookups
        internal static Dictionary<(ulong, ulong), (ushort, ushort)> winLoseRateByBoardByHand = null!;
        internal static (uint, uint)[] winLoseRatePreFlopTable = null!;
        internal static Dictionary<(ulong, ulong), (uint, uint)> winLoseRateByFlopByHand = null!;
        private static bool tablesReady;

        private static void SaveDictionary<TKey, TValue>(string path, Dictionary<TKey, TValue> dict)
            where TKey: unmanaged
            where TValue: unmanaged
        {
            using var file = File.Create(path);

            foreach (var (key, val) in dict)
            {
                file.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<TKey>(in key)));
                file.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<TValue>(in val)));
            }
        }

        private static void LoadDictionary<TKey, TValue>(string path, Dictionary<TKey, TValue> dict)
            where TKey: unmanaged
            where TValue: unmanaged
        {
            using var file = File.OpenRead(path);
            TKey key = default;
            TValue val = default;

            while (file.Position < file.Length)
            {
                file.ReadExactly(MemoryMarshal.AsBytes(new Span<TKey>(ref key)));
                file.ReadExactly(MemoryMarshal.AsBytes(new Span<TValue>(ref val)));
                dict[key] = val;
            }
        }

        private static void SaveArray<T>(string path, T[] array)
            where T: unmanaged
        {
            using var file = File.Create(path);
            file.Write(MemoryMarshal.AsBytes(array.AsSpan()));
        }

        private static void LoadArray<T>(string path, T[] array)
            where T: unmanaged
        {
            using var file = File.OpenRead(path);
            file.ReadExactly(MemoryMarshal.AsBytes(array.AsSpan()));
        }

        // The boards left once suits are sorted (out of 52C5 = 2,598,960)
        public const int NUM_CANONICAL_BOARDS = 134_459;
        // The (board, hole cards) pairs left once suits are sorted, as ToKeyMask does (out of 52C5 * 47C2 =
        // 2,809,475,760): the river dictionary has one entry per pair
        public const int NUM_RIVER_KEYS = 123_156_254;
        public const int NUM_FLOP_KEYS = 1_286_792;
        public const string WINLOSERATE_FILE = "WinLoseRate.bin";
        public const string PREFLOP_WINLOSE_RATE_FILE = "PreFlopWinLoseRate.bin";
        public const string FLOP_WINLOSE_RATE_FILE = "FlopWinLoseRate.bin";

        // Keys of 2 cards with lowCard < highCard: lowCard is at most 50, so the largest key is 50 * 51 + 51
        private const int TWO_CARD_KEY_STRIDE = Game.DECK_SIZE - 1;
        private const int NUM_TWO_CARD_KEYS = TWO_CARD_KEY_STRIDE * TWO_CARD_KEY_STRIDE + 1;
        private static int ToPreFlopKey(int lowCard, int highCard)
        {
            return lowCard * TWO_CARD_KEY_STRIDE + highCard;
        }
        // Loads the river, preflop and flop tables from AppContext.BaseDirectory, building and saving any that's
        // missing (about 13 s and 4.3 GB with every file there). Call it once before GetWinLoseRatePreflopHeadup and
        // GetWinLoseRateFlopHeadup; does nothing after the first call. The turn and river rates don't need it
        public static void LoadOrBuildTables()
        {
            if (tablesReady)
            {
                return;
            }

            // Only need this big river table to build the preflop and flop
            string riverPath = Path.Combine(AppContext.BaseDirectory, WINLOSERATE_FILE);
            var preflopPath = Path.Combine(AppContext.BaseDirectory, PREFLOP_WINLOSE_RATE_FILE);
            var flopPath = Path.Combine(AppContext.BaseDirectory, FLOP_WINLOSE_RATE_FILE);

            if (!(File.Exists(preflopPath) && File.Exists(flopPath)))
            {
                // Sized for every entry up front, so it never grows (each growth allocates a bigger copy of the whole table)
                winLoseRateByBoardByHand = new(NUM_RIVER_KEYS);

                if (File.Exists(riverPath))
                {
                    LoadDictionary(riverPath, winLoseRateByBoardByHand);
                }
                else
                {
                    // Malloc all the temp big arrays and reuse
                    (int, int, int)[] allHandValues = new (int, int, int)[NUM_HANDS_PER_RIVER];
                    int[] handSeenPerCard = new int[Game.DECK_SIZE];
                    BuildWinLoseRateByBoardByHand(0, -1, 0, 0, Game.EmptyHandKeyMask(), winLoseRateByBoardByHand, allHandValues, handSeenPerCard);
                    SaveDictionary(riverPath, winLoseRateByBoardByHand);
                }
            }

            // Init the preflop dictionary
            winLoseRatePreFlopTable = new (uint, uint)[NUM_TWO_CARD_KEYS];
            if (File.Exists(preflopPath))
            {
                LoadArray(preflopPath, winLoseRatePreFlopTable);
            }
            else
            {
                BuildWinLoseRatePreflop(0, -1, 0, 0, winLoseRatePreFlopTable, winLoseRateByBoardByHand);
                SaveArray(preflopPath, winLoseRatePreFlopTable);
            }

            // Flop dictionary
            winLoseRateByFlopByHand = new(NUM_FLOP_KEYS);
            if (File.Exists(flopPath))
            {
                LoadDictionary(flopPath, winLoseRateByFlopByHand);
            }
            else
            {
                BuildWinLoseRateByFlopByHand(0, -1, 0, 0, 0, winLoseRateByFlopByHand, winLoseRateByBoardByHand);
                SaveDictionary(flopPath, winLoseRateByFlopByHand);
            }

            tablesReady = true;
        }

        // Adjust the win-lose rate according to the number of people
        public static (double, double) GetWinLoseRate(Span<int> board, int lowCard, int highCard, uint numPlayers)
        {
            var (winRate, loseRate) = GetWinLoseRateHeadup(board, lowCard, highCard);
            // To win: needs to win against everyone, to lose: lose to any one of them
            return (Math.Pow(winRate, numPlayers - 1), 1 - Math.Pow(1 - loseRate, numPlayers - 1));
        }

        // Wrapper to determine which function to call for pre-flop, flop, turn, river
        // based on the number of card on board
        public static (double, double) GetWinLoseRateHeadup(Span<int> board, int lowCard, int highCard)
        {
            return board.Length switch
            {
                Game.PREFLOP_BOARD_SIZE => GetWinLoseRatePreflopHeadup(lowCard, highCard),
                Game.FLOP_BOARD_SIZE => GetWinLoseRateFlopHeadup(board, lowCard, highCard),
                Game.TURN_BOARD_SIZE => GetWinLoseRateTurnHeadup(board, lowCard, highCard),
                Game.RIVER_BOARD_SIZE => GetWinLoseRateRiverHeadup(board, lowCard, highCard),
                _ => throw new ArgumentException($"Invalid board length: {board.Length}"),
            };
        }

        
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong SuitMaskBoard(Span<int> board)
        {
            Debug.Assert(board.Length <= Game.RIVER_BOARD_SIZE, "Board must have <= 5 cards");
            ulong suitMask = 0;
            foreach (var card in board) {
                suitMask |= Game.ToCardMask(card);
            }
            return suitMask;
        }

        // IComparable<T>, not IComparable: IComparable.CompareTo(object) boxes var2 on every call (32 B for a tuple)
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SortAscend<T>(ref T var1, ref T var2)
            where T: IComparable<T>
        {
            if (var1.CompareTo(var2) > 0)
            {
                (var1, var2) = (var2, var1);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void FastSort4Elems<T>(ref T var1, ref T var2,  ref T var3, ref T var4)
            where T : IComparable<T>
        {
            SortAscend(ref var1, ref var2); SortAscend(ref var3, ref var4);
            SortAscend(ref var1, ref var3); SortAscend(ref var2, ref var4);
            SortAscend(ref var2, ref var3);
        }

        internal static ulong SuitMaskToUnsuitMask(ulong suitMask)
        {
            var k1 = suitMask & Game.SUIT_LANE_MASK;
            var k2 = (suitMask >> Game.SUIT_LANE_BITS) & Game.SUIT_LANE_MASK;
            var k3 = (suitMask >> (2 * Game.SUIT_LANE_BITS)) & Game.SUIT_LANE_MASK;
            var k4 = (suitMask >> (3 * Game.SUIT_LANE_BITS)) & Game.SUIT_LANE_MASK;

            FastSort4Elems(ref k1, ref k2, ref k3, ref k4);

            return (k1 << (3 * Game.SUIT_LANE_BITS)) | (k2 << (2 * Game.SUIT_LANE_BITS)) | (k3 << Game.SUIT_LANE_BITS) | (k4);
        }

        // Use the key for the dictionary being: the suit mask for the 7-card (the 5 card on board,
        // and the 2 hole cards), sorted to only care about the relevant suit
        internal static (ulong, ulong) ToKeyMask(Span<int> board, int lowCard, int highCard)
        {
            return ToKeyMask(SuitMaskBoard(board), lowCard, highCard);
        }

        // Also works for boardSuitMask from the flop
        internal static (ulong, ulong) ToKeyMask(ulong boardSuitMask, int lowCard, int highCard)
        {
            var keyMask = boardSuitMask;
            var holeMask = Game.ToCardMask(lowCard) | Game.ToCardMask(highCard);
            var k1 = (keyMask & Game.SUIT_LANE_MASK, holeMask & Game.SUIT_LANE_MASK);
            var k2 = ((keyMask >> Game.SUIT_LANE_BITS) & Game.SUIT_LANE_MASK, (holeMask >> Game.SUIT_LANE_BITS) & Game.SUIT_LANE_MASK);
            var k3 = ((keyMask >> (2 * Game.SUIT_LANE_BITS)) & Game.SUIT_LANE_MASK, (holeMask >> (2 * Game.SUIT_LANE_BITS)) & Game.SUIT_LANE_MASK);
            var k4 = ((keyMask >> (3 * Game.SUIT_LANE_BITS)) & Game.SUIT_LANE_MASK, (holeMask >> (3 * Game.SUIT_LANE_BITS)) & Game.SUIT_LANE_MASK);

            FastSort4Elems(ref k1, ref k2, ref k3, ref k4);
            var unSuitBoardMask = (k1.Item1 << (3 * Game.SUIT_LANE_BITS)) | (k2.Item1 << (2 * Game.SUIT_LANE_BITS))
                | (k3.Item1 << Game.SUIT_LANE_BITS) | (k4.Item1);
            var unSuitHoleMask = (k1.Item2 << (3 * Game.SUIT_LANE_BITS)) | (k2.Item2 << (2 * Game.SUIT_LANE_BITS))
                | (k3.Item2 << Game.SUIT_LANE_BITS) | (k4.Item2);
            return (unSuitBoardMask, unSuitHoleMask);
        } 

        
        public const uint NUM_FIVE_CARD_BOARD_COMBO = 2_118_760; // 50C5, given a specific 2 hole cards
        public const uint PREFLOP_RATE_DENOMINATOR = NUM_FIVE_CARD_BOARD_COMBO * NUM_OPP_HANDS_PER_RIVER;
        public static (double, double) GetWinLoseRatePreflopHeadup(int lowCard, int highCard)
        {
            Debug.Assert(lowCard < highCard, $"Low card {lowCard} needs to be lower than {highCard}");
            var (winCount, loseCount) = winLoseRatePreFlopTable[ToPreFlopKey(lowCard, highCard)];
            return (1.0 * winCount / PREFLOP_RATE_DENOMINATOR, 1.0 * loseCount / PREFLOP_RATE_DENOMINATOR);
        }

        // Backtrack through all possible boards and fill the dictionary at the leaves.
        // Only run after the headup river dictionary is already built and filled
        internal static void BuildWinLoseRatePreflop(int numCard, int lastCard,
            ulong boardSuitMask,
            ulong boardIndexMask,
            (uint, uint)[] winLoseRatePreFlopTable,
            Dictionary<(ulong, ulong), (ushort, ushort)> winLoseRateByBoardByHand)
        {
            if (numCard == Game.RIVER_BOARD_SIZE)
            {
                for (int lowCard = 0; lowCard < Game.DECK_SIZE - 1; lowCard++)
                {
                    if ((boardIndexMask & (1UL << lowCard)) != 0)
                    {
                        continue;
                    }

                    for (int highCard = lowCard + 1; highCard < Game.DECK_SIZE; highCard++)
                    {
                        if ((boardIndexMask & (1UL << highCard)) != 0)
                        {
                            continue;
                        }

                        var preflopKey = ToPreFlopKey(lowCard, highCard);
                        var (curWin, curLose) = winLoseRatePreFlopTable[preflopKey];
                        var (addWin, addLose) = winLoseRateByBoardByHand[ToKeyMask(boardSuitMask, lowCard, highCard)];
                        winLoseRatePreFlopTable[preflopKey] = (curWin + addWin, curLose + addLose);
                    }
                }
                return;
            }

            for (int nextCard = lastCard + 1; nextCard < Game.DECK_SIZE; nextCard++)
            {
                var nextCardMask = Game.ToCardMask(nextCard);

                // Move down
                boardSuitMask |= nextCardMask;
                boardIndexMask |= 1UL << nextCard;
                BuildWinLoseRatePreflop(numCard + 1, nextCard, boardSuitMask, boardIndexMask,
                    winLoseRatePreFlopTable,
                    winLoseRateByBoardByHand);

                // Backtrack
                boardSuitMask &= ~nextCardMask;
                boardIndexMask &= ~(1UL << nextCard);
            }
        }

        public const uint NUM_POST_FLOP_COMBO = 1_081; // 47C2
        public const uint FLOP_RATE_DENOMINATOR = NUM_POST_FLOP_COMBO * NUM_OPP_HANDS_PER_RIVER;
        public static (double, double) GetWinLoseRateFlopHeadup(Span<int> board, int lowCard, int highCard)
        {
            Debug.Assert(lowCard < highCard, $"Low card {lowCard} needs to be lower than {highCard}");
            var (winCount, loseCount) = winLoseRateByFlopByHand[ToKeyMask(SuitMaskBoard(board), lowCard, highCard)];
            return (1.0 * winCount / FLOP_RATE_DENOMINATOR, 1.0 * loseCount / FLOP_RATE_DENOMINATOR);
        }

        // Backtrack through all possible boards and fill the dictionary at the leaves.
        // Only run after the headup river dictionary is already built and filled
        internal static void BuildWinLoseRateByFlopByHand(int numCard, int lastCard,
            ulong boardSuitMask,
            ulong boardIndexMask,
            ulong flopSuitMask,
            Dictionary<(ulong, ulong), (uint, uint)> winLoseRateByFlopByHand,
            Dictionary<(ulong, ulong), (ushort, ushort)> winLoseRateByBoardByHand)
        {
            if (numCard == Game.RIVER_BOARD_SIZE)
            {
                // Go through all the canonical/unsuit hole cards
                for (int lowCard = 0; lowCard < Game.DECK_SIZE - 1; lowCard++)
                {
                    if ((boardIndexMask & (1UL << lowCard)) != 0)
                    {
                        continue;
                    }

                    for (int highCard = lowCard + 1; highCard < Game.DECK_SIZE; highCard++)
                    {
                        if ((boardIndexMask & (1UL << highCard)) != 0)
                        {
                            continue;
                        }

                        var flopKey = ToKeyMask(flopSuitMask, lowCard, highCard);
                        if ((flopSuitMask | Game.ToCardMask(lowCard) | Game.ToCardMask(highCard)) != (flopKey.Item1 | flopKey.Item2)) {
                            continue;
                        }

                        var (curWin, curLose) = (0U, 0U);
                        if (winLoseRateByFlopByHand.TryGetValue(flopKey, out (uint, uint) value))
                        {
                            (curWin, curLose) = value;
                        }
                        var (addWin, addLose) = winLoseRateByBoardByHand[ToKeyMask(boardSuitMask, lowCard, highCard)];
                        winLoseRateByFlopByHand[flopKey] = ((curWin + addWin), (curLose + addLose));
                    }
                }
                return;
            }

            // Use the canonical size to 
            if (numCard == Game.FLOP_BOARD_SIZE && flopSuitMask != SuitMaskToUnsuitMask(flopSuitMask))
            {
                return;
            }

            // Use next card for combination generation for the first 3 cards
            // but the next 2 cards is a permutation to keep the count correct
            if (numCard != Game.FLOP_BOARD_SIZE)
            {
                for (int nextCard = lastCard + 1; nextCard < Game.DECK_SIZE; nextCard++)
                {
                    if ((boardIndexMask & (1UL << nextCard)) != 0)
                    {
                        continue;
                    }
                    var nextCardMask = Game.ToCardMask(nextCard);

                    // Move down
                    boardSuitMask |= nextCardMask;
                    boardIndexMask |= 1UL << nextCard;
                    if (numCard < Game.FLOP_BOARD_SIZE)
                    {
                        flopSuitMask |= nextCardMask;
                    }   
                    BuildWinLoseRateByFlopByHand(numCard + 1, nextCard, boardSuitMask, boardIndexMask, flopSuitMask,
                        winLoseRateByFlopByHand,
                        winLoseRateByBoardByHand);

                    // Backtrack
                    boardSuitMask &= ~nextCardMask;
                    boardIndexMask &= ~(1UL << nextCard);
                    if (numCard < Game.FLOP_BOARD_SIZE)
                    {
                        flopSuitMask &= ~nextCardMask;
                    }  
                }
            } else
            {
                for (int nextCard = 0; nextCard < Game.DECK_SIZE; nextCard++)
                {
                    if ((boardIndexMask & (1UL << nextCard)) != 0)
                    {
                        continue;
                    }
                    var nextCardMask = Game.ToCardMask(nextCard);

                    // Move down
                    boardSuitMask |= nextCardMask;
                    boardIndexMask |= 1UL << nextCard;
                    BuildWinLoseRateByFlopByHand(numCard + 1, nextCard, boardSuitMask, boardIndexMask, flopSuitMask,
                        winLoseRateByFlopByHand,
                        winLoseRateByBoardByHand);

                    // Backtrack
                    boardSuitMask &= ~nextCardMask;
                    boardIndexMask &= ~(1UL << nextCard);
                }
            }
        }

        // Find the (win-rate, lose-rate) of (lowCard, highCard) against 1 opponent, on a 4-card board
        // Compute directly, as there are only around 47k iterations to check, while caching would need 
        // a massive dictionary to store the different (4-card board x 2 hole cards)
        public const uint NUM_RIVER_CARD = Game.DECK_SIZE - Game.TURN_BOARD_SIZE - Game.NUM_HOLE_CARDS; // 46
        public const uint TURN_DENOMINATOR = NUM_OPP_HANDS_PER_RIVER * NUM_RIVER_CARD;
        public static (double, double) GetWinLoseRateTurnHeadup(Span<int> board, int lowCard, int highCard)
        {
            var boardKeyMask = Game.EmptyHandKeyMask();
            var boardIndexMask = 0UL;
            foreach (var card in board)
            {
                boardKeyMask += Game.HandKeyMask(card);
                boardIndexMask |= (1UL << card);
            }

            Vector128<ulong> riverCardKeyMask;
            uint winCount = 0, loseCount = 0, winRiverCount, loseRiverCount;
            for (int riverCard = 0; riverCard < Game.DECK_SIZE; riverCard++)
            {
                if ((boardIndexMask & (1UL << riverCard)) != 0 || riverCard == lowCard || riverCard == highCard)
                {
                    continue;
                }

                riverCardKeyMask = Game.HandKeyMask(riverCard);
                boardIndexMask |= (1UL << riverCard);
                boardKeyMask += riverCardKeyMask;

                (winRiverCount, loseRiverCount) = GetWinLoseCountRiverHeadup(boardIndexMask, boardKeyMask, lowCard, highCard);
                winCount += winRiverCount;
                loseCount += loseRiverCount;

                boardIndexMask &= ~(1UL << riverCard);
                boardKeyMask -= riverCardKeyMask;
            }

            return (1.0 * winCount / TURN_DENOMINATOR, 1.0 * loseCount / TURN_DENOMINATOR);
        }

        // Find the (win-rate, lose-rate) of (lowCard, highCard) against 1 opponent, on a 5-card board.
        // Since there are too many 5-card board, and much less opponent hand, it's not worth caching, but compute directly
        public static (double, double) GetWinLoseRateRiverHeadup(Span<int> board, int lowCard, int highCard)
        {
            var boardKeyMask = Game.EmptyHandKeyMask();
            var boardIndexMask = 0UL;
            foreach (var card in board) {
                boardKeyMask += Game.HandKeyMask(card);
                boardIndexMask |= (1UL << card);
            }

            var (winCount, loseCount) = GetWinLoseCountRiverHeadup(boardIndexMask, boardKeyMask, lowCard, highCard);

            return (1.0 * winCount / NUM_OPP_HANDS_PER_RIVER, 1.0 * loseCount / NUM_OPP_HANDS_PER_RIVER);
        }

        public static (uint, uint) GetWinLoseCountRiverHeadup(ulong boardIndexMask, Vector128<ulong> boardKeyMask, int lowCard, int highCard)
        {
            uint winCount = 0;
            uint loseCount = 0;
            int handRank, ownHandRank;
            Vector128<ulong> lowAllCardKeyMask;
            var holeKeyMask = Game.HandKeyMask(lowCard) + Game.HandKeyMask(highCard);

            ownHandRank = Game.EvalHandRank(boardKeyMask + holeKeyMask);

            for (int lowAllCard = 0; lowAllCard < Game.DECK_SIZE - 1; lowAllCard++)
            {
                if ((boardIndexMask & (1UL << lowAllCard)) != 0 || lowAllCard == lowCard || lowAllCard == highCard)
                {
                    continue;
                }

                lowAllCardKeyMask = Game.HandKeyMask(lowAllCard);

                for (int highAllCard = lowAllCard + 1; highAllCard < Game.DECK_SIZE; highAllCard++)
                {
                    if ((boardIndexMask & (1UL << highAllCard)) != 0 || highAllCard == lowCard || highAllCard == highCard)
                    {
                        continue;
                    }

                    handRank = Game.EvalHandRank(boardKeyMask + lowAllCardKeyMask + Game.HandKeyMask(highAllCard));
                    if (handRank < ownHandRank)
                    {
                        winCount++;
                    }
                    else if (handRank > ownHandRank)
                    {
                        loseCount++;
                    }
                }
            }

            return (winCount, loseCount);
        }

        // Backtrack through all possible boards and fill the dicitonary at the leaves.
        // boardKeyMask is the key used to retrieve the ranks.
        internal static void BuildWinLoseRateByBoardByHand(int numCard, int lastCard,
            ulong boardSuitMask,
            ulong boardIndexMask, 
            Vector128<ulong> boardKeyMask,
            Dictionary<(ulong, ulong), (ushort, ushort)> winLoseRateByBoardByHand,
            (int, int, int)[] allHandValues,
            int[] handSeenPerCard)
        {
            if (numCard == Game.RIVER_BOARD_SIZE)
            {
                if (boardSuitMask == SuitMaskToUnsuitMask(boardSuitMask))
                {
                    BuildWinLoseRateHeadupPerBoard(boardSuitMask, boardIndexMask, boardKeyMask,
                        allHandValues, handSeenPerCard, winLoseRateByBoardByHand);
                }
                return;
            }

            for (int nextCard=lastCard+1; nextCard < Game.DECK_SIZE; nextCard++)
            {
                var nextCardKey = Game.HandKeyMask(nextCard);
                var nextCardMask = Game.ToCardMask(nextCard);

                // Move down
                boardSuitMask |= nextCardMask;
                boardIndexMask |= 1UL << nextCard;
                boardKeyMask += nextCardKey;
                BuildWinLoseRateByBoardByHand(numCard + 1, nextCard, boardSuitMask, boardIndexMask, boardKeyMask,
                    winLoseRateByBoardByHand, allHandValues, handSeenPerCard);

                // Backtrack
                boardSuitMask &= ~nextCardMask;
                boardIndexMask &= ~(1UL << nextCard);
                boardKeyMask -= nextCardKey;
            }
        }

        // Create a board index 
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int PerBoardHandKey(int lowCard, int highCard) => TWO_CARD_KEY_STRIDE * lowCard + highCard;

        // The cards of boardIndexMask (bit i set = card i on the board), for the debug log
        private static string BoardToString(ulong boardIndexMask)
        {
            var cards = new List<string>(Game.RIVER_BOARD_SIZE);
            for (ulong mask = boardIndexMask; mask != 0; mask &= mask - 1)
            {
                cards.Add(Game.CardToString(BitOperations.TrailingZeroCount(mask)));
            }
            return string.Join(" ", cards);
        }

        internal static void BuildWinLoseRateHeadupPerBoard(ulong boardUnsuitMask, ulong boardIndexMask, Vector128<ulong> boardKeyMask, 
            (int, int, int)[] allHandValues, int[] handSeenPerCard, Dictionary<(ulong, ulong), (ushort, ushort)> winLoseRateByBoardByHand)
        {
            Debug.Assert(BitOperations.PopCount(boardIndexMask) == Game.RIVER_BOARD_SIZE, "Board needs to have exact 5 card");
            Vector128<ulong> handKeyMask;

            int indexAllhand = 0;
            int curHandRank = 0; 
            for (int lowCard=0; lowCard < Game.DECK_SIZE - 1; lowCard++)
            {
                if ((boardIndexMask & (1UL << lowCard)) != 0)
                {
                    continue;
                }

                handKeyMask = boardKeyMask + Game.HandKeyMask(lowCard);

                for (int highCard=lowCard+1; highCard < Game.DECK_SIZE; highCard++)
                {
                    if ((boardIndexMask & (1UL << highCard)) != 0)
                    {
                        continue;
                    }
                    curHandRank = (Game.EvalHandRank(handKeyMask + Game.HandKeyMask(highCard)));
                    allHandValues[indexAllhand] = (curHandRank, lowCard, highCard);
                    indexAllhand++;
                }
            }

            allHandValues.Sort();
            // Store the count of hand seen per card to avoid
            // counting opponent hands containing one of our hole card
            Array.Clear(handSeenPerCard);


            // Loop forward to find the win rate
            int start, index, curLowCard, curHighCard;
            (ulong, ulong) curWinLoseRateDictKey;
            index = 0;
            while (index < NUM_HANDS_PER_RIVER)
            {
                // Group hands with equal values
                start = index;
                do
                {
                    curLowCard = allHandValues[index].Item2;
                    curHighCard = allHandValues[index].Item3;
                    curWinLoseRateDictKey = ToKeyMask(boardUnsuitMask, curLowCard, curHighCard);
                    winLoseRateByBoardByHand[curWinLoseRateDictKey]
                        = ((ushort)(start - handSeenPerCard[curLowCard] - handSeenPerCard[curHighCard]), 0);
                    index++;
                } while (index < NUM_HANDS_PER_RIVER && allHandValues[index].Item1 == allHandValues[index - 1].Item1);

                // update the handseen for the tied group
                for (int i=start; i < index; i++)
                {
                    handSeenPerCard[allHandValues[i].Item2]++;
                    handSeenPerCard[allHandValues[i].Item3]++;
                }
            }

            // Do the same loop backward to find the lose rate
            Array.Clear(handSeenPerCard);
            index = NUM_HANDS_PER_RIVER - 1;
            while (index >= 0)
            {
                // Group hands with equal values
                start = index;
                do
                {
                    curLowCard = allHandValues[index].Item2;
                    curHighCard = allHandValues[index].Item3;
                    curWinLoseRateDictKey = ToKeyMask(boardUnsuitMask, curLowCard, curHighCard);
                    var (winCount, _) = winLoseRateByBoardByHand[curWinLoseRateDictKey];
                    var loseCount = (ushort)(NUM_HANDS_PER_RIVER - 1 - start - handSeenPerCard[curLowCard] - handSeenPerCard[curHighCard]);
                    winLoseRateByBoardByHand[curWinLoseRateDictKey] = (winCount, loseCount);
                    // Debug builds only: one line per board and hand, about 145 million lines for the whole build
                    Logger.DebugOnlyConsoleLog($"Board: {BoardToString(boardIndexMask)}, hole: {Game.CardToString(curLowCard)} {Game.CardToString(curHighCard)}, " +
                        $"win rate: {1.0 * winCount / NUM_OPP_HANDS_PER_RIVER:F4}, lose rate: {1.0 * loseCount / NUM_OPP_HANDS_PER_RIVER:F4}");
                    index--;
                } while (index >= 0 && allHandValues[index].Item1 == allHandValues[index + 1].Item1);

                // update the handseen for the tied group
                for (int i = start; i > index; i--)
                {
                    handSeenPerCard[allHandValues[i].Item2]++;
                    handSeenPerCard[allHandValues[i].Item3]++;
                }
            }
        }
    }
}
