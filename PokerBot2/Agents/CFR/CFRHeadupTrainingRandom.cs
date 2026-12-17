using System.Runtime.CompilerServices;

namespace PokerBot2.Agents.CFR
{
    internal static class CFRHeadupTrainingRandom
    {
        public static Dictionary<int, double[]> TrainCFRHeadupRandom(int numIteration)
        {
            // All of these dict maps InfoSet -> sth
            Dictionary<int, double[]> cumRegret = new();
            Dictionary<int, double[]> cumStrategy = new();
            Dictionary<int, double[]> curStrategy = new();

        }

        // history encoding:
        // 1st bit: Player 1 or 2
        // 2nd bit: Dealer or not
        // 3rd bit: showdown or not
        // 4th bit: fold or not
        // If player history: 5-17: bet amount.
        // If dealer: increase the curCardBoard
        // If showdown: 
        // 5th bit: Player 1 gain or loss
        // 6-18: Gain/loss amount of player 1 (* -1 to get player 2 utility, since it's headup)

        private const int SHOWDOWN_MASK = 1 << 4;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsTerminal(int historyNode)
        {
            return (historyNode & SHOWDOWN_MASK) != 0;
        }

        private const int SHOWDOWN_SIGN_POS = 5;
        private const int SHOWDOWN_SIGN_MASK = 1 << SHOWDOWN_SIGN_POS;
        private const int SHOWDOWN_AMOUNT_MASK = 0xFFF << 6;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double UtilPlayer1(int historyNode)
        {
            return ((historyNode & SHOWDOWN_SIGN_MASK) >> (SHOWDOWN_SIGN_POS - 1) - 3) * (historyNode & SHOWDOWN_AMOUNT_MASK);
        }

        public static double CFR(List<int> history, 
            Span<int> board, 
            (int, int) player1Hand, (int, int) player2Hand, 
            int curBoardCard,
            double cfProb1, double cfProb2)
        {
            if (IsTerminal(history[^1]))
            {
                return UtilPlayer1(history[^1]);
            }

            return 0;
        }
    }
}
