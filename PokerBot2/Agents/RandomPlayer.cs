using PokerBot2.GameSpace;

namespace PokerBot2.Agents
{
    internal class RandomPlayer(int id) : IAgent
    {
        private double stack = Game.STACK;
        private int highCard;
        private int lowCard;
        private int id = id;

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

        public (PlayType type, double amount) Play(IList<int> history, Span<int> board, double toCall, double minRaise, double pot)
        {
            var action = Random.Shared.Next(3);
            switch (action) {
                case 0: return (PlayType.Fold, 0);
                case 1: 
                    {
                        if (toCall >= stack)
                        {
                            return AllIn();
                        } else
                        {
                            stack -= toCall;
                            return (PlayType.Call, toCall);
                        }
                    }
                case 2:
                    {
                        var raise = toCall +  Math.Max(pot, minRaise);
                        if (raise >= stack)
                        {
                            return AllIn();
                        } else
                        {
                            stack -= raise;
                            return (PlayType.Raise, raise);
                        }
                    }
            }

            throw new ArithmeticException("Random picks invalid value");
        }

        // Puts in the whole stack
        private (PlayType type, double amount) AllIn()
        {
            var allIn = stack;
            stack = 0;
            return (PlayType.AllIn, allIn);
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
        }

        public void WitnessShowdown(ReadOnlySpan<int> board, ReadOnlySpan<(int playerId, int card1, int card2)> shownHands)
        {
            return;
        }
    }
}
