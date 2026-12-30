using PokerBot2.Agents;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PokerBot2.GameSpace;

namespace PokerBot2
{
    public class Arena
    {
        public const int DEALER_HISTORY_STATE = 11;
        // Tolerance for comparing chip amounts, which can be fractional after split pots
        internal const double CHIP_EPSILON = 1e-9;
        // The first player dealt in is 3 seats after the dealer: the one after the blinds, with 3 or more players
        const int UNDER_THE_GUN_OFFSET = 3;

        // Game structure: 10 small blind, 20 big blind, 2500 stack per player, up to 9 players
        readonly int numPlayer;
        int dealer = 0;
        // Copied to an array, so seat lookups are not interface calls
        readonly IAgent[] agents;
        // Player ids, refreshed once per hand instead of calling GetId() for every history entry
        readonly int[] ids;
        // History, one int per entry (see "History encoding" in the README):
        // - Bet action (blind, call, raise, all-in, fold): first 4 bits for playerId, next 16 bits for the
        //   player's total bet in the current betting round (integer part, for a fold what they had already bet), next
        //   1 bit for fold or not, next 1 bit for all-in or not
        // - New street dealt: DEALER_HISTORY_STATE (playerId 11, every other bit 0)
        // - Showdown (at the end of the hand, after the last Play): 1 number with 30 bits for 5 card on board
        //   (6 bits each, board[0] first), 1 number for the pot size (integer part, decode with entry & int.MaxValue),
        //   followed by 1 number for each player: first 4 bits for playerId, next 12 bits for the 2 hole cards (6 bits
        //   each, both 0 if they folded), next 15 bits for their PnL (integer part) + PNL_OFFSET. All the showdown
        //   numbers have the top bit set (IS_SHOWDOWN_SHIFT)
        // Concrete List (not IList) so Add is not an interface call; capacity is kept across hands
        readonly List<int> history = new(256);
        // Where the parts of a history entry are. A bet action from bit 0: player id, total bet, flags
        public const int PLAYER_ID_BITS = 4;
        public const int PLAYER_ID_MASK = (1 << PLAYER_ID_BITS) - 1;
        public const int BET_SHIFT = PLAYER_ID_BITS;
        public const int BET_BITS = 16;
        public const int BET_MASK = (1 << BET_BITS) - 1;
        public const int FOLD_BIT = BET_SHIFT + BET_BITS; // 20
        public const int ALL_IN_BIT = FOLD_BIT + 1; // 21
        // Use the top bit to mark if showdown or not. Set it with |, not +: it's also the sign bit, so adding it to a
        // negative number would overflow and clear it
        public const int IS_SHOWDOWN_SHIFT = 31;
        // Bits per card in the showdown's board and player entries
        public const int CARD_BITS = 6;
        public const int CARD_MASK = (1 << CARD_BITS) - 1;
        // A player's showdown entry from bit 0: player id, 2 hole cards, PnL + PNL_OFFSET. A player can't lose more than
        // the stack they start the hand with, so the offset keeps the field positive and leaves the rest of its range for
        // wins, which can be 8 times a stack: PnLs from -2,500 to 30,267 fit. Needs every hand to start with at most
        // Game.STACK chips
        public const int PNL_SHIFT = PLAYER_ID_BITS + 2 * CARD_BITS; // 16
        public const int PNL_BITS = IS_SHOWDOWN_SHIFT - PNL_SHIFT; // 15
        public const int PNL_MASK = (1 << PNL_BITS) - 1;
        public const int PNL_OFFSET = Game.STACK;
        readonly Game game;
        // Total PnL of each seat over every hand played (seat = index in the agent list given to the constructor). One
        // entry per seat up to Game.MAX_PLAYERS, for the vector subtraction in HandleEarlyFinish
        readonly double[] totalPnL = new double[Game.MAX_PLAYERS];
        // Per-hand buffers, allocated once instead of with stackalloc: the JIT compiles a method with a stackalloc
        // straight to full optimization, without the profile (Dynamic PGO) that devirtualizes and inlines the agent
        // calls. RoundPlay and HandleShowdown are where the agents are called
        readonly int[] holeCardBuffer = new int[Game.NUM_HOLE_CARDS * Game.MAX_PLAYERS];
        readonly double[] stackBuffer = new double[Game.MAX_PLAYERS];
        readonly int[] boardBuffer = new int[Game.RIVER_BOARD_SIZE];
        readonly double[] winningBuffer = new double[Game.MAX_PLAYERS];
        readonly (int playerId, int card1, int card2)[] shownHandBuffer = new (int playerId, int card1, int card2)[Game.MAX_PLAYERS];

