using PokerBot2.GameSpace;

namespace PokerBot2.Agents
{
    internal class EVPlayer : IAgent
    {
        private int id;
        private double stack;
        private int highCard, lowCard;
        private uint numPlayers;

        // Simple EV player, computing equity assuming winning amount is pot + bet,
        // ignoring opponent's potential actions
        public EVPlayer(int id, uint numPlayers)
        {
            this.id = id;
            stack = Game.STACK;
            numPlayers = numPlayers;

            // Prep the win-lose rate calc
            WinLoseRateExactCalculator.LoadOrBuildTables();
        }

        public double AllIn()
        {
            var allIn = stack;
            stack = 0;
            return allIn;
        }

        public (int card1, int card2) GetDealCard()
        {
            return (highCard, lowCard);
        }

        public int GetId()
        {
            return id;
        }

        public double GetStack()
        {
            return stack;
        }

        public double Play(IList<int> history, Span<int> board, double toCall, double minRaise, double pot)
        {
            var (winRateHeadup, loseRateHeadup) = WinLoseRateExactCalculator.GetWinLoseRateHeadup(board, lowCard, highCard);

            // EV(bet) = winRate * (pot + bet) + loseRate * -bet + Sum of [tieRate * (pot + bet)/split] for all possible number of tied players
            // = winRate * pot + pot * Sum of [tieRate /split] + bet * (winRate - loseRate +  Sum of [tieRate /split])
            // = C + bet * Bet_mult

            // 2 case:
            // if Bet_mult <= 0: check/call of EV is positive (to minimize bet).
            // if Bet_mult > 0: All-in (maximize bet and maximize EV)

            var winRateAll = Math.Pow(winRateHeadup, numPlayers - 1);
            var loseRateAll = 1 - Math.Pow(1 - loseRateHeadup, numPlayers - 1);
            

        }

        public void ReceiveDealCard(int card1, int card2)
        {
            if (card1 > card2)
            {
                highCard = card1; lowCard = card2;
            } else
            {
                highCard = card2; lowCard = card1;
            }
        }

        public void ReceiveReturn(double money)
        {
            stack += money;
        }

        public void Reset(int playerId, int position)
        {
            id = playerId;
        }

        public void WitnessShowdown(ReadOnlySpan<int> board, ReadOnlySpan<(int playerId, int card1, int card2)> shownHands)
        {
            return;
        }
    }
}
