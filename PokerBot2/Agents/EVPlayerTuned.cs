using MathNet.Numerics;
using MathNet.Numerics.Distributions;
using PokerBot2.GameSpace;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace PokerBot2.Agents
{
    internal class EVPlayerTuned : IAgent
    {
        // A slightly more "natural" EV Player, since the 
        // other EV player never raises.

        private int id;
        private double stack;
        private int highCard, lowCard;
        private uint numPlayers;
        private uint activePlayers, bettingPlayers;
        private int historyPointer;

        public EVPlayerTuned(int id, uint numPlayers)
        {
            this.id = id;
            stack = Game.STACK;
            this.numPlayers = numPlayers;
            activePlayers = numPlayers;
            bettingPlayers = numPlayers;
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
            for (int i = historyPointer; i < history.Count; i++)
            {
                if ((history[i] & (1 << Arena.FOLD_BIT)) != 0)
                {
                    activePlayers--;
                    bettingPlayers--;
                } else if ((history[i] & (1 << Arena.ALL_IN_BIT)) != 0)
                {
                    bettingPlayers--;
                }
            }

            historyPointer = history.Count;
        }

        public double Play(IList<int> history, Span<int> board, double toCall, double minRaise, double pot)
        {
            ProcessHistory(history);
            var (winRateHeadup, loseRateHeadup) = WinLoseRateExactCalculator.GetWinLoseRateHeadup(board, lowCard, highCard);

            // EV without considering raising (by setting winning amount = pot only)
            // EV(bet) = winRate * pot + loseRate * -bet + Sum of [tieRate * ((pot + bet)/split - bet)] for all possible number of tied players
            // = pot * (winRate + Sum of [tieRate /split]) + bet * (-loseRate +  Sum of [tieRate /split - tieRate])
            // = pot * (winRate + Sum of [tieRate /split]) + bet * (-loseRate +  Sum of [tieRate /split] - tieRateAll)
            // = C + bet * Bet_mult

            // 2 case:
            // if Bet_mult <= 0: check/call of EV is positive (to minimize bet).
            // if Bet_mult > 0 (never happen :0): All-in (maximize bet and maximize EV)

            // Assume the opponent is "sticky" and will always call our raise, then:
            // Nb = number of betting player
            // EV(bet) = winRate * (pot + bet) + loseRate * -bet + Sum of [tieRate * ((pot + bet + (bet - toCall) * (Nb-1))/split - bet)] for all possible number of tied players
            // = winRate * (pot + bet) + loseRate * -bet + Sum of[tieRate * ((pot + bet * Nb - toCall * (Nb - 1)) / split - bet)]
            // = pot * (winRate + Sum of [tieRate /split]) + bet * (winRate-loseRate +  Sum of [Nb * tieRate /split - tieRate]) + Sum of[tieRate * (-toCall * (Nb - 1)) / split)]
            // = pot * (winRate + Sum of [tieRate /split]) + bet * (winRate - loseRate +  Nb * Sum of [tieRate /split] - tieRateAll) + (-toCall * (Nb - 1)) * Sum of[tieRate * / split)]
            // = C + bet * Bet_mult

            // Also, on a conservative side, the bot is capped at 3 x pot instead of all-in,
            // and won't raise unless its betMultRaise is positive (and evRaise > evCall).


            var winRateAll = Math.Pow(winRateHeadup, activePlayers - 1);
            var loseRateAll = 1 - Math.Pow(1 - loseRateHeadup, activePlayers - 1);

            var tieRateHeadup = 1 - winRateHeadup - loseRateHeadup;
            // Store Sum of [tieRate /split] across all possible split (by 1, 2, ..., n players)
            double sumTieRateSplit = 0;
            int N = (int)activePlayers;
            for (int i = 1; i < N; i++)
            {
                sumTieRateSplit += Combinatorics.Combinations(N - 1, i)
                    * Math.Pow(tieRateHeadup, i)
                    * Math.Pow(winRateHeadup, N - 1 - i)
                    * 1 / (i + 1);
            }

            var betMultCall = sumTieRateSplit - (1 - winRateAll); // simplified sumTieRateSplit - (1 - winRateAll - loseRateAll) - loseRateAll
            var betMultRaise = winRateAll + bettingPlayers * sumTieRateSplit - (1 - winRateAll);
            var evCall = pot * (winRateAll + sumTieRateSplit) + toCall * betMultCall;
            var raiseCap = Math.Max((toCall + minRaise), 3 * pot);
            var evRaise = pot * (winRateAll + sumTieRateSplit) + Math.Min(stack, raiseCap) * betMultCall + -toCall * (bettingPlayers - 1) * sumTieRateSplit;

            Logger.DebugOnlyConsoleLog($"Player {id} [{Game.CardToString(lowCard)}, {Game.CardToString(highCard)}]: " +
                $"evCall: {evCall}, betMult: {betMultCall}, winRateAll: {winRateAll}, loseRateAll: {loseRateAll}, " +
                $"sumTieRateSplit: {sumTieRateSplit}");

            // See if we can raise
            if (evRaise > evCall && betMultRaise > 0)
            {
                if (raiseCap >= stack)
                {
                    return Game.ALL_IN_VALUE;
                } else
                {
                    return raiseCap;
                }
            }

            if (betMultCall <= 0)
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
            }
            else
            {
                throw new Exception($"betMultCall is not expected to be negative: {betMultCall}");
            }
        }

        public void ReceiveDealCard(int card1, int card2)
        {
            if (card1 > card2)
            {
                highCard = card1; lowCard = card2;
            }
            else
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
            activePlayers = bettingPlayers = numPlayers;
            historyPointer = 0;
        }

        public void WitnessShowdown(ReadOnlySpan<int> board, ReadOnlySpan<(int playerId, int card1, int card2)> shownHands)
        {
            return;
        }
    }
}
