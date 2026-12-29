using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using PokerBot2.Agents;
using PokerBot2.GameSpace;

namespace PokerBot2
{
    // What has to happen next in a hand (GameState.Phase)
    public enum HandPhase : byte
    {
        // GameState.CurrentPlayer has to act: Arena.Act
        PlayerToAct,
        // The betting round is over and the next street has to be dealt: Arena.DealStreet. The chance node of a tree search
        DealNextStreet,
        // The hand is over, because everyone else folded (GameState.Winner) or at the showdown: Arena.GetWinnings
        Finished,
    }

    // One hand at one point in time: the chips, who has folded or is all-in, whose turn it is, and the cards.
    // Its users can't change it: Arena.NewHand, Act and DealStreet return a new GameState and leave the one they were
    // given as it was, so a tree search (CFR) can keep each node's state and branch from it. Arena.RoundPlay plays every
    // hand with these same rules, changing its own local state in place so that it doesn't pay for the copies.
    // About 300 bytes, so a copy is a few vector moves. Pass it with `in` to avoid copies: every read-only member is
    // marked readonly, so the compiler makes no defensive copy either.
    public struct GameState
    {
        [InlineArray(Game.MAX_PLAYERS)]
        private struct SeatChips
        {
            private double element;
        }

        [InlineArray(Game.MAX_PLAYERS)]
        private struct SeatBytes
        {
            private byte element;
        }

        [InlineArray(Game.MAX_PLAYERS * Game.NUM_HOLE_CARDS)]
        private struct HoleCardBytes
        {
            private byte element;
        }

        [InlineArray(Game.RIVER_BOARD_SIZE)]
        private struct BoardBytes
        {
            private byte element;
        }

        // winner while nobody has won because everyone else folded
        private const byte NO_SEAT = byte.MaxValue;
        // Vector512<double>.Count. AddSeats works on the first 8 seats at once, so Game.MAX_PLAYERS must be at least 8
        internal const int VECTOR_LANES = 8;
        // The side-pot vector code works on 2 x Vector512<double>, so its buffers are padded to 16 seats.
        // Lanes past numPlayer stay 0
        private const int SEAT_LANES = 2 * VECTOR_LANES;

        private double pot;
        // The highest bet in the current betting round, the size of the last full raise (the minimum raise), and the
        // highest bet before the short all-ins that came after that raise: short all-ins that add up to a full raise
        // re-open the betting
        private double maxBet, prevRaise, preAllInMaxBet;
        // Per seat: the bet in the current betting round, the bets of the rounds already over, and the chips left
        private SeatChips roundBet, handBet, stack;
        // Bit per seat. canRaise: a player who already acted can only raise again once a full raise re-opens the
        // betting, which sets every bit in one instruction
        private uint folded, allIn, canRaise;
        private byte numPlayer, dealer, curPlayer, actionPlayer, boardCount, winner;
        private HandPhase phase;
        private SeatBytes ids;
        // 2 per seat, in the order they were dealt
        private HoleCardBytes holeCards;
        private BoardBytes boardCards;

        public readonly HandPhase Phase => phase;
        public readonly int NumPlayer => numPlayer;
        public readonly int Dealer => dealer;
        // The seat that has to act, when Phase is PlayerToAct
        public readonly int CurrentPlayer => curPlayer;
        // What IAgent.Play gets, for CurrentPlayer: the exact chips needed to call, and the minimum raise on top of it
        // (+infinity when the betting isn't re-opened for them, so they can only call or fold)
        public readonly double ToCall => maxBet - roundBet[curPlayer];
        public readonly double MinRaise => ((canRaise >> curPlayer) & 1) != 0 ? prevRaise : double.PositiveInfinity;
        // Every chip put in so far this hand, blinds included
        public readonly double Pot => pot;
        // Cards on the board: 0, 3, 4 or 5
        public readonly int BoardCount => boardCount;
        // How many cards DealStreet deals next: 3 for the flop, then 1
        public readonly int CardsToDeal => boardCount == Game.PREFLOP_BOARD_SIZE ? Game.FLOP_BOARD_SIZE : 1;
        // The seat that won because everyone else folded, or -1 (the hand is still on, or went to a showdown)
        public readonly int Winner => winner == NO_SEAT ? -1 : winner;

