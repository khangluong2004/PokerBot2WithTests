using System;
using System.Collections.Generic;
using System.Text;

namespace PokerBot2.Agents
{
    public interface IAgent
    {
        // 0 = dealer, 1 = small blind, 2 = big blind, and so on for position
        public void Reset(int playerId, int position);
        public void ReceiveDealCard(int card1, int card2);
        public (int card1, int card2) GetDealCard();
        // toCall: exact chips needed to call. minRaise: min chips to raise on top of toCall
        // (infinity if betting is not re-opened, so only call or fold allowed).
        // Returns what the player does and the chips it puts in, already taken off its stack:
        // (Fold, 0), (Call, toCall) with toCall = 0 a check, (Raise, toCall + r) with r >= minRaise,
        // or (AllIn, the whole stack), with the stack set to 0. Calling or raising with the whole stack is an AllIn.
        // Bets can be fractional, the history only encodes the integer part.
        public (PlayType type, double amount) Play(IList<int> history, Span<int> board, double toCall, double minRaise, double pot);
        public int GetId();
        public double GetStack();

        public void ReceiveReturn(double money);

        // Called on every agent at a showdown, folded or not, before the pot is paid: the full board (5 cards), and the
        // hole cards of each player still in the hand, in seat order. Agents that folded or went all-in early haven't
        // seen the whole board through Play, so this is where they get it. Not called when the hand ends because
        // everyone else folded. The spans are only valid during the call: copy what you want to keep.
        public void WitnessShowdown(ReadOnlySpan<int> board, ReadOnlySpan<(int playerId, int card1, int card2)> shownHands);
    }
}
