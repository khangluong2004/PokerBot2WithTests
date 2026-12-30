using PokerBot2.GameSpace;

namespace PokerBot2.Agents.CFR
{
    public readonly struct CFRAgentState
    {
        public double stack { get; init; }
        public int raiseCount { get; init; }
        public int lowCard { get; init; }

        public int highCard { get; init; }

        public CFRAgentState()
        {
            stack = Game.STACK;
        }
    }

    internal class CFRHeadupAgent : IAgent
    {
        // This agent has 3 actions:
        // 1. Fold
        // 2. Call
        // 3. Raise: Pot 2 times, then 3rd time is auto all-in

        // Functional style is used with an internal game state to allow for usage in training
        public static CFRAgentState ReceiveDealtCard(CFRAgentState agentState, int card1, int card2)
        {
            if (card1 < card2)
            {
                return agentState with
                {
                    lowCard = card1,
                    highCard = card2
                };
            } else
            {
                return agentState with
                {
                    lowCard = card2,
                    highCard = card1
                };
            }
        }

        public static CFRAgentState ReceiveReturn(CFRAgentState agentState, double returnAmount)
        {
            return agentState with
            {
                stack = agentState.stack + returnAmount
            };
        }

        public static ((PlayType type, double amount), CFRAgentState) Fold(CFRAgentState agentState)
        {
            return ((PlayType.Fold, 0), agentState);
        }

        public static ((PlayType type, double amount), CFRAgentState) Call(CFRAgentState agentState, GameState gameState)
        {
            // Forced all-in
            if (gameState.ToCall >= agentState.stack)
            {
                var allInAmount = agentState.stack;
                agentState = agentState with
                {
                    stack = 0
                };

                return ((PlayType.AllIn, allInAmount), agentState);
            }

            // Normal call
            agentState = agentState with
            {
                stack = agentState.stack - gameState.ToCall
            };
            return ((PlayType.Call, gameState.ToCall), agentState);
        }

        public static ((PlayType type, double amount), CFRAgentState) Raise(CFRAgentState agentState, GameState gameState)
        {
            // All-in if less money than pot, or after 2-bet
            if (gameState.Pot >= agentState.stack || agentState.raiseCount == 2)
            {
                var allInAmount = agentState.stack;
                agentState = agentState with
                {
                    stack = 0
                };
                // All-in: the whole stack goes in at once
                return ((PlayType.AllIn, allInAmount), agentState);
            }

            agentState = agentState with
            {
                stack = agentState.stack - gameState.Pot,
                raiseCount = agentState.raiseCount + 1
            };
            return ((PlayType.Raise, gameState.Pot), agentState);
        }

        // The 1-time agent implementation

        private CFRAgentState agentState;
        private int id;

        private int lowCard, highCard;

        public CFRHeadupAgent(int id)
        {
            this.id = id;
            agentState = new CFRAgentState { stack = Game.STACK };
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
            return agentState.stack;
        }

        public (PlayType type, double amount) Play(IList<int> history, Span<int> board, double toCall, double minRaise, double pot)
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
            agentState = new CFRAgentState
            {
                stack = agentState.stack + money,
                raiseCount = agentState.raiseCount
            };
        }

        public void Reset(int playerId, int position)
        {
            this.id = playerId;
            this.agentState = new CFRAgentState();
        }

        public void WitnessShowdown(ReadOnlySpan<int> board, ReadOnlySpan<(int playerId, int card1, int card2)> shownHands)
        {
            return;
        }
    }
}
