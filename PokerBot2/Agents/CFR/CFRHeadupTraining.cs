using PokerBot2.Agents.CFR.Definitions;
using PokerBot2.GameSpace;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PokerBot2.Agents.CFR
{
    internal static class CFRHeadupTraining
    {
        const int NUM_PLAYERS = 2;
        public static Dictionary<int, double[]> TrainCFRHeadupRandom(int numIteration)
        {
            // All of these dict maps InfoSet -> sth
            Dictionary<int, double[]> cumRegret = new();
            Dictionary<int, double[]> cumStrategy = new();
            Dictionary<int, double[]> curStrategy = new();

            // Drawing random cards for training
            Game game = new Game(NUM_PLAYERS, seed: 2605);
            List<int> history = new(30);
            GameState gameState = default;
            CFRAgentState player0State = default;
            CFRAgentState player1State = default;
            Span<int> board = stackalloc int[5];
            int player0Card1, player0Card2;
            int player1Card1, player1Card2;
            for (int i=0; i < numIteration; i++)
            {
                game.Reset();
                for (int j=0; j < 5; j++)
                {
                    board[j] = game.DealCard();
                }

                player0Card1 = game.DealCard();
                player0Card2 = game.DealCard();
                player1Card1 = game.DealCard();
                player1Card2 = game.DealCard();

                player0State = CFRHeadupAgent.ReceiveDealtCard(player0State, player0Card1, player0Card2);
                player1State = CFRHeadupAgent.ReceiveDealtCard(player1State, player1Card1, player1Card2);

                // Handle blinds
                gameState.StartHand(0, [Game.STACK, Game.STACK],
                    [player0Card1, player0Card2, player1Card1, player1Card2],
                    [0, 1]);

                double smallBlindAmount = gameState.GetBetThisHand(0);
                double bigBlindAmount = gameState.GetBetThisHand(1);

                player0State = CFRHeadupAgent.ReceiveReturn(player0State, -smallBlindAmount);
                player1State = CFRHeadupAgent.ReceiveReturn(player1State, -bigBlindAmount);
                history.Add(Arena.EncodeHistoryBetState(0, smallBlindAmount, 0, 0));
                history.Add(Arena.EncodeHistoryBetState(1, bigBlindAmount, 0, 0));
                CFR(history, board, gameState, player0State, player1State, curStrategy, cumRegret,
                    cumStrategy, 1, 1);
            }

            return cumStrategy;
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

        public static double[] GetOrAddUniformDefault(Dictionary<int, double[]> curStrategy, int infosetHash)
        {
            ref var strategy = ref CollectionsMarshal.GetValueRefOrAddDefault(curStrategy, infosetHash, out var exists);
            if (!exists)
            {
                strategy = new double[ActionSet.NUM_ACTIONS];
                Array.Fill(strategy, 1.0/ActionSet.NUM_ACTIONS);
            }

            return strategy!;
        }

        public static double[] GetOrAddZeroDefault(Dictionary<int, double[]> infosetDict, int infosetHash)
        {
            ref var strategy = ref CollectionsMarshal.GetValueRefOrAddDefault(infosetDict, infosetHash, out var exists);
            if (!exists)
            {
                strategy = new double[ActionSet.NUM_ACTIONS];
            }

            return strategy!;
        }

        // Pre-select all the random dealt card, and player hands
        // cfrProb1 = counter-factual probability for player 1
        // = probability of reaching this node, assuming
        // all of player2's action has probabilty 1
        public static double CFR(
            List<int> history,
            ReadOnlySpan<int> board,
            GameState gameState,
            CFRAgentState agentState1,
            CFRAgentState agentState2,
            Dictionary<int, double[]> curStrategy,
            Dictionary<int, double[]> cumRegret,
            Dictionary<int, double[]> cumStrategy,
            double cfProb1, double cfProb2)
        {
            if (gameState.Phase == HandPhase.DealNextStreet) // chance node, so dealer turn
            {
                // Deals the next street from the pre-selected board: 0 -> 3, 3 -> 4, 4 -> 5 cards,
                // and starts its betting round with both players
                gameState = Arena.DealStreet(in gameState, board);
            }
            else if (gameState.Phase == HandPhase.Finished)
            {
                Span<double> pnl = stackalloc double[2];
                Arena.GetHandPnL(in gameState, pnl);
                return pnl[0];
            }

            // Iterate through the set of action for 2 players.
            // Compute the utils. For player 0, util = recursive CFR (since we pick player's 0 pnl for leaf node)
            // For player 1, since it's 0-sum game, util = -1 * recursive CFR.
            double expectedUtil, utilFold, utilCall, utilRaise;
            int infosetHash;
            if (gameState.CurrentPlayer == 0)
            {
                infosetHash = InformationSet.GetHash(history, board, gameState.BoardCount,
                    agentState1.lowCard, agentState1.highCard);
            } else
            {
                infosetHash = InformationSet.GetHash(history, board, gameState.BoardCount,
                    agentState2.lowCard, agentState2.highCard);
            }

            var strategy = GetOrAddUniformDefault(curStrategy, infosetHash);

            // Fold action:
            GameState foldGameState = Arena.Act(in gameState, PlayType.Fold, 0, out var historyFoldEntry);
            if (gameState.CurrentPlayer == 0)
            {
                var foldAgentState1 = CFRHeadupAgent.Fold(agentState1).Item2;

                history.Add(historyFoldEntry);
                utilFold = CFR(history, board, 
                    foldGameState, foldAgentState1, agentState2, 
                    curStrategy, cumRegret, cumStrategy,
                    cfProb1 * strategy[(int) Definitions.Action.FOLD],
                    cfProb2);
                // backtrack
                history.RemoveAt(history.Count - 1);
            } else
            {
                var foldAgentState2 = CFRHeadupAgent.Fold(agentState2).Item2;

                history.Add(historyFoldEntry);
                utilFold = -CFR(history, board,
                    foldGameState, agentState1, foldAgentState2,
                    curStrategy, cumRegret, cumStrategy,
                    cfProb1,
                    cfProb2 * strategy[(int)Definitions.Action.FOLD]);
                // backtrack
                history.RemoveAt(history.Count - 1);
            }

            // Call action:
            GameState callGameState = Arena.Act(in gameState, PlayType.Call, gameState.ToCall, out var historyCallEntry);
            if (gameState.CurrentPlayer == 0)
            {
                var callAgentState1 = CFRHeadupAgent.Call(agentState1, gameState).Item2;

                history.Add(historyCallEntry);
                utilCall = CFR(history, board,
                    callGameState, callAgentState1, agentState2,
                    curStrategy, cumRegret, cumStrategy,
                    cfProb1 * strategy[(int)Definitions.Action.CALL],
                    cfProb2);
                // backtrack
                history.RemoveAt(history.Count - 1);
            }
            else
            {
                var callAgentState2 = CFRHeadupAgent.Call(agentState2, gameState).Item2;

                history.Add(historyCallEntry);
                utilCall = -CFR(history, board,
                    callGameState, agentState1, callAgentState2,
                    curStrategy, cumRegret, cumStrategy,
                    cfProb1,
                    cfProb2 * strategy[(int)Definitions.Action.CALL]);
                // backtrack
                history.RemoveAt(history.Count - 1);
            }

            // Raise action:
            if (gameState.CurrentPlayer == 0)
            {
                var ((_, raiseAmount), raiseAgentState1) = CFRHeadupAgent.Call(agentState1, gameState);
                var raiseGameState = Arena.Act(in gameState, PlayType.Raise, raiseAmount, out var historyRaiseEntry);
                history.Add(historyRaiseEntry);
                utilRaise = CFR(history, board,
                    raiseGameState, raiseAgentState1, agentState2,
                    curStrategy, cumRegret, cumStrategy,
                    cfProb1 * strategy[(int)Definitions.Action.POT_RAISE_OR_ALLIN],
                    cfProb2);
                // backtrack
                history.RemoveAt(history.Count - 1);
            }
            else
            {
                var ((_, raiseAmount), raiseAgentState2) = CFRHeadupAgent.Call(agentState2, gameState);
                var raiseGameState = Arena.Act(in gameState, PlayType.Raise, raiseAmount, out var historyRaiseEntry);
                history.Add(historyRaiseEntry);
                utilRaise = -CFR(history, board,
                    raiseGameState, agentState1, raiseAgentState2,
                    curStrategy, cumRegret, cumStrategy,
                    cfProb1,
                    cfProb2 * strategy[(int)Definitions.Action.POT_RAISE_OR_ALLIN]);
                // backtrack
                history.RemoveAt(history.Count - 1);
            }

            // Find expected util
            expectedUtil = utilFold * strategy[(int)Definitions.Action.FOLD]
                + utilCall * strategy[(int)Definitions.Action.CALL]
                + utilRaise * strategy[(int)Definitions.Action.POT_RAISE_OR_ALLIN];

            // Update regret and cumulative strategy
            var cumRegretInfoset = GetOrAddZeroDefault(cumRegret, infosetHash);
            var cumStrategyInfoset = GetOrAddZeroDefault(cumStrategy, infosetHash);
            double cfProbCurPlayer, cfProdRestPlayers;
            if (gameState.CurrentPlayer == 0)
            {
                cfProbCurPlayer = cfProb1;
                cfProdRestPlayers = cfProb2;
            } else
            {
                cfProbCurPlayer = cfProb2;
                cfProdRestPlayers = cfProb1;
            }

            cumRegretInfoset[(int)Definitions.Action.FOLD] += (utilFold - expectedUtil) * cfProdRestPlayers;
            cumRegretInfoset[(int)Definitions.Action.CALL] += (utilCall - expectedUtil) * cfProdRestPlayers;
            cumRegretInfoset[(int)Definitions.Action.POT_RAISE_OR_ALLIN] += (utilRaise - expectedUtil) * cfProdRestPlayers;

            cumStrategyInfoset[(int)Definitions.Action.FOLD] += strategy[(int)Definitions.Action.FOLD] * cfProbCurPlayer;
            cumStrategyInfoset[(int)Definitions.Action.CALL] += strategy[(int)Definitions.Action.CALL] * cfProbCurPlayer;
            cumStrategyInfoset[(int)Definitions.Action.POT_RAISE_OR_ALLIN] += strategy[(int)Definitions.Action.POT_RAISE_OR_ALLIN] * cfProbCurPlayer;

            // Update the current strategy based on cumRegret
            double sumCumRegret = 0;
            for (int i=0; i < cumRegretInfoset.Length; i++)
            {
                sumCumRegret += Math.Max(0, cumRegretInfoset[i]);
            }

            if (sumCumRegret > 0)
            {
                for (int i = 0; i < strategy.Length; i++)
                {
                    strategy[i] = Math.Max(0, cumRegretInfoset[i]) / sumCumRegret;
                }
            } else
            {
                Array.Fill(strategy, 1.0 / ActionSet.NUM_ACTIONS);
            }
            

            return expectedUtil;
        }
    }
}