        public readonly double GetStack(int seat) => stack[seat];
        // The seat's bet in the current betting round
        public readonly double GetRoundBet(int seat) => roundBet[seat];
        // Every chip the seat has put in this hand
        public readonly double GetBetThisHand(int seat) => handBet[seat] + roundBet[seat];
        // Every seat's bets in the betting rounds already over (Game.MAX_PLAYERS entries, 0 past NumPlayer). Once the hand
        // is over, everything each seat bet
        [UnscopedRef]
        internal readonly ReadOnlySpan<double> HandBets => handBet;
        public readonly bool IsFolded(int seat) => ((folded >> seat) & 1) != 0;
        public readonly bool IsAllIn(int seat) => ((allIn >> seat) & 1) != 0;
        // The player id the history entries use for this seat
        public readonly int GetId(int seat) => ids[seat];
        public readonly (int card1, int card2) GetHoleCards(int seat) => (holeCards[2 * seat], holeCards[2 * seat + 1]);
        // Valid for index < BoardCount
        public readonly int GetBoardCard(int index) => boardCards[index];

        private readonly uint AllSeats => (1u << numPlayer) - 1;

        // Next seat clockwise, without the integer division of (seat + 1) % numPlayer
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly int NextSeat(int seat)
        {
            seat++;
            return seat == numPlayer ? 0 : seat;
        }

        // Sets up a new hand on a default GameState and posts the blinds. stacks: the chips of each seat before the
        // blinds, one per seat. holeCards: 2 per seat (seat 0's 2 cards, then seat 1's...). ids: the player id of each
        // seat for the history entries, or empty for ids 0, 1, 2...
        // Heads-up the dealer posts the small blind, acts first pre-flop and last after the flop. A player who can't
        // cover their blind posts the whole stack and is all-in
        internal void StartHand(int dealer, ReadOnlySpan<double> stacks, ReadOnlySpan<int> holeCards, ReadOnlySpan<int> ids)
        {
            int numPlayer = stacks.Length;
            Debug.Assert(numPlayer >= 2 && numPlayer <= Game.MAX_PLAYERS, "2 to 9 players");
            Debug.Assert(holeCards.Length == Game.NUM_HOLE_CARDS * numPlayer, "2 hole cards per seat");
            Debug.Assert(ids.IsEmpty || ids.Length == numPlayer, "One id per seat");
            Debug.Assert(dealer >= 0 && dealer < numPlayer);
            this.numPlayer = (byte) numPlayer;
            this.dealer = (byte) dealer;
            winner = NO_SEAT;
            for (int i = 0; i < numPlayer; i++)
            {
                Debug.Assert(stacks[i] > 0, "Players with no chips can't be dealt in");
                stack[i] = stacks[i];
                this.ids[i] = (byte) (ids.IsEmpty ? i : ids[i]);
                this.holeCards[2 * i] = (byte) holeCards[2 * i];
                this.holeCards[2 * i + 1] = (byte) holeCards[2 * i + 1];
            }

            int smallBlind = numPlayer == 2 ? dealer : NextSeat(dealer);
            int bigBlind = NextSeat(smallBlind);
            double smallBlindAmount = Math.Min(stack[smallBlind], Game.SMALL_BLIND);
            double bigBlindAmount = Math.Min(stack[bigBlind], Game.BIG_BLIND);
            allIn |= (smallBlindAmount == stack[smallBlind] ? 1u : 0u) << smallBlind;
            allIn |= (bigBlindAmount == stack[bigBlind] ? 1u : 0u) << bigBlind;
            // As the arena charges the agents: a negative return
            stack[smallBlind] += -smallBlindAmount;
            stack[bigBlind] += -bigBlindAmount;
            roundBet[smallBlind] = smallBlindAmount;
            roundBet[bigBlind] = bigBlindAmount;
            pot = smallBlindAmount + bigBlindAmount;

            maxBet = bigBlindAmount;
            prevRaise = bigBlindAmount - smallBlindAmount;
            StartRound(NextSeat(bigBlind));
        }

