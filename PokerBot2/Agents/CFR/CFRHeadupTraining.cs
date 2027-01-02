using PokerBot2.Agents.CFR.Definitions;
using PokerBot2.GameSpace;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PokerBot2.Agents.CFR
{
    internal static class CFRHeadupTraining
    {
        const int NUM_PLAYERS = 2;
        const string path = "CFRHeadupRandom.bin";

        private static void CacheTrainingData(Dictionary<InformationSet, double[]> cumStrategy)
        {
            string path = Path.Combine(AppContext.BaseDirectory, CFRHeadupTraining.path);
            using var file = File.Create(path);
            using var writer = new BinaryWriter(file);
            foreach (var (key, val) in cumStrategy)
            {
                key.Write(writer);
                writer.Write(MemoryMarshal.AsBytes(val.AsSpan()));
            }
        }

        private static void LoadTrainingData(Dictionary<InformationSet, double[]> cumStrategy)
        {
            string path = Path.Combine(AppContext.BaseDirectory, CFRHeadupTraining.path);
            using var file = File.OpenRead(path);
            using var reader = new BinaryReader(file);
            while (file.Position < file.Length)
            {
                var key = InformationSet.Read(reader);
                double[] value = new double[ActionSet.NUM_ACTIONS];
                reader.ReadExactly(MemoryMarshal.AsBytes(value.AsSpan()));
                cumStrategy[key] = value;
            }
        }

        // Used mostly for test run 
        public static Dictionary<InformationSet, double[]> TrainCFRHeadupSingleHand(int numIteration,
            double resetFrac,
            Span<int> board,
            int player0Card1, int player0Card2,
            int player1Card1, int player1Card2)
        {
            Debug.Assert(0 <= resetFrac && resetFrac <= 1, $"Invalid range of resetFrac: {resetFrac}. Should be 0 to 1");

            // All of these dict maps InfoSet -> sth
            Dictionary<InformationSet, double[]> cumRegret = new();
            Dictionary<InformationSet, double[]> cumStrategy = new();
            Dictionary<InformationSet, double[]> curStrategy = new();

            // Same history encoding as the Arena
            List<int> history = new(30);
            GameState gameState = default;
            CFRAgentState player0State = new();
            CFRAgentState player1State = new();
            bool midwayReset = false;
            for (int i = 0; i < numIteration; i++)
            {
                history.Clear();
                // Reset the cumStrategy and cumRegret after resetFrac
                // to reduce the erroneous regret from initial iterations
                // when strategy is random initialized
                if (i == (int) (numIteration * resetFrac))
                {
                    cumRegret.Clear();
                    cumStrategy.Clear();
                    midwayReset = true;
                }
                PrepDealBlindCFR(history, board,
                    player0Card1, player0Card2,
                    player1Card1, player1Card2,
                    gameState, player0State, player1State,
                    cumRegret, cumStrategy, curStrategy, midwayReset);
                midwayReset = false;
            }

            return cumStrategy;
        }

        public static Dictionary<InformationSet, double[]> TrainCFRHeadupRandom(int numIteration)
        {
            // All of these dict maps InfoSet -> sth
            Dictionary<InformationSet, double[]> cumRegret = new();
            Dictionary<InformationSet, double[]> cumStrategy = new();
            Dictionary<InformationSet, double[]> curStrategy = new();

            // Drawing random cards for training
            Game game = new Game(NUM_PLAYERS, seed: 2605);
            // Same history encoding as the Arena
            List<int> history = new(30);
            GameState gameState = default;
            CFRAgentState player0State = new();
            CFRAgentState player1State = new();
            Span<int> board = stackalloc int[5];
            int player0Card1, player0Card2;
            int player1Card1, player1Card2;
            for (int i=0; i < numIteration; i++)
            {
                game.Reset();
                history.Clear();
                for (int j=0; j < 5; j++)
                {
                    board[j] = game.DealCard();
                }

                player0Card1 = game.DealCard();
                player0Card2 = game.DealCard();
                player1Card1 = game.DealCard();
                player1Card2 = game.DealCard();

                PrepDealBlindCFR(history, board,
                    player0Card1, player0Card2,
                    player1Card1, player1Card2,
                    gameState, player0State, player1State,
                    cumRegret, cumStrategy, curStrategy, false);
            }

            return cumStrategy;
        }

        public static void PrepDealBlindCFR(List<int> history,
            Span<int> board,
            int player0Card1, int player0Card2,
            int player1Card1, int player1Card2,
            GameState gameState,
            CFRAgentState player0State, 
            CFRAgentState player1State,
            Dictionary<InformationSet, double[]> cumRegret,
            Dictionary<InformationSet, double[]> cumStrategy,
            Dictionary<InformationSet, double[]> curStrategy,
            bool midwayReset)
        {
            player0State = CFRHeadupAgent.ReceiveDealtCard(player0State, player0Card1, player0Card2);
            player1State = CFRHeadupAgent.ReceiveDealtCard(player1State, player1Card1, player1Card2);

            // Handle blinds
            gameState.StartHand(0, [Game.STACK, Game.STACK],
                [player0Card1, player0Card2, player1Card1, player1Card2],
                [0, 1]);

            double smallBlindAmount = gameState.GetBetThisHand(0);
            double bigBlindAmount = gameState.GetBetThisHand(1);

            var player0StatePostBlind = CFRHeadupAgent.ReceiveReturn(player0State, -smallBlindAmount);
            var player1StatePostBlind = CFRHeadupAgent.ReceiveReturn(player1State, -bigBlindAmount);
            history.Add(Arena.EncodeHistoryBetState(0, smallBlindAmount, 0, 0));
            history.Add(Arena.EncodeHistoryBetState(1, bigBlindAmount, 0, 0));
            CFR(history, board, gameState, player0StatePostBlind, player1StatePostBlind, curStrategy, cumRegret,
                cumStrategy, 1, 1, midwayReset);
        }


        public static double[] GetOrAddUniformDefault(Dictionary<InformationSet, double[]> curStrategy, InformationSet infoset)
        {
            ref var strategy = ref CollectionsMarshal.GetValueRefOrAddDefault(curStrategy, infoset, out var exists);
            if (!exists)
            {
                strategy = new double[ActionSet.NUM_ACTIONS];
                Array.Fill(strategy, 1.0/ActionSet.NUM_ACTIONS);
            }

            return strategy!;
        }

        public static double[] GetOrAddZeroDefault(Dictionary<InformationSet, double[]> infosetDict, InformationSet infoset)
        {
            ref var strategy = ref CollectionsMarshal.GetValueRefOrAddDefault(infosetDict, infoset, out var exists);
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
            Dictionary<InformationSet, double[]> curStrategy,
            Dictionary<InformationSet, double[]> cumRegret,
            Dictionary<InformationSet, double[]> cumStrategy,
            double cfProb1, double cfProb2,
            bool midwayReset)
        {
            if (gameState.Phase == HandPhase.DealNextStreet) // chance node, so dealer turn
            {
                // Deals the next street from the pre-selected board: 0 -> 3, 3 -> 4, 4 -> 5 cards,
                // and starts its betting round with both players
                gameState = Arena.DealStreet(in gameState, board);
                history.Add(Arena.EncodeHistoryDealState());
                var util = CFR(history, board, gameState, agentState1, agentState2,
                    curStrategy, cumRegret, cumStrategy, cfProb1, cfProb2, midwayReset);
                // Backtrack history
                history.RemoveAt(history.Count - 1);
                return util;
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
            InformationSet infoset;
            if (gameState.CurrentPlayer == 0)
            {
                infoset = new InformationSet(history, board[..gameState.BoardCount],
                    agentState1.lowCard, agentState1.highCard);
            } else
            {
                infoset = new InformationSet(history, board[..gameState.BoardCount],
                    agentState2.lowCard, agentState2.highCard);
            }

            // Get the curStrategy
            var strategy = GetOrAddUniformDefault(curStrategy, infoset);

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
                    cfProb2, midwayReset);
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
                    cfProb2 * strategy[(int)Definitions.Action.FOLD], midwayReset);
                // backtrack
                history.RemoveAt(history.Count - 1);
            }

            // Call action:
            // Need to deal with after processing, 
            // since it can be either call or forced all-in
            if (gameState.CurrentPlayer == 0)
            {
                var ((playTypeCall, callAmount), callAgentState1) = CFRHeadupAgent.Call(agentState1, gameState);
                GameState callGameState = Arena.Act(in gameState, playTypeCall, callAmount, out var historyCallEntry);
                history.Add(historyCallEntry);
                utilCall = CFR(history, board,
                    callGameState, callAgentState1, agentState2,
                    curStrategy, cumRegret, cumStrategy,
                    cfProb1 * strategy[(int)Definitions.Action.CALL],
                    cfProb2, midwayReset);
                // backtrack
                history.RemoveAt(history.Count - 1);
            }
            else
            {
                var ((playTypeCall, callAmount), callAgentState2) = CFRHeadupAgent.Call(agentState2, gameState);
                GameState callGameState = Arena.Act(in gameState, playTypeCall, callAmount, out var historyCallEntry);
                history.Add(historyCallEntry);
                utilCall = -CFR(history, board,
                    callGameState, agentState1, callAgentState2,
                    curStrategy, cumRegret, cumStrategy,
                    cfProb1,
                    cfProb2 * strategy[(int)Definitions.Action.CALL], midwayReset);
                // backtrack
                history.RemoveAt(history.Count - 1);
            }

            // Raise action:
            // Special branch to prevent re-raise if opponent already all-in
            if (gameState.GetStack((gameState.CurrentPlayer + 1) % 2) == 0) {
                utilRaise = utilCall;
            }
            else if (gameState.CurrentPlayer == 0)
            {
                var ((raiseType, raiseAmount), raiseAgentState1) = CFRHeadupAgent.Raise(agentState1, gameState);
                var raiseGameState = Arena.Act(in gameState, raiseType, raiseAmount, out var historyRaiseEntry);
                history.Add(historyRaiseEntry);
                utilRaise = CFR(history, board,
                    raiseGameState, raiseAgentState1, agentState2,
                    curStrategy, cumRegret, cumStrategy,
                    cfProb1 * strategy[(int)Definitions.Action.POT_RAISE_OR_ALLIN],
                    cfProb2, midwayReset);
                // backtrack
                history.RemoveAt(history.Count - 1);
            }
            else
            {
                var ((raiseType, raiseAmount), raiseAgentState2) = CFRHeadupAgent.Raise(agentState2, gameState);
                var raiseGameState = Arena.Act(in gameState, raiseType, raiseAmount, out var historyRaiseEntry);
                history.Add(historyRaiseEntry);
                utilRaise = -CFR(history, board,
                    raiseGameState, agentState1, raiseAgentState2,
                    curStrategy, cumRegret, cumStrategy,
                    cfProb1,
                    cfProb2 * strategy[(int)Definitions.Action.POT_RAISE_OR_ALLIN], midwayReset);
                // backtrack
                history.RemoveAt(history.Count - 1);
            }

            // Find expected util
            expectedUtil = utilFold * strategy[(int)Definitions.Action.FOLD]
                + utilCall * strategy[(int)Definitions.Action.CALL]
                + utilRaise * strategy[(int)Definitions.Action.POT_RAISE_OR_ALLIN];

            // Update regret and cumulative strategy
            var cumRegretInfoset = GetOrAddZeroDefault(cumRegret, infoset);
            var cumStrategyInfoset = GetOrAddZeroDefault(cumStrategy, infoset);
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
                // Keep the strategy as is after midway reset, if the regret are somehow all 0
                if (!midwayReset)
                {
                    // Uniformly distribute the prob between the least negative action
                    double maxRegret = double.MinValue;
                    double count = 0;
                    for (int i = 0; i < cumRegretInfoset.Length; i++)
                    {
                        if (cumRegretInfoset[i] > maxRegret)
                        {
                            maxRegret = cumRegretInfoset[i];
                            count = 1;
                        } else if (cumRegretInfoset[i] == maxRegret)
                        {
                            count++;
                        }
                    }

                    for (int i = 0; i < strategy.Length; i++)
                    {
                        if (cumRegretInfoset[i] == maxRegret)
                        {
                            strategy[i] = 1.0 / count;
                        } else
                        {
                            strategy[i] = 0;
                        }
                    }
                }
            }
            
            // Return the player0's util, so need to flip the sign
            // if on player1 node
            return gameState.CurrentPlayer == 0? expectedUtil: -expectedUtil;
        }
    }
}
