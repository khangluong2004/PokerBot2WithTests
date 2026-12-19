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

            throw new NotImplementedException();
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

        // Player 1 is always a dealer
        private const int SHOWDOWN_MASK = 1 << 4;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsTerminal(int historyNode)
        {
            return (historyNode & SHOWDOWN_MASK) != 0;
        }

        private const int SHOWDOWN_SIGN_POS = 5;
        private const int SHOWDOWN_SIGN_MASK = 1 << SHOWDOWN_SIGN_POS;
        private const int SHOWDOWN_AMOUNT_POS = 6;
        private const int SHOWDOWN_AMOUNT_MASK = 0xFFF << SHOWDOWN_AMOUNT_POS;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double UtilPlayer1(int historyNode)
        {
            return ((((historyNode & SHOWDOWN_SIGN_MASK) >> (SHOWDOWN_SIGN_POS - 1)) - 1) 
                * (historyNode & SHOWDOWN_AMOUNT_MASK)) >> SHOWDOWN_AMOUNT_POS;
        }

        private const int DEALER_POS = 2;
        private const int DEALER_MASK = 1 << DEALER_POS;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsChanceNode(int historyNode)
        {
            return (historyNode & DEALER_MASK) == 0;
        }


        // Pre-select all the random dealt card, and player hands
        public static double CFR(
            List<int> history, 
            Span<int> board, 
            (int, int) player1Hand, (int, int) player2Hand, 
            GameState gameState,
            Dictionary<int, double[]> curStrategy,
            double cfProb1, double cfProb2)
        {
            // Terminal and chance node will be handled at the end
            if (IsChanceNode(history[^1])) // chance node, so dealer turn
            {
                // Deals the next street from the pre-selected board: 0 -> 3, 3 -> 4, 4 -> 5 cards,
                // and starts its betting round with both players
                gameState = Arena.DealStreet(in gameState, board);
            }

            int expectedUtil, utilFold, utilCall, utilRaise;
            // Iterate through the set of action for 2 players
            // Fold action
            if (gameState.CurrentPlayer == 0)
            {

            }


            return 0;
        }
    }
}