        // One action by CurrentPlayer, as IAgent.Play returns it: (Fold, ignored), (Call, ToCall) (0 = check),
        // (Raise, ToCall + r) with r >= MinRaise, or (AllIn, the whole stack). Moves on to the next player to act, or
        // ends the betting round. Returns the history entry of the action (see "History encoding" in the README)
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int ApplyAction(PlayType type, double amount)
        {
            Debug.Assert(phase == HandPhase.PlayerToAct, "No player has to act");
            int cur = curPlayer;
            uint bit = 1u << cur;
            // The same expression as ToCall
            double toCall = maxBet - roundBet[cur];
            int entry;
            if (type == PlayType.Fold)
            {
                folded |= bit;
                entry = Arena.EncodeHistoryBetState(ids[cur], (int)roundBet[cur], 1, 0);
            }
            else if (type == PlayType.AllIn)
            {
                // The chips counted here, which the player must have returned
                Debug.Assert(Math.Abs(amount - stack[cur]) <= Arena.CHIP_EPSILON, "An all-in puts in the whole stack");
                amount = stack[cur];
                stack[cur] = 0;
                allIn |= bit;
                pot += amount;
                roundBet[cur] += amount;
                entry = Arena.EncodeHistoryBetState(ids[cur], (int) roundBet[cur], 0, 1);

                if (roundBet[cur] > maxBet)
                {
                    double curRaise = roundBet[cur] - maxBet;
                    double curRaiseBeforeAllIn = roundBet[cur] - preAllInMaxBet;
                    // Everyone has to respond to the extra amount, even for a short all-in
                    actionPlayer = (byte) cur;
                    if (curRaise >= prevRaise)
                    {
                        prevRaise = curRaise;
                        preAllInMaxBet = roundBet[cur];
                        canRaise = AllSeats;
                    }
                    else if (curRaiseBeforeAllIn >= prevRaise)
                    {
                        // Short all-ins that add up to a full raise re-open the betting. The minimum raise stays the same
                        preAllInMaxBet = roundBet[cur];
                        canRaise = AllSeats;
                    }
                    maxBet = roundBet[cur];
                }
            }
            else if (type == PlayType.Raise)
            {
                Debug.Assert((canRaise & bit) != 0, "Betting not re-opened, can only call or fold");
                // toCall + minRaise can round 1 ulp below the min raise with fractional amounts
                Debug.Assert(amount - toCall >= prevRaise - Arena.CHIP_EPSILON, "Need to raise minimum prev raise");
                Debug.Assert(amount < stack[cur], "Betting the whole stack (or more) must be declared as all-in");
                stack[cur] -= amount;
                pot += amount;
                roundBet[cur] += amount;
                prevRaise = roundBet[cur] - maxBet;
                maxBet = roundBet[cur];
                preAllInMaxBet = maxBet;
                actionPlayer = (byte) cur;
                canRaise = AllSeats;
                entry = Arena.EncodeHistoryBetState(ids[cur], roundBet[cur], 0, 0);
            }
            else
            {
                // Call (check if nothing to call). The exact toCall goes in, whatever rounding the player's amount has
                Debug.Assert(type == PlayType.Call, "Unknown play type");
                Debug.Assert(Math.Abs(amount - toCall) <= Arena.CHIP_EPSILON, "A call puts in exactly toCall");
                Debug.Assert(toCall < stack[cur], "Betting the whole stack (or more) must be declared as all-in");
                stack[cur] -= toCall;
                pot += toCall;
                // Set exactly to avoid floating point drift from maxBet
                roundBet[cur] = maxBet;
                entry = Arena.EncodeHistoryBetState(ids[cur], roundBet[cur], 0, 0);
            }
            canRaise &= ~bit;

            int next = NextSeat(cur);
            if (next == actionPlayer)
            {
                EndRound();
            }
            else
            {
                FindPlayerToAct(next);
            }
            return entry;
        }

        // ApplyAction for the static Arena.Act: inlined there, the large rules code made each copy of the state cost
        // more than the call
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal int ApplyActionOutOfLine(PlayType type, double amount) => ApplyAction(type, amount);

