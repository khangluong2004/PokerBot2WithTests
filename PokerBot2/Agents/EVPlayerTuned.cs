using MathNet.Numerics;
using PokerBot2.GameSpace;

namespace PokerBot2.Agents
{
    internal class EVPlayerTuned : IAgent
    {
        // A slightly more "natural" EV Player, since the 
        // other EV player never raises. Details below.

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

        // Puts in the whole stack
        private (PlayType type, double amount) AllIn()
        {
            var allIn = stack;
            stack = 0;
            return (PlayType.AllIn, allIn);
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

        public (PlayType type, double amount) Play(IList<int> history, Span<int> board, double toCall, double minRaise, double pot)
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
            // EV(bet) = winRate * (pot + (bet - toCall) * (Nb-1)) + loseRate * -bet + Sum of [tieRate * ((pot + bet + (bet - toCall) * (Nb-1))/split - bet)] for all possible number of tied players
            // = winRate * (pot + bet * (Nb - 1) - toCall * (Nb - 1)) + loseRate * -bet + Sum of[tieRate * ((pot + bet * Nb - toCall * (Nb - 1)) / split - bet)]
            // = pot * (winRate + Sum of [tieRate /split]) + bet * ((Nb - 1) * winRate-loseRate +  Sum of [Nb * tieRate /split - tieRate]) + Sum of[tieRate * (-toCall * (Nb - 1)) / split)] + -toCall * (Nb - 1) * winRate
            // = pot * (winRate + Sum of [tieRate /split]) + bet * ((Nb - 1) * winRate - loseRate +  Nb * Sum of [tieRate /split] - tieRateAll) + (-toCall * (Nb - 1)) * [winRate + Sum of[tieRate * / split)]]
            // = C + bet * Bet_mult

            // Also, on a conservative side, the bot is capped at 1.5 x pot instead of all-in (to keep opponent sticky),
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
            var evCall = pot * (winRateAll + sumTieRateSplit) + toCall * betMultCall;
            var raiseCap = Math.Max((toCall + minRaise), 1.5 * pot);
            var betMultRaise = (bettingPlayers - 1) * winRateAll + bettingPlayers * sumTieRateSplit - (1 - winRateAll);
            var evRaise = pot * (winRateAll + sumTieRateSplit) + Math.Min(stack, raiseCap) * betMultRaise + -toCall * (bettingPlayers - 1) * (winRateAll + sumTieRateSplit);

            Logger.DebugOnlyConsoleLog($"Player {id} [{Game.CardToString(lowCard)}, {Game.CardToString(highCard)}]: " +
                $"evCall: {evCall}, betMult: {betMultCall}, winRateAll: {winRateAll}, loseRateAll: {loseRateAll}, " +
                $"sumTieRateSplit: {sumTieRateSplit}");

            // See if we can raise
            if (!Double.IsInfinity(minRaise) && evRaise > 0 && evRaise > evCall && betMultRaise > 0)
            {
                if (raiseCap >= stack)
                {
                    return AllIn();
                } else
                {
                    stack -= raiseCap;
                    return (PlayType.Raise, raiseCap);
                }
            }

            if (betMultCall <= 0)
            {
                if (evCall > 0)
                {
                    if (toCall >= stack)
                    {
                        return AllIn();
                    }

                    stack -= toCall;
                    return (PlayType.Call, toCall);
                }

                // Check for free
                if (toCall == 0)
                {
                    return (PlayType.Call, 0);
                }

                return (PlayType.Fold, 0);
            }
            else
            {
                throw new Exception($"betMultCall is not expected to be positive: {betMultCall}");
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
