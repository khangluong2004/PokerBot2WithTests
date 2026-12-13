using PokerBot2.Agents;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using PokerBot2.GameSpace;

namespace PokerBot2
{
    public class Arena
    {
        public const int DEALER_HISTORY_STATE = 11;
        // Tolerance for comparing chip amounts, which can be fractional after split pots
        const double CHIP_EPSILON = 1e-9;
        // Per-seat chip buffers are padded to 2 x Vector512<double>, so vector code can load them whole.
        // Lanes past numPlayer stay 0 in totalBet and handBet. Nothing uses what the vector code computes in them
        const int VECTOR_LANES = 8; // Vector512<double>.Count
        const int SEAT_LANES = 2 * VECTOR_LANES;
        // What RoundBet returns as the winner while more than one player is still in
        const int NO_WINNER = -1;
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
        // - Bet action (blind, call, raise, all-in, fold): first 4 bits for playerId, next 1 bit unused (always 0),
        //   next 15 bits for the player's total bet in the current betting round (integer part, 0 for a fold),
        //   next 1 bit for fold or not, next 1 bit for all-in or not
        // - New street dealt: DEALER_HISTORY_STATE (playerId 11, every other bit 0)
        // - Showdown (at the end of the hand, after the last Play): 1 number with 30 bits for 5 card on board
        //   (6 bits each, board[0] first), 1 number for the pot size (integer part), followed by numPlayers numbers
        //   for each player: first 4 bits for playerId, the rest for their PnL (integer part, signed, decode with >> 4)
        // Concrete List (not IList) so Add is not an interface call; capacity is kept across hands
        readonly List<int> history = new(256);
        // Where the parts of a history entry are. A bet action from bit 0: player id, 1 unused bit, total bet, flags
        public const int PLAYER_ID_BITS = 4;
        public const int PLAYER_ID_MASK = (1 << PLAYER_ID_BITS) - 1;
        public const int BET_SHIFT = PLAYER_ID_BITS + 1;
        public const int BET_BITS = 15;
        public const int BET_MASK = (1 << BET_BITS) - 1;
        public const int FOLD_BIT = BET_SHIFT + BET_BITS; // 20
        public const int ALL_IN_BIT = FOLD_BIT + 1; // 21
        // Bits per card in the showdown's board entry
        public const int CARD_BITS = 6;
        readonly Game game;
           // Total PnL of each seat over every hand played (seat = index in the agent list given to the constructor),
        // padded to SEAT_LANES for the vector code
        readonly double[] totalPnL = new double[SEAT_LANES];