        // seed: fixed seed for reproducible games, null = random seed
        public Arena(int numPlayer, IList<IAgent> agents, int? seed = null)
        {
            Debug.Assert(numPlayer >= 2 && numPlayer <= Game.MAX_PLAYERS);
            Debug.Assert(agents.Count == numPlayer, "One agent per seat");
            this.numPlayer = numPlayer;
            game = new Game(numPlayer, seed);
            this.agents = [.. agents];
            ids = new int[numPlayer];
            for (int i = 0; i < numPlayer; i++)
            {
                ids[i] = this.agents[i].GetId();
            }
        }

        // Reset for a new hand: clear the history and deal from a full deck again
        // Also reset stacks (assume cash game and infinite buy-in)
        public void Reset()
        {
            history.Clear();
            game.Reset();

            for (int i = 0; i < numPlayer; i++)
            {
                agents[i].Reset(ids[i], (numPlayer - dealer + i) % numPlayer);
            }
        }

        // Total PnL of each seat over every hand played so far, in the order the agents were given to the constructor:
        // what the arena paid the seat minus what the seat bet. The arena counts it from the chips it moved, so an agent
        // that keeps its stack wrong can't change it. The span shows the live totals: copy it (ToArray) for a snapshot
        public ReadOnlySpan<double> GetPnL() => totalPnL.AsSpan(0, numPlayer);

        // Logs a seat's result for the hand, once the pot is paid: the pot winning (what the pot paid, which includes the
        // seat's own bets coming back), the stack the agent reports, the PnL of the hand and the total so far.
        // Costs nothing in Release: [Conditional] removes the calls and the evaluation of their arguments
        [Conditional("DEBUG")]
        private void DebugOnlyLogPnL(int seat, double potWinning, double pnl)
        {
            Logger.DebugOnlyConsoleLog($"Player {ids[seat]}" +
                $": Pot winning {potWinning}" +
                $": Stack {agents[seat].GetStack()}" +
                $": PnL {pnl}" +
                $": Total PnL {totalPnL[seat]}");
        }

        [Conditional("DEBUG")]
        private static void DebugOnlyLogPlay(int playerId, PlayType type, double amount, double pot)
        {
            string play = type switch
            {
                PlayType.Fold => "Fold",
                PlayType.Call => $"Call {amount}",
                PlayType.Raise => $"Raise {amount}",
                _ => $"All-In {amount}",
            };
            Logger.DebugOnlyConsoleLog($"Player {playerId}: {play}: Pot {pot}");
        }

        [Conditional("DEBUG")]
        private static void DebugOnlyLogStreet(ReadOnlySpan<int> board)
        {
            string street = board.Length == Game.FLOP_BOARD_SIZE ? "Flop" : board.Length == Game.TURN_BOARD_SIZE ? "Turn" : "River";
            var cards = new string[board.Length];
            for (int i = 0; i < board.Length; i++)
            {
                cards[i] = Game.CardToString(board[i]);
            }
            Logger.DebugOnlyConsoleLog($"{street} betting: Board = [{string.Join(", ", cards)}]");
        }

