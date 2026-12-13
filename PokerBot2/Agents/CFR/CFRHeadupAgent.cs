using PokerBot2.GameSpace;

namespace PokerBot2.Agents.CFR
{
    internal class CFRHeadupAgent : IAgent
    {
        private double stack;
        private int id;

        private int lowCard, highCard;

        public CFRHeadupAgent(int id)
        {
            this.id = id;
            stack = Game.STACK;
        }
        public double AllIn()
        {
            var allInAmount = stack;
            stack = 0;
            return allInAmount;
        }

        public (int card1, int card2) GetDealCard()
        {
            return (lowCard, highCard);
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
            throw new NotImplementedException();
        }

        public void ReceiveDealCard(int card1, int card2)
        {
            if (card1 < card2)
            {
                lowCard = card1; highCard = card2;
            } else
            {
                lowCard = card2; highCard = card1;
            }
        }

        public void ReceiveReturn(double money)
        {
            stack += money;
        }

        public void Reset(int playerId, int position)
        {
            this.id = playerId;
        }

        public void WitnessShowdown(ReadOnlySpan<int> board, ReadOnlySpan<(int playerId, int card1, int card2)> shownHands)
        {
            return;
        }
    }
}
