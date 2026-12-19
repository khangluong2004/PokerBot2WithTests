using PokerBot2.GameSpace;

namespace PokerBot2.Agents.CFR
{
    internal class CFRHeadupAgent : IAgent
    {
        // This agent has 3 actions:
        // 1. Fold
        // 2. Call
        // 3. Raise: Pot 2 times, then 3rd time is auto all-in

        // Functional style is used with an internal game state to allow for usage in training
        public readonly struct CFRAgentState
        {
            public double stack { get; init; }
            public int raiseCount { get; init; }
        }

        public static (double, CFRAgentState) Fold(CFRAgentState agentState)
        {
            return (Game.FOLD_VALUE, agentState);
        }

        public static (double, CFRAgentState) Call(CFRAgentState agentState, GameState gameState)
        {
            return (gameState.ToCall, new CFRAgentState
            {
                stack = agentState.stack - gameState.ToCall,
                raiseCount = agentState.raiseCount
            });
        }

        public static (double, CFRAgentState) Raise(CFRAgentState agentState, GameState gameState)
        {
            if (agentState.raiseCount == 2)
            {
                return (Game.ALL_IN_VALUE, agentState);
            }

            return (gameState.Pot, new CFRAgentState
            {
                stack = agentState.stack - gameState.Pot,
                raiseCount = agentState.raiseCount + 1
            });
        }

        // The 1-time agent implementation

        private CFRAgentState agentState;
        private int id;

        private int lowCard, highCard;

        public CFRHeadupAgent(int id)
        {
            this.id = id;
            agentState.stack = Game.STACK;
        }
        public double AllIn()
        {
            var allInAmount = agentState.stack;
            a = 0;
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
