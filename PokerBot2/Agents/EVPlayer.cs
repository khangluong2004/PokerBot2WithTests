using MathNet.Numerics;
using MathNet.Numerics.Distributions;
using PokerBot2.GameSpace;
using System.Diagnostics;

namespace PokerBot2.Agents
{
    internal class EVPlayer : IAgent
    {
        private int id;
        private double stack;
        private int highCard, lowCard;
        private uint numPlayers;
        private uint activePlayers;
        private int historyPointer;

        public EVPlayer(int id, uint numPlayers)
        {
            this.id = id;
            stack = Game.STACK;
            this.numPlayers = numPlayers;
            activePlayers = numPlayers;
            historyPointer = 0;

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

        private void ProcessHistory(IList<int> history)
        {
            for (int i=historyPointer; i < history.Count; i++)
            {
                if ((history[i] & (1 << Arena.FOLD_BIT)) != 0 )
                {
                    activePlayers--;
                }
            }

            historyPointer = history.Count;
        }

        public double Play(IList<int> history, Span<int> board, double toCall, double minRaise, double pot)
        {
            ProcessHistory(history);
            var (winRateHeadup, loseRateHeadup) = WinLoseRateExactCalculator.GetWinLoseRateHeadup(board, lowCard, highCard);

            // EV(bet) = winRate * pot + loseRate * -bet + Sum of [tieRate * ((pot + bet)/split - bet)] for all possible number of tied players
            // = pot * (winRate + Sum of [tieRate /split]) + bet * (-loseRate +  Sum of [tieRate /split - tieRate])
            // = pot * (winRate + Sum of [tieRate /split]) + bet * (-loseRate +  Sum of [tieRate /split] - tieRateAll)
            // = C + bet * Bet_mult

            // 2 case:
            // if Bet_mult <= 0: check/call of EV is positive (to minimize bet).
            // if Bet_mult > 0 (never happen :0): All-in (maximize bet and maximize EV)

            var winRateAll = Math.Pow(winRateHeadup, activePlayers - 1);
            var loseRateAll = 1 - Math.Pow(1 - loseRateHeadup, activePlayers - 1);

            var tieRateHeadup = 1 - winRateHeadup - loseRateHeadup;
            // Store Sum of [tieRate /split] across all possible split (by 1, 2, ..., n players)
            double sumTieRateSplit = 0;
            int N = (int) activePlayers;
            for (int i=1; i < N; i++)
            {
                sumTieRateSplit += Combinatorics.Combinations(N - 1, i)
                    * Math.Pow(tieRateHeadup, i)
                    * Math.Pow(winRateHeadup, N - 1 - i) 
                    * 1/(i + 1);
            }

            var betMult = sumTieRateSplit - (1 - winRateAll); // simplified sumTieRateSplit - (1 - winRateAll - loseRateAll) - loseRateAll
            var evCall = pot * (winRateAll + sumTieRateSplit) + toCall * betMult;

            Logger.DebugOnlyConsoleLog($"Player {id} [{Game.CardToString(lowCard)}, {Game.CardToString(highCard)}]: " +
                $"evCall: {evCall}, betMult: {betMult}, winRateAll: {winRateAll}, loseRateAll: {loseRateAll}, " +
                $"sumTieRateSplit: {sumTieRateSplit}");

            if (betMult <= 0)
            {
                if (evCall > 0)
                {
                    if (toCall >= stack)
                    {
                        return Game.ALL_IN_VALUE;
                    }

                    stack -= toCall;
                    return toCall;
                }

                // Check for free
                if (toCall == 0)
                {
                    return 0;
                }

                return Game.FOLD_VALUE;
            } else
            {
                // Unreachable with this EV calc
                return Game.ALL_IN_VALUE;
            }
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
            stack = Game.STACK;
            activePlayers = numPlayers;
            historyPointer = 0;
        }

        public void WitnessShowdown(ReadOnlySpan<int> board, ReadOnlySpan<(int playerId, int card1, int card2)> shownHands)
        {
            return;
        }
    }
}
