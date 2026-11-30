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
        public const ushort NUM_OPP_HANDS_PER_RIVER = NUM_HANDS_PER_RIVER - (2 * 45 + 1); // Ignore all combo of opp. hand containing our own hole card
        internal static Dictionary<(ulong, ulong), (ushort, ushort)> winLoseRateByBoardByHand;

        private static void SaveWinLoseRateByBoardByHand(string path)
        {
            using var file = File.Create(path);
            using var binaryWriter = new BinaryWriter(file);

            foreach (var entry in winLoseRateByBoardByHand)
            {
                binaryWriter.Write(entry.Key.Item1);
                binaryWriter.Write(entry.Key.Item2);
                binaryWriter.Write(entry.Value.Item1);
                binaryWriter.Write(entry.Value.Item2);
            }
        }

        private static void LoadWinLoseRateByBoardByHand(string path)
        {
            using var file = File.OpenRead(path);
            using var binaryReader = new BinaryReader(file);
            (ulong, ulong) key;

            while (file.Position < file.Length)
            {
                key = (binaryReader.ReadUInt64(), binaryReader.ReadUInt64());
                winLoseRateByBoardByHand[key] = (binaryReader.ReadUInt16(), binaryReader.ReadUInt16());
            }
        }

        public const string WINLOSERATE_FILE = "WinLoseRate.bin";
        static WinLoseRateExactCalculator()
        {
            string path = Path.Combine(AppContext.BaseDirectory, WINLOSERATE_FILE);
            winLoseRateByBoardByHand = new(6_009_159); // 52C7 = 133_784_560, but if the specific suit is ignored, then only 6_009_159 slots needed
            if (File.Exists(path)) {
                LoadWinLoseRateByBoardByHand(path);
            } else
            {
                // Malloc all the temp big arrays and reuse
                (int, int, int)[] allHandValues = new (int, int, int)[NUM_HANDS_PER_RIVER];
                BuildWinLoseRateByBoardByHand(0, -1, 0, 0, Game.EmptyHandKeyMask(), winLoseRateByBoardByHand, allHandValues);
                SaveWinLoseRateByBoardByHand(path);
            }
            
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong SuitMaskBoard(Span<int> board)
        {
            Debug.Assert(board.Length == 5, "Board must have exactly 5 cards");
            ulong suitMask = 0;
            foreach (var card in board) {
                suitMask |= Game.ToCardMask(card);
            }
            return suitMask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SortAscend<T>(ref T var1, ref T var2) 
            where T: IComparable
        {
            if (var1.CompareTo(var2) > 0)
            {
                (var1, var2) = (var2, var1);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void FastSort4Elems<T>(ref T var1, ref T var2,  ref T var3, ref T var4)
            where T : IComparable
        {
            SortAscend(ref var1, ref var2); SortAscend(ref var3, ref var4);
            SortAscend(ref var1, ref var3); SortAscend(ref var2, ref var4);
            SortAscend(ref var2, ref var3);
        }

        internal static ulong SuitMaskToUnsuitMask(ulong suitMask)
        {
            var k1 = suitMask & 0xFFFF;
            var k2 = (suitMask >> 16) & 0xFFFF;
            var k3 = (suitMask >> 32) & 0xFFFF;
            var k4 = (suitMask >> 48) & 0xFFFF;

            FastSort4Elems(ref k1, ref k2, ref k3, ref k4);

            return (k1 << 48) | (k2 << 32) | (k3 << 16) | (k4);
        }

        // Use the key for the dictionary being: the suit mask for the 7-card (the 5 card on board,
        // and the 2 hole cards), sorted to only care about the relevant suit
        internal static (ulong, ulong) ToKeyMask(Span<int> board, int lowCard, int highCard)
        {
            var keyMask = SuitMaskBoard(board);
            var holeMask = Game.ToCardMask(lowCard) | Game.ToCardMask(highCard);
            var k1 = (keyMask & 0xFFFF, holeMask & 0xFFFF);
            var k2 = ((keyMask >> 16) & 0xFFFF, (holeMask >> 16) & 0xFFFF);
            var k3 = ((keyMask >> 32) & 0xFFFF, (holeMask >> 32) & 0xFFFF);
            var k4 = ((keyMask >> 48) & 0xFFFF, (holeMask >> 48) & 0xFFFF);

            FastSort4Elems(ref k1, ref k2, ref k3, ref k4);
            var unSuitBoardMask = (k1.Item1 << 48) | (k2.Item1 << 32) | (k3.Item1 << 16) | (k4.Item1);
            var unSuitHoleMask = (k1.Item2 << 48) | (k2.Item2 << 32) | (k3.Item2 << 16) | (k4.Item2);
            return (unSuitBoardMask, unSuitHoleMask);
        }

        // Find the win-rate of (card1, card2) against 1 opponent, on a 5-card board
        public static (double, double) GetWinLoseRateHeadup(Span<int> board, int lowCard, int highCard)
        {
            Debug.Assert(board.Length == 5, "Board must have exactly 5 cards");
            var (numLower, numHigher) = winLoseRateByBoardByHand[ToKeyMask(board, lowCard, highCard)];
            return (1.0 * numLower/ NUM_OPP_HANDS_PER_RIVER, 1.0 * numHigher / NUM_OPP_HANDS_PER_RIVER);
        }

        // Backtrack through all possible boards and fill the dicitonary at the leaves.
        // boardKeyMask is the key used to retrieve the ranks.
        internal static void BuildWinLoseRateByBoardByHand(int numCard, int lastCard,
            ulong boardSuitMask,
            ulong boardIndexMask, 
            Vector128<ulong> boardKeyMask,
            Dictionary<(ulong, ulong), (ushort, ushort)> winLoseRateByBoardByHand,
            (int, int, int)[] allHandValues)
        {
            if (numCard == 5)
            {
                if (boardSuitMask == SuitMaskToUnsuitMask(boardSuitMask))
                {
                    BuildWinLoseRateHeadupPerBoard(boardSuitMask, boardIndexMask, boardKeyMask,
                        allHandValues, winLoseRateByBoardByHand);
                }
                return;
            }

            for (int nextCard=lastCard+1; nextCard < 52; nextCard++)
            {
                var nextCardKey = Game.HandKeyMask(nextCard);
                var nextCardMask = Game.ToCardMask(nextCard);

                // Move down
                boardSuitMask |= nextCardMask;
                boardIndexMask |= 1UL << nextCard;
                boardKeyMask += nextCardKey;
                BuildWinLoseRateByBoardByHand(numCard + 1, nextCard, boardSuitMask, boardIndexMask, boardKeyMask, 
                    winLoseRateByBoardByHand, allHandValues);

                // Backtrack
                boardSuitMask &= ~nextCardMask;
                boardIndexMask &= ~(1UL << nextCard);
                boardKeyMask -= nextCardKey;
            }
        }

        // Create a board index 
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int PerBoardHandKey(int lowCard, int highCard) => 51 * lowCard + highCard;
        internal static void BuildWinLoseRateHeadupPerBoard(ulong boardUnsuitMask, ulong boardIndexMask, Vector128<ulong> boardKeyMask, 
            (int, int, int)[] allHandValues, Dictionary<(ulong, ulong), (ushort, ushort)> winLoseRateByBoardByHand)
        {
            Debug.Assert(BitOperations.PopCount(boardIndexMask) == 5, "Board needs to have exact 5 card");
            Vector128<ulong> handKeyMask;

            int indexAllhand = 0;
            int curHandRank = 0; 
            for (int lowCard=0; lowCard < 51; lowCard++)
            {
                if ((boardIndexMask & (1UL << lowCard)) != 0)
                {
                    continue;
                }

                handKeyMask = boardKeyMask + Game.HandKeyMask(lowCard);

                for (int highCard=lowCard+1; highCard < 52; highCard++)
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
            int[] handSeenPerCard = new int[52];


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
                    curWinLoseRateDictKey = (boardUnsuitMask, Game.ToCardMask(curLowCard) | Game.ToCardMask(curHighCard));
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
                    curWinLoseRateDictKey = (boardUnsuitMask, Game.ToCardMask(curLowCard) | Game.ToCardMask(curHighCard));
                    var (winRate, _) = winLoseRateByBoardByHand[curWinLoseRateDictKey];
                    winLoseRateByBoardByHand[curWinLoseRateDictKey]
                        = (winRate, (ushort)(NUM_HANDS_PER_RIVER - 1 - start - handSeenPerCard[curLowCard] - handSeenPerCard[curHighCard]));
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