        // Deals the next street, when Phase is DealNextStreet, and starts its betting round. board: the board so far and
        // the new cards, which are read from board[BoardCount..BoardCount + CardsToDeal]
        internal void DealStreet(ReadOnlySpan<int> board)
        {
            Debug.Assert(phase == HandPhase.DealNextStreet, "The betting round isn't over");
            int next = boardCount + CardsToDeal;
            Debug.Assert(board.Length >= next, "Not enough cards on the board");
            for (int i = boardCount; i < next; i++)
            {
                boardCards[i] = (byte) board[i];
            }
            boardCount = (byte) next;

            // After the flop, the first player still in after the dealer starts, and the minimum bet is the big blind
            maxBet = 0;
            prevRaise = Game.BIG_BLIND;
            StartRound(NextSeat(dealer));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void StartRound(int startPlayer)
        {
            preAllInMaxBet = maxBet;
            canRaise = AllSeats;
            actionPlayer = (byte) startPlayer;
            FindPlayerToAct(startPlayer);
        }

        // The next player to act from seat (included), or the end of the betting round: when only 1 player is left, or
        // when the action gets back to the last player who raised (or to the first player, if nobody raised).
        // Folded and all-in players never act, and the last player not all-in only acts if they still have to call
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void FindPlayerToAct(int seat)
        {
            uint stillIn = AllSeats & ~folded;
            if (BitOperations.PopCount(stillIn) == 1)
            {
                EndRound();
                return;
            }
            uint canAct = stillIn & ~allIn;
            bool othersCanBet = BitOperations.PopCount(canAct) > 1;
            while (true)
            {
                if (((canAct >> seat) & 1) != 0 && (othersCanBet || roundBet[seat] < maxBet))
                {
                    curPlayer = (byte) seat;
                    phase = HandPhase.PlayerToAct;
                    return;
                }
                seat = NextSeat(seat);
                if (seat == actionPlayer)
                {
                    EndRound();
                    return;
                }
            }
        }

        // total[0..8) += add[0..8) (sign = 1) or total[0..8) -= add[0..8) (sign = -1), in one AVX-512 instruction or two
        // AVX2 ones: the first 8 seats of a per-seat chip buffer
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void AddSeats(ref double total, ref double add, bool subtract = false)
        {
            if (Vector512.IsHardwareAccelerated)
            {
                var a = Vector512.LoadUnsafe(ref add);
                (subtract ? Vector512.LoadUnsafe(ref total) - a : Vector512.LoadUnsafe(ref total) + a).StoreUnsafe(ref total);
            }
            else
            {
                var lo = Vector256.LoadUnsafe(ref add);
                var hi = Vector256.LoadUnsafe(ref add, 4);
                (subtract ? Vector256.LoadUnsafe(ref total) - lo : Vector256.LoadUnsafe(ref total) + lo).StoreUnsafe(ref total);
                (subtract ? Vector256.LoadUnsafe(ref total, 4) - hi : Vector256.LoadUnsafe(ref total, 4) + hi).StoreUnsafe(ref total, 4);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EndRound()
        {
            // handBet += roundBet for every seat: seats 0-7 in one vector add (8 doubles), then seat 8. The same lane-wise
            // additions as a loop, so the sums are identical. Seats past numPlayer are 0 + 0
            AddSeats(ref handBet[0], ref roundBet[0]);
            for (int i = VECTOR_LANES; i < Game.MAX_PLAYERS; i++)
            {
                handBet[i] += roundBet[i];
            }
            roundBet = default;

            uint stillIn = AllSeats & ~folded;
            if (BitOperations.PopCount(stillIn) == 1)
            {
                winner = (byte) BitOperations.TrailingZeroCount(stillIn);
                phase = HandPhase.Finished;
            }
            else
            {
                phase = boardCount == Game.RIVER_BOARD_SIZE ? HandPhase.Finished : HandPhase.DealNextStreet;
            }
        }

        // What the pot pays each seat, once the hand is over (winnings[seat], 0 if nothing). The PnL of a seat is its
        // winnings minus GetBetThisHand. Everyone else folded: the winner takes the pot. Showdown: the best hand still in
        // takes what it's entitled to, then the next best takes what's left of its own entitlement, and so on. Each
        // player can win, from each opponent, at most what they put in themselves, and tied hands share each slice
        // they're all entitled to. Fractional chips are kept, not rounded
        internal readonly void GetWinnings(Span<double> winnings)
        {
            Debug.Assert(phase == HandPhase.Finished, "The hand isn't over");
            Debug.Assert(winnings.Length >= numPlayer, "One entry per seat");
            winnings[..numPlayer].Clear();
            if (winner != NO_SEAT)
            {
                winnings[winner] = pot;
                return;
            }
            PayShowdown(winnings);
        }

        // The showdown part of GetWinnings, kept out of it so that a hand won by a fold doesn't pay for its stackallocs
        [MethodImpl(MethodImplOptions.NoInlining)]
        private readonly void PayShowdown(Span<double> winnings)
        {
            Span<double> bets = stackalloc double[SEAT_LANES];
            for (int i = 0; i < numPlayer; i++)
            {
                bets[i] = handBet[i];
            }
            Span<double> entitledPot = stackalloc double[SEAT_LANES];
            ComputeEntitledPot(entitledPot, bets, numPlayer, pot, BitOperations.PopCount(allIn));

            // Table-based evaluation (Game.EvalHandRank). The board's key and mask (one vector) are computed once, and
            // each player still in only adds their 2 hole cards
            var boardKeyMask = Game.EmptyHandKeyMask();
            for (int i = 0; i < Game.RIVER_BOARD_SIZE; i++)
            {
                boardKeyMask += Game.HandKeyMask(boardCards[i]);
            }
            // Bit per seat still in the hand (not folded)
            uint inHand = AllSeats & ~folded;
            Span<int> handRanks = stackalloc int[Game.MAX_PLAYERS];
            int seat;
            for (uint seats = inHand; seats != 0; seats &= seats - 1)
            {
                seat = BitOperations.TrailingZeroCount(seats);
                handRanks[seat] = Game.EvalHandRank(boardKeyMask
                    + Game.HandKeyMask(holeCards[2 * seat]) + Game.HandKeyMask(holeCards[2 * seat + 1]));
            }

            // No sort: take the best hand still in, pay it, and only look further down for the side pots it isn't
            // entitled to. Usually a single pass. Sorting all 9 hands cost about 80 ns of mispredicted branches.
            // paidLevel: entitled pot already paid out to better hands
            double left = pot;
            double paidLevel = 0;
            int best;
            uint tie;
            // left > CHIP_EPSILON to ignore any rounding errors, folded players never win
            while (inHand != 0 && left > Arena.CHIP_EPSILON)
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
                    left = PaySplit(tie, entitledPot, winnings, left, ref paidLevel);
                    continue;
                }
                seat = BitOperations.TrailingZeroCount(tie);
                double entitled = entitledPot[seat];
                if (entitled > paidLevel)
                {
                    double share = entitled - paidLevel;
                    winnings[seat] += share;
                    left -= share;
                    paidLevel = entitled;
                }
            }
        }

        // Splitting pot: each player is entitled to at most what they bet, from every player, using the bets over the
        // whole hand. bets and entitledPot are padded to SEAT_LANES
        private static void ComputeEntitledPot(Span<double> entitledPot, Span<double> bets, int numPlayer, double pot, int numAllIn)
        {
            if (numAllIn == 0)
            {
                // If no all in, then everyone still in has the same pot
                entitledPot.Fill(pot);
                return;
            }

            if (Vector512.IsHardwareAccelerated)
            {
                // All seats at once: lane i adds min(bets[i], bets[j]) for each j, in the same order as the scalar loop,
                // so the sums are identical. Padding lanes are 0 and stay 0 (min(0, x) = 0)
                ref double bet0 = ref MemoryMarshal.GetReference(bets);
                var betLo = Vector512.LoadUnsafe(ref bet0);
                var betHi = Vector512.LoadUnsafe(ref bet0, VECTOR_LANES);
                var entitledLo = Vector512<double>.Zero;
                var entitledHi = Vector512<double>.Zero;
                for (int j = 0; j < numPlayer; j++)
                {
                    var bet = Vector512.Create(Unsafe.Add(ref bet0, j));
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
                    entitled += Math.Min(bets[i], bets[j]);
                }
                entitledPot[i] = entitled;
            }
        }

        // Tied best hands (bit per seat in tie). Going through them by increasing entitled pot, each side pot slice
        // above what was already paid is split among the tied players entitled to it. Returns the pot left
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static double PaySplit(uint tie, Span<double> entitledPot, Span<double> winnings, double left, ref double paidLevel)
        {
            // Insertion sort of the tied seats by entitled pot (at most 9)
            Span<int> order = stackalloc int[Game.MAX_PLAYERS];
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
                // Odd chips aren't handled on purpose: the shares stay fractional
                entitled = entitledPot[order[i]];
                if (entitled > tieLevel)
                {
                    entitledShare += (entitled - tieLevel) / (numTie - i);
                    tieLevel = entitled;
                }
                if (entitledShare > 0)
                {
                    winnings[order[i]] += entitledShare;
                }
            }
            left -= tieLevel - paidLevel;
            paidLevel = tieLevel;
            return left;
        }

        // For tests: a hand that has reached the showdown with these bets over the hand. Every player still in is all-in
        internal static GameState AtShowdown(ReadOnlySpan<int> ids, ReadOnlySpan<int> holeCards, ReadOnlySpan<int> board,
            ReadOnlySpan<double> handBets, ReadOnlySpan<bool> isFold, double pot)
        {
            var state = new GameState
            {
                numPlayer = (byte) ids.Length,
                winner = NO_SEAT,
                phase = HandPhase.Finished,
                boardCount = Game.RIVER_BOARD_SIZE,
                pot = pot,
            };
            for (int i = 0; i < ids.Length; i++)
            {
                state.ids[i] = (byte) ids[i];
                state.holeCards[2 * i] = (byte) holeCards[2 * i];
                state.holeCards[2 * i + 1] = (byte) holeCards[2 * i + 1];
                state.handBet[i] = handBets[i];
                state.folded |= (isFold[i] ? 1u : 0u) << i;
            }
            state.allIn = state.AllSeats & ~state.folded;
            for (int i = 0; i < Game.RIVER_BOARD_SIZE; i++)
            {
                state.boardCards[i] = (byte) board[i];
            }
            return state;
        }
    }
}