        // seed: fixed seed for reproducible games, null = random seed
        public Arena(int numPlayer, IList<IAgent> agents, int? seed = null)
        {
            Debug.Assert(numPlayer <= Game.MAX_PLAYERS);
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
                + (board[4] << (4 * CARD_BITS));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EncodeHistoryShowdownPnL(int playerId, double pnl)
        {
            return playerId + (((int) pnl) << PLAYER_ID_BITS);
        }

        // The player's total bet so far in the current betting round, decoded from the history (integer part, 0 if they
        // haven't acted or folded). Play already gets the exact toCall and minRaise, so this is for reading the history,
        // such as an opponent's bet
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

        // Spans are passed by value (not ref Span), so the JIT can keep their pointer and length in registers
        public (double pot, int activePlayers, int numAllIn, int isFinished) RoundBet(Span<bool> isFold,
            Span<double> isAllIn,
            Span<double> totalBet,
            Span<double> handBet,
            Span<int> board,
            int numCard,
            double pot, int activePlayers,
            int numAllIn,
            double startBet, int startPlayer, double startRaise)
        {
            int curPlayer = startPlayer;
            int actionPlayer = curPlayer;

            var prevRaise = startRaise;
            var maxBet = startBet;
            double bet, toCall;

            int winner = NO_WINNER;
            var preAllInMaxBet = maxBet;
            Span<int> dealtBoard = board[..numCard];

            // A player who already acted can only raise again once betting is re-opened by a full raise.
            // Bit per seat: re-opening sets every bit in one instruction instead of filling a bool span
            uint allSeats = (1u << numPlayer) - 1;
            uint canRaise = allSeats;
            do
            {
                if (activePlayers == 1)
                {
                    break;
                }

                // The last player not all-in only acts if they still have a bet to call
                if (!isFold[curPlayer] && isAllIn[curPlayer] == 0
                    && (activePlayers - numAllIn > 1 || totalBet[curPlayer] < maxBet))
                {
                    IAgent agent = agents[curPlayer];
                    // Exact chips needed to call, and the min raise on top of it (infinite if betting not re-opened)
                    toCall = maxBet - totalBet[curPlayer];
                    bet = agent.Play(history, dealtBoard, toCall,
                        ((canRaise >> curPlayer) & 1) != 0 ? prevRaise : double.PositiveInfinity, pot);
                    Debug.Assert(bet == Game.FOLD_VALUE || bet == Game.ALL_IN_VALUE || agent.GetStack() >= 0,
                        "Can't bet more than stack");
                    if (bet == Game.FOLD_VALUE)
                    {
                        Logger.DebugOnlyConsoleLog($"Player {agent.GetId()}: Fold: Pot {pot}");
                        isFold[curPlayer] = true;
                        activePlayers--;
                        history.Add(EncodeHistoryBetState(ids[curPlayer], 0, 1, 0));
                    }
                    else if (bet == Game.ALL_IN_VALUE)
                    {
                        isAllIn[curPlayer] = agent.AllIn();
                        Logger.DebugOnlyConsoleLog($"Player {agent.GetId()}: All-In {isAllIn[curPlayer]}: Pot {pot}");
                        numAllIn++;
                        pot += isAllIn[curPlayer];

                        totalBet[curPlayer] += isAllIn[curPlayer];

                        history.Add(EncodeHistoryBetState(ids[curPlayer], (int) totalBet[curPlayer], 0, 1));

                        if (totalBet[curPlayer] > maxBet)
                        {
                            var curRaise = totalBet[curPlayer] - maxBet;
                            var curRaiseBeforeAllIn = totalBet[curPlayer] - preAllInMaxBet;
                            // Everyone has to respond to the extra amount, even for a short all-in
                            actionPlayer = curPlayer;
                            if (curRaise >= prevRaise)
                            {
                                prevRaise = curRaise;
                                preAllInMaxBet = totalBet[curPlayer];
                                canRaise = allSeats;
                            } else if (curRaiseBeforeAllIn >= prevRaise)
                            {
                                // Re-open betting if multiple short all-in reaches above full raise
                                // Min raise stays the same
                                preAllInMaxBet = totalBet[curPlayer];
                                canRaise = allSeats;
                            }

                            maxBet = totalBet[curPlayer];
                        }
                    }
                    // Compare with the exact toCall the agent got: recomputing totalBet + bet > maxBet can round
                    // a call 1 ulp above maxBet once amounts are fractional, and turn it into a raise
                    else if (bet > toCall)
                    {
                        Debug.Assert(((canRaise >> curPlayer) & 1) != 0, "Betting not re-opened, can only call or fold");
                        // toCall + minRaise can round 1 ulp below the min raise with fractional amounts
                        Debug.Assert(bet - toCall >= prevRaise - CHIP_EPSILON, "Need to raise minimum prev raise");
                        Logger.DebugOnlyConsoleLog($"Player {agent.GetId()}: Raise {bet}: Pot {pot}");
                        pot += bet;
                        totalBet[curPlayer] += bet;
                        prevRaise = totalBet[curPlayer] - maxBet;
                        maxBet = totalBet[curPlayer];
                        preAllInMaxBet = maxBet;
                        actionPlayer = curPlayer;
                        canRaise = allSeats;
                        history.Add(EncodeHistoryBetState(ids[curPlayer], totalBet[curPlayer], 0, 0));
                    }
                    else
                    {
                        // Call (check if nothing to call)
                        Debug.Assert(bet == toCall, "Must fold if bet less");
                        Logger.DebugOnlyConsoleLog($"Player {agent.GetId()}: Call {bet}: Pot {pot}");
                        pot += bet;
                        // Set exactly to avoid floating point drift from maxBet
                        totalBet[curPlayer] = maxBet;
                        history.Add(EncodeHistoryBetState(ids[curPlayer], totalBet[curPlayer], 0, 0));
                    }

                    // Agents must declare ALL_IN_VALUE when betting their whole stack (no runtime check, for speed)
                    Debug.Assert(bet == Game.FOLD_VALUE || bet == Game.ALL_IN_VALUE || agent.GetStack() > 0,
                        "Betting the whole stack must be declared as all-in");
                    canRaise &= ~(1u << curPlayer);
                }

                curPlayer = NextSeat(curPlayer);
            } while (curPlayer != actionPlayer);

            if (activePlayers == 1)
            {
                for (int i = 0; i < numPlayer; i++)
                {
                    if (!isFold[i])
                    {
                        winner = i;
                        break;
                    }
                }
            }

            // 2 vector adds for all seats when the buffers are padded (as RoundPlay allocates them)
            if (Vector512.IsHardwareAccelerated && handBet.Length >= SEAT_LANES && totalBet.Length >= SEAT_LANES)
            {
                ref double hand = ref MemoryMarshal.GetReference(handBet);
                ref double round = ref MemoryMarshal.GetReference(totalBet);
                (Vector512.LoadUnsafe(ref hand) + Vector512.LoadUnsafe(ref round)).StoreUnsafe(ref hand);
                (Vector512.LoadUnsafe(ref hand, VECTOR_LANES) + Vector512.LoadUnsafe(ref round, VECTOR_LANES)).StoreUnsafe(ref hand, VECTOR_LANES);
            }
            else
            {
                for (int i = 0; i < numPlayer; i++)
                {
                    handBet[i] += totalBet[i];
                }
            }

            return (pot, activePlayers, numAllIn, winner);
        }

        // Splitting pot: each player is entitled to at most what they bet, from every player.
        // Only needed at showdown, so it's computed once per hand instead of after every betting round
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ComputeEntitledPot(Span<double> entitledPot, Span<double> handBet, double pot, int numAllIn)
        {
            if (numAllIn == 0)
            {
                // If no all in, then everyone still in has the same pot
                entitledPot.Fill(pot);
                return;
            }

            // Use the bets over the whole hand.
            if (Vector512.IsHardwareAccelerated)
            {
                // All seats at once: lane i adds min(handBet[i], handBet[j]) for each j, in the same order as the
                // scalar loop, so the sums are identical. Padding lanes are 0 and stay 0 (min(0, x) = 0)
                Debug.Assert(handBet.Length >= SEAT_LANES && entitledPot.Length >= SEAT_LANES);
                ref double bets = ref MemoryMarshal.GetReference(handBet);
                var betLo = Vector512.LoadUnsafe(ref bets);
                var betHi = Vector512.LoadUnsafe(ref bets, VECTOR_LANES);
                var entitledLo = Vector512<double>.Zero;
                var entitledHi = Vector512<double>.Zero;
                for (int j = 0; j < numPlayer; j++)
                {
                    var bet = Vector512.Create(Unsafe.Add(ref bets, j));
                    // vminpd: amounts are never NaN or -0, so the IEEE handling of Math.Min isn't needed
                    entitledLo += Vector512.MinNative(betLo, bet);
                    entitledHi += Vector512.MinNative(betHi, bet);
                }
                ref double dst = ref MemoryMarshal.GetReference(entitledPot);
                entitledLo.StoreUnsafe(ref dst);
                entitledHi.StoreUnsafe(ref dst, VECTOR_LANES);
                return;
            }

            for (int i = 0; i < numPlayer; i++)
            {
                double entitled = 0;
                for (int j = 0; j < numPlayer; j++)
                {
                    entitled += Math.Min(handBet[i], handBet[j]);
                }
                entitledPot[i] = entitled;
            }
        }

        public void HandleShowdown(Span<int> board,
            Span<bool> isFold,
            Span<double> entitledPot,
            Span<double> handBet,
            double pot)
        {
            Logger.DebugOnlyConsoleLog("Showdown");
            int finalPot = (int) pot;
            // PnL of each player: what they won minus what they bet over the hand
            Span<double> pnl = stackalloc double[numPlayer];

            // Table-based evaluation (Game.EvalHandRank). The board's key and mask (one vector) are computed once, and
            // each player only adds their 2 hole cards
            var boardKeyMask = Game.HandKeyMask(board);
            Span<int> handRanks = stackalloc int[numPlayer];
            Span<(int playerId, int card1, int card2)> shownHands = stackalloc (int playerId, int card1, int card2)[numPlayer];
            int numShown = 0;
            // Bit per seat still in the hand (not folded)
            uint inHand = 0;
            int card1, card2;
            for (int i=0; i < numPlayer; i++)
            {
                pnl[i] = -handBet[i];
                (card1, card2) = agents[i].GetDealCard();
                handRanks[i] = Game.EvalHandRank(boardKeyMask + Game.HandKeyMask(card1) + Game.HandKeyMask(card2));
                inHand |= (isFold[i] ? 0u : 1u) << i;
                // Always written, and only kept if the player is still in, so there's no branch to mispredict
                shownHands[numShown] = (ids[i], card1, card2);
                numShown += isFold[i] ? 0 : 1;
            }

            // As at a real table, the hands are shown before the pot is paid, and players who folded see them too, along
            // with the whole board, which they may not have seen through Play
            ReadOnlySpan<int> witnessedBoard = board;
            ReadOnlySpan<(int playerId, int card1, int card2)> witnessedHands = shownHands[..numShown];
            for (int i = 0; i < numPlayer; i++)
            {
                agents[i].WitnessShowdown(witnessedBoard, witnessedHands);
            }

            // No sort: take the best hand still in, pay it, and only look further down for the side pots it isn't
            // entitled to. Usually a single pass. Sorting all 9 hands cost about 80 ns of mispredicted branches.
            // Entitled pot already paid out to better hands
            double paidLevel = 0;
            int best;
            uint tie;
            int seat;
            // pot > CHIP_EPSILON to ignore any rounding errors, folded players never win
            while (inHand != 0 && pot > CHIP_EPSILON)
            {
                // Iterate the set bits: tzcnt gives the lowest seat, seats & (seats - 1) clears it
                best = -1;
                for (uint seats = inHand; seats != 0; seats &= seats - 1)
                {
                    best = Math.Max(best, handRanks[BitOperations.TrailingZeroCount(seats)]);
                }
                tie = 0;
                for (uint seats = inHand; seats != 0; seats &= seats - 1)
                {
                    seat = BitOperations.TrailingZeroCount(seats);
                    tie |= (handRanks[seat] == best ? 1u : 0u) << seat;
                }
                inHand &= ~tie;

                // More than one bit set: split pot
                if ((tie & (tie - 1)) != 0)
                {
                    pot = PaySplit(tie, entitledPot, pnl, pot, ref paidLevel);
                    continue;
                }
                seat = BitOperations.TrailingZeroCount(tie);
                double entitled = entitledPot[seat];
                if (entitled > paidLevel)
                {
                    double share = entitled - paidLevel;
                    agents[seat].ReceiveReturn(share);
                    pnl[seat] += share;
                    pot -= share;
                    paidLevel = entitled;
                }
            }

            history.Add(EncodeHistoryShowdownBoard(board));
            history.Add(finalPot);
            for (int i = 0; i < numPlayer; i++)
            {
                Logger.DebugOnlyConsoleLog($"Player {ids[i]}" +
                    $": Hand [{Game.CardToString(agents[i].GetDealCard().card1)}, {Game.CardToString(agents[i].GetDealCard().card2)}]" +
                    $": Fold {isFold[i]}");
                totalPnL[i] += pnl[i];
                DebugOnlyLogPnL(i, pnl[i] + handBet[i], pnl[i]);
                history.Add(EncodeHistoryShowdownPnL(ids[i], pnl[i]));
            }
        }

        // Tied best hands (bit per seat in tie). Going through them by increasing entitled pot, each side pot slice
        // above what was already paid is split among the tied players entitled to it. Returns the pot left
        [MethodImpl(MethodImplOptions.NoInlining)]
        private double PaySplit(uint tie, Span<double> entitledPot, Span<double> pnl, double pot, ref double paidLevel)
        {
            // Insertion sort of the tied seats by entitled pot (at most 9)
            Span<int> order = stackalloc int[numPlayer];
            int numTie = 0;
            for (uint seats = tie; seats != 0; seats &= seats - 1)
            {
                int seat = BitOperations.TrailingZeroCount(seats);
                int j = numTie++ - 1;
                while (j >= 0 && entitledPot[order[j]] > entitledPot[seat])
                {
                    order[j + 1] = order[j];
                    j--;
                }
                order[j + 1] = seat;
            }

            double entitledShare = 0;
            double tieLevel = paidLevel;
            double entitled;
            for (int i = 0; i < numTie; i++)
            {
                // IMPORTANT: This engine doesn't give a fuck about odd chips, since too complicated for no
                // reason. So we'll allow fractional betting and stack size.
                entitled = entitledPot[order[i]];
                if (entitled > tieLevel)
                {
                    entitledShare += (entitled - tieLevel) / (numTie - i);
                    tieLevel = entitled;
                }
                if (entitledShare > 0)
                {
                    agents[order[i]].ReceiveReturn(entitledShare);
                    pnl[order[i]] += entitledShare;
                }
            }
            pot -= tieLevel - paidLevel;
            paidLevel = tieLevel;
            return pot;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        // handBet: what each seat bet over the whole hand
        public void HandleEarlyFinish(int winner, double pot, Span<double> handBet)
        {
            Logger.DebugOnlyConsoleLog($"Finished early: winner {agents[winner].GetId()}: win {pot}");
            agents[winner].ReceiveReturn(pot);
            // Everyone loses what they bet and the winner gets the pot: 2 vector subtracts for all seats when handBet is
            // padded (as RoundPlay allocates it). Padding lanes are 0 and stay 0
            if (Vector512.IsHardwareAccelerated && handBet.Length >= SEAT_LANES)
            {
                ref double total = ref MemoryMarshal.GetArrayDataReference(totalPnL);
                ref double bets = ref MemoryMarshal.GetReference(handBet);
                (Vector512.LoadUnsafe(ref total) - Vector512.LoadUnsafe(ref bets)).StoreUnsafe(ref total);
                (Vector512.LoadUnsafe(ref total, VECTOR_LANES) - Vector512.LoadUnsafe(ref bets, VECTOR_LANES)).StoreUnsafe(ref total, VECTOR_LANES);
            }
            else
            {
                for (int i = 0; i < numPlayer; i++)
                {
                    totalPnL[i] -= handBet[i];
                }
            }
            totalPnL[winner] += pot;
#if DEBUG
            for (int i = 0; i < numPlayer; i++)
            {
                double potWinning = i == winner ? pot : 0;
                DebugOnlyLogPnL(i, potWinning, potWinning - handBet[i]);
            }
#endif
            dealer = NextSeat(dealer);
        }

        public void RoundPlay()
        {
            Reset();

            // Heads-up: the dealer posts the small blind, acts first pre-flop and last post-flop
            Logger.DebugOnlyConsoleLog($"New round: dealer: position: {dealer}, id: {agents[dealer].GetId()}");
            int smallBlind = numPlayer == 2 ? dealer : NextSeat(dealer);
            int bigBlind = NextSeat(smallBlind);

            // Deal card
            Logger.DebugOnlyConsoleLog("Dealing card");
            for (int i = 0, seat = (dealer + UNDER_THE_GUN_OFFSET) % numPlayer; i < numPlayer; i++, seat = NextSeat(seat)) {
                agents[seat].ReceiveDealCard(game.DealCard(), game.DealCard());
            }

            for (int i = 0; i < numPlayer; i++)
            {
                ids[i] = agents[i].GetId();
                Debug.Assert(agents[i].GetStack() > 0, "Players with no chips can't be dealt in");
            }

            Span<bool> isFold = stackalloc bool[numPlayer];
            Span<double> isAllIn = stackalloc double[numPlayer]; // Stored the all-in amount
            // Chip buffers padded to SEAT_LANES for the vector code
            Span<double> entitledPot = stackalloc double[SEAT_LANES]; // Stored the pot entitled by each player
            Span<double> totalBet = stackalloc double[SEAT_LANES]; // Stored the bet of each player in the current round
            Span<double> handBet = stackalloc double[SEAT_LANES]; // Stored the bet of each player over the whole hand
            int activePlayers = numPlayer;
            int numAllIn = 0;

            // A player who can't cover the blind posts the whole stack and is all-in
            double smallBlindStack = agents[smallBlind].GetStack();
            double bigBlindStack = agents[bigBlind].GetStack();
            double smallBlindAmount = Math.Min(smallBlindStack, Game.SMALL_BLIND);
            double bigBlindAmount = Math.Min(bigBlindStack, Game.BIG_BLIND);
            int smallBlindAllIn = smallBlindAmount == smallBlindStack ? 1 : 0;
            int bigBlindAllIn = bigBlindAmount == bigBlindStack ? 1 : 0;

            Span<int> board = stackalloc int[Game.RIVER_BOARD_SIZE];
            double pot = smallBlindAmount + bigBlindAmount;
            int isFinished = NO_WINNER;

            // PRE-FLOP
            // Blinds: agents manage their own stack, so the blinds are charged as negative return
            Logger.DebugOnlyConsoleLog("Pre-flop betting");
            agents[smallBlind].ReceiveReturn(-smallBlindAmount);
            Logger.DebugOnlyConsoleLog($"Player {agents[smallBlind].GetId()}: Small blind: {smallBlindAmount}");
            agents[bigBlind].ReceiveReturn(-bigBlindAmount);
            Logger.DebugOnlyConsoleLog($"Player {agents[bigBlind].GetId()}: Big blind: {bigBlindAmount}");
            totalBet[smallBlind] = smallBlindAmount;
            totalBet[bigBlind] = bigBlindAmount;
            if (smallBlindAllIn == 1)
            {
                isAllIn[smallBlind] = smallBlindAmount;
                numAllIn++;
            }
            if (bigBlindAllIn == 1)
            {
                isAllIn[bigBlind] = bigBlindAmount;
                numAllIn++;
            }
            history.Add(EncodeHistoryBetState(ids[smallBlind], smallBlindAmount, 0, smallBlindAllIn));
            history.Add(EncodeHistoryBetState(ids[bigBlind], bigBlindAmount, 0, bigBlindAllIn));

            // Bet
            (pot, activePlayers, numAllIn, isFinished) = RoundBet(isFold, isAllIn, totalBet, handBet, board,
                Game.PREFLOP_BOARD_SIZE, pot, activePlayers, numAllIn, bigBlindAmount, NextSeat(bigBlind), bigBlindAmount - smallBlindAmount);

            if (isFinished != NO_WINNER) {
                HandleEarlyFinish(isFinished, pot, handBet);
                return;
            }

            // FLOP
            // Deal
            board[0] = game.DealCard();
            board[1] = game.DealCard();
            board[2] = game.DealCard();
            Logger.DebugOnlyConsoleLog($"Flop betting: " +
                $"Board = [{Game.CardToString(board[0])}, {Game.CardToString(board[1])}, {Game.CardToString(board[2])}]");
            history.Add(EncodeHistoryDealState());

            // Bet
            totalBet.Clear();
            (pot, activePlayers, numAllIn, isFinished) = RoundBet(isFold, isAllIn, totalBet, handBet, board,
                Game.FLOP_BOARD_SIZE, pot, activePlayers, numAllIn, 0, NextSeat(dealer), Game.BIG_BLIND);

            if (isFinished != NO_WINNER)
            {
                HandleEarlyFinish(isFinished, pot, handBet);
                return;
            }

            // TURN
            // Deal
            board[3] = game.DealCard();
            Logger.DebugOnlyConsoleLog($"Turn betting: " +
                $"Board = [{Game.CardToString(board[0])}, {Game.CardToString(board[1])}, {Game.CardToString(board[2])}, {Game.CardToString(board[3])}]");
            history.Add(EncodeHistoryDealState());

            // Bet
            totalBet.Clear();
            (pot, activePlayers, numAllIn, isFinished) = RoundBet(isFold, isAllIn, totalBet, handBet, board,
                Game.TURN_BOARD_SIZE, pot, activePlayers, numAllIn, 0, NextSeat(dealer), Game.BIG_BLIND);

            if (isFinished != NO_WINNER)
            {
                HandleEarlyFinish(isFinished, pot, handBet);
                return;
            }

            // RIVER
            // Deal
            board[4] = game.DealCard();
            Logger.DebugOnlyConsoleLog($"River betting: " +
                $"Board = [{Game.CardToString(board[0])}, {Game.CardToString(board[1])}, " +
                $"{Game.CardToString(board[2])}, {Game.CardToString(board[3])}, " +
                $"{Game.CardToString(board[4])}]");
            history.Add(EncodeHistoryDealState());

            // Bet
            totalBet.Clear();
            (pot, activePlayers, numAllIn, isFinished) = RoundBet(isFold, isAllIn, totalBet, handBet, board,
                Game.RIVER_BOARD_SIZE, pot, activePlayers, numAllIn, 0, NextSeat(dealer), Game.BIG_BLIND);

            if (isFinished != NO_WINNER)
            {
                HandleEarlyFinish(isFinished, pot, handBet);
                return;
            }

            ComputeEntitledPot(entitledPot, handBet, pot, numAllIn);
            HandleShowdown(board, isFold, entitledPot, handBet, pot);
            dealer = NextSeat(dealer);
        }
    }
}