        // Next seat clockwise, without the integer division of (seat + 1) % numPlayer
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int NextSeat(int seat)
        {
            seat++;
            return seat == numPlayer ? 0 : seat;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EncodeHistoryBetState(int playerId, double bet, int isFold, int isAllIn)
        {
            return (playerId) + (((int) bet) << BET_SHIFT) + (isFold << FOLD_BIT) + (isAllIn << ALL_IN_BIT);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EncodeHistoryDealState()
        {
            return DEALER_HISTORY_STATE;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EncodeHistoryShowdownBoard(Span<int> board)
        {
            return board[0] + (board[1] << CARD_BITS) + (board[2] << (2 * CARD_BITS)) + (board[3] << (3 * CARD_BITS))
                + (board[4] << (4 * CARD_BITS)) | (1 << IS_SHOWDOWN_SHIFT);
        }

        // Decode with entry & int.MaxValue, which clears the flag
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EncodeHistoryShowdownPot(double pot)
        {
            return ((int) pot) | (1 << IS_SHOWDOWN_SHIFT);
        }

        // A player's hole cards and PnL. A player who folded doesn't show their cards: pass 0 for both, which no real hand
        // has. Decode the PnL with ((entry >> PNL_SHIFT) & PNL_MASK) - PNL_OFFSET, and the cards with
        // (entry >> PLAYER_ID_BITS) & CARD_MASK, the second one CARD_BITS further up
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EncodeHistoryShowdownPnL(int playerId, int card1, int card2, double pnl)
        {
            int storedPnL = (int) pnl + PNL_OFFSET;
            Debug.Assert(storedPnL >= 0 && storedPnL <= PNL_MASK, "The PnL doesn't fit in the history entry");
            return playerId + (card1 << PLAYER_ID_BITS) + (card2 << (PLAYER_ID_BITS + CARD_BITS)) + (storedPnL << PNL_SHIFT)
                | (1 << IS_SHOWDOWN_SHIFT);
        }

        // No need to optimized, as this is used for debugging only
        // TODO: Finish this. Prob need the full history, to distinguish between the showdown option
        public static List<string> DecodeHistoryToDisplay(List<int> history)
        {
            List<string> displayHistory = new(history.Count);
            int countShowDown = 0;
            Span<int> showdownCards = stackalloc int[5];
            foreach (var historyEntry in history){
                if (historyEntry == DEALER_HISTORY_STATE)
                {
                    displayHistory.Add("DealerTurn");
                    continue;
                }

                if (((1 << IS_SHOWDOWN_SHIFT) & historyEntry) == 0)
                {
                    // Not showdown, so betting state
                    int playerId = historyEntry & 0xF;
                    bool isFold = (historyEntry & (1 << FOLD_BIT)) != 0;
                    bool isAllIn = (historyEntry & (1 << ALL_IN_BIT)) != 0;
                    int totalBet = historyEntry & 0xFFFF0;

                    displayHistory.Add($"PlayerBetTurn| id={playerId}| isFold={isFold}| isAllIn={isAllIn}| totalBet={totalBet}");
                    continue;
                } else
                {
                    if (countShowDown == 0)
                    {
                        // First: showdown board
                        for (int i=0; i < 5; i++)
                        {
                            showdownCards[i] = (historyEntry >> (6 * i)) & (0x111111);
                        }

                        displayHistory.Add($"ShowdownBoard| " +
                            $"Cards={Game.CardToString(showdownCards[0])}," +
                            $"{Game.CardToString(showdownCards[1])}," +
                            $"{Game.CardToString(showdownCards[2])}," +
                            $"{Game.CardToString(showdownCards[3])}," +
                            $"{Game.CardToString(showdownCards[4])}");
                    } else if (countShowDown == 1)
                    {
                        // Second: pot
                        // Unset the showdown flag
                        int pot = historyEntry & (~(1 << IS_SHOWDOWN_SHIFT));
                        displayHistory.Add($"ShowdownPot| {pot}");
                    } else if (countShowDown == 2)
                    {
                        // Then: player pnl and hand
                        int playerId = historyEntry & PLAYER_ID_MASK;
                        int card1 = (historyEntry >> PLAYER_ID_BITS) & CARD_MASK;
                        int card2 = (historyEntry >> (PLAYER_ID_BITS + CARD_BITS)) & CARD_MASK;
                        int pnl = ((historyEntry >> PNL_SHIFT) & PNL_MASK) - PNL_OFFSET;
                        displayHistory.Add($"ShowdownPlayer| id={playerId}| card1={card1}| card2={card2}| pnl={pnl}");
                    }
                    countShowDown++;
                    continue;
                }
            }
            

            return displayHistory;
        }

        // The player's total bet so far in the current betting round, decoded from the history (integer part, 0 if they
        // haven't acted). A player who folded keeps the bet they had made before folding. Play already gets the exact
        // toCall and minRaise, so this is for reading the history, such as an opponent's bet
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int GetRoundBet(IList<int> history, int playerId)
        {
            for (int i = history.Count - 1; i >= 0 && history[i] != DEALER_HISTORY_STATE; i--)
            {
                if ((history[i] & PLAYER_ID_MASK) == playerId)
                {
                    return (history[i] >> BET_SHIFT) & BET_MASK;
                }
            }
            return 0;
        }

        // ------------------------------------------------------------------------------------------------------------
        // One hand as a GameState, without agents: for tree search such as CFR. Each function returns a new state and
        // leaves the one it was given as it was. RoundPlay plays every hand with the same rules.
        // ------------------------------------------------------------------------------------------------------------

        // A new hand with the blinds posted. stacks: the chips of each seat (2 to 9 seats). holeCards: 2 per seat
        // (seat 0's 2 cards, then seat 1's...). ids: the player id of each seat in the history entries, or empty for
        // 0, 1, 2... The dealer posts the small blind heads-up. The result's Phase is PlayerToAct, or DealNextStreet if
        // the blinds left nobody to act
        public static GameState NewHand(int dealer, ReadOnlySpan<double> stacks, ReadOnlySpan<int> holeCards,
            ReadOnlySpan<int> ids = default)
        {
            GameState state = default;
            state.StartHand(dealer, stacks, holeCards, ids);
            return state;
        }

        // state.CurrentPlayer plays, as IAgent.Play returns it: (PlayType.Fold, ignored), (PlayType.Call, state.ToCall)
        // (0 = check), (PlayType.Raise, state.ToCall + r) with r >= state.MinRaise, or (PlayType.AllIn, the player's
        // stack, state.GetStack(state.CurrentPlayer)). Calling or raising with the whole stack must be PlayType.AllIn.
        // historyEntry: the action's history entry, as RoundPlay writes it
        public static GameState Act(in GameState state, PlayType type, double amount, out int historyEntry)
        {
            GameState next = state;
            historyEntry = next.ApplyActionOutOfLine(type, amount);
            return next;
        }

        // When state.Phase is DealNextStreet: deals state.CardsToDeal cards from board[state.BoardCount..], so a full
        // board drawn in advance can be passed at every street. Starts the next betting round
        public static GameState DealStreet(in GameState state, ReadOnlySpan<int> board)
        {
            GameState next = state;
            next.DealStreet(board);
            return next;
        }

        // When state.Phase is Finished: what the pot pays each seat (one entry per seat, 0 for nothing)
        public static void GetWinnings(in GameState state, Span<double> winnings)
        {
            state.GetWinnings(winnings);
        }

        // When state.Phase is Finished: each seat's PnL for the hand, the winnings minus everything it bet. Heads-up the
        // two add up to 0, so pnl[0] is the utility of seat 0 and -pnl[0] that of seat 1
        public static void GetHandPnL(in GameState state, Span<double> pnl)
        {
            state.GetWinnings(pnl);
            for (int i = 0; i < state.NumPlayer; i++)
            {
                pnl[i] -= state.GetBetThisHand(i);
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // One hand with the agents
        // ------------------------------------------------------------------------------------------------------------

        public void RoundPlay()
        {
            Reset();

            // Heads-up: the dealer posts the small blind, acts first pre-flop and last post-flop
            Logger.DebugOnlyConsoleLog($"New round: dealer: position: {dealer}, id: {agents[dealer].GetId()}");
            int smallBlind = numPlayer == 2 ? dealer : NextSeat(dealer);
            int bigBlind = NextSeat(smallBlind);

            // Deal card
            Logger.DebugOnlyConsoleLog("Dealing card");
            Span<int> holeCards = holeCardBuffer;
            for (int i = 0, seat = (dealer + UNDER_THE_GUN_OFFSET) % numPlayer; i < numPlayer; i++, seat = NextSeat(seat))
            {
                int card1 = game.DealCard();
                int card2 = game.DealCard();
                holeCards[2 * seat] = card1;
                holeCards[2 * seat + 1] = card2;
                agents[seat].ReceiveDealCard(card1, card2);
            }

            Span<double> stacks = stackBuffer;
            for (int i = 0; i < numPlayer; i++)
            {
                ids[i] = agents[i].GetId();
                stacks[i] = agents[i].GetStack();
            }

            // The same rules as the static functions, but changed in place: copies are only needed to branch
            GameState state = default;
            state.StartHand(dealer, stacks[..numPlayer], holeCards[..(Game.NUM_HOLE_CARDS * numPlayer)], ids);

            // PRE-FLOP
            // Blinds: agents manage their own stack, so the blinds are charged as negative return
            Logger.DebugOnlyConsoleLog("Pre-flop betting");
            double smallBlindAmount = state.GetBetThisHand(smallBlind);
            double bigBlindAmount = state.GetBetThisHand(bigBlind);
            agents[smallBlind].ReceiveReturn(-smallBlindAmount);
            Logger.DebugOnlyConsoleLog($"Player {agents[smallBlind].GetId()}: Small blind: {smallBlindAmount}");
            agents[bigBlind].ReceiveReturn(-bigBlindAmount);
            Logger.DebugOnlyConsoleLog($"Player {agents[bigBlind].GetId()}: Big blind: {bigBlindAmount}");
            history.Add(EncodeHistoryBetState(ids[smallBlind], smallBlindAmount, 0, state.IsAllIn(smallBlind) ? 1 : 0));
            history.Add(EncodeHistoryBetState(ids[bigBlind], bigBlindAmount, 0, state.IsAllIn(bigBlind) ? 1 : 0));

            // The betting rounds and the deals, with the rules inlined here, until the hand is over
            Span<int> board = boardBuffer;
            while (state.Phase != HandPhase.Finished)
            {
                if (state.Phase == HandPhase.PlayerToAct)
                {
                    PlayTurn(ref state, board);
                }
                else
                {
                    DealNextStreet(ref state, board);
                }
            }

            if (state.Winner >= 0)
            {
                HandleEarlyFinish(in state);
            }
            else
            {
                HandleShowdown(in state);
            }
            dealer = NextSeat(dealer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PlayTurn(ref GameState state, Span<int> board)
        {
            int seat = state.CurrentPlayer;
            IAgent agent = agents[seat];
            double pot = state.Pot;
            double toCall = state.ToCall;
            var (type, amount) = agent.Play(history, board[..state.BoardCount], toCall, state.MinRaise, pot);
            DebugOnlyLogPlay(agent.GetId(), type, amount, pot);
            history.Add(state.ApplyAction(type, amount));
            // Play must subtract what it bets: the game would go on with a stack the agent doesn't have
            Debug.Assert(Math.Abs(agent.GetStack() - state.GetStack(seat)) <= CHIP_EPSILON,
                "The agent's stack doesn't match the chips the arena counted");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DealNextStreet(ref GameState state, Span<int> board)
        {
            int next = state.BoardCount + state.CardsToDeal;
            for (int i = state.BoardCount; i < next; i++)
            {
                board[i] = game.DealCard();
            }
            DebugOnlyLogStreet(board[..next]);
            history.Add(EncodeHistoryDealState());
            state.DealStreet(board);
        }

        // Everyone else folded: the winner takes the pot, and doesn't show
        private void HandleEarlyFinish(in GameState state)
        {
            int winner = state.Winner;
            double pot = state.Pot;
            Logger.DebugOnlyConsoleLog($"Finished early: winner {agents[winner].GetId()}: win {pot}");
            agents[winner].ReceiveReturn(pot);
            // Everyone loses what they bet and the winner gets the pot. totalPnL -= bets for seats 0-7 in one vector
            // subtraction (the same lane-wise subtractions as a loop), then seat 8. Seats past numPlayer bet 0
            ReadOnlySpan<double> bets = state.HandBets;
            GameState.AddSeats(ref totalPnL[0], ref MemoryMarshal.GetReference(bets), subtract: true);
            for (int i = GameState.VECTOR_LANES; i < Game.MAX_PLAYERS; i++)
            {
                totalPnL[i] -= bets[i];
            }
            totalPnL[winner] += pot;
#if DEBUG
            for (int i = 0; i < numPlayer; i++)
            {
                double potWinning = i == winner ? pot : 0;
                DebugOnlyLogPnL(i, potWinning, potWinning - state.GetBetThisHand(i));
            }
#endif
        }

        // The hands still in are shown to every agent, then the pot is paid (GameState.GetWinnings) and written to the
        // history. Internal so the tests can call it with GameState.AtShowdown
        internal void HandleShowdown(in GameState state)
        {
            Logger.DebugOnlyConsoleLog("Showdown");
            Span<double> winnings = winningBuffer;
            state.GetWinnings(winnings);

            Span<int> board = boardBuffer;
            for (int i = 0; i < Game.RIVER_BOARD_SIZE; i++)
            {
                board[i] = state.GetBoardCard(i);
            }
            Span<(int playerId, int card1, int card2)> shownHands = shownHandBuffer;
            int numShown = 0;
            for (int i = 0; i < numPlayer; i++)
            {
                var (card1, card2) = state.GetHoleCards(i);
                // Always written, and only kept if the player is still in, so there's no branch to mispredict
                shownHands[numShown] = (state.GetId(i), card1, card2);
                numShown += state.IsFolded(i) ? 0 : 1;
            }

            // As at a real table, the hands are shown before the pot is paid, and players who folded see them too, along
            // with the whole board, which they may not have seen through Play
            ReadOnlySpan<int> witnessedBoard = board;
            ReadOnlySpan<(int playerId, int card1, int card2)> witnessedHands = shownHands[..numShown];
            for (int i = 0; i < numPlayer; i++)
            {
                agents[i].WitnessShowdown(witnessedBoard, witnessedHands);
            }

            for (int i = 0; i < numPlayer; i++)
            {
                if (winnings[i] > 0)
                {
                    agents[i].ReceiveReturn(winnings[i]);
                }
            }

            history.Add(EncodeHistoryShowdownBoard(board));
            history.Add(EncodeHistoryShowdownPot(state.Pot));
            for (int i = 0; i < numPlayer; i++)
            {
                Logger.DebugOnlyConsoleLog($"Player {state.GetId(i)}" +
                    $": Hand [{Game.CardToString(state.GetHoleCards(i).card1)}, {Game.CardToString(state.GetHoleCards(i).card2)}]" +
                    $": Fold {state.IsFolded(i)}");
                double pnl = winnings[i] - state.GetBetThisHand(i);
                totalPnL[i] += pnl;
                DebugOnlyLogPnL(i, winnings[i], pnl);
                // A player who folded doesn't show their cards, but what they lost is still written
                var (card1, card2) = state.GetHoleCards(i);
                bool isFolded = state.IsFolded(i);
                history.Add(EncodeHistoryShowdownPnL(state.GetId(i), isFolded ? 0 : card1, isFolded ? 0 : card2, pnl));
            }
        }
    }
}
