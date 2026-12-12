using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using PokerBot2.GameSpace;

namespace PokerBot2.Agents
{
    public class HumanPlayer : IAgent
    {
        // What to type to fold or go all-in; anything else is the chips put in
        private const int FOLD_INPUT = -1;
        private const int ALL_IN_INPUT = -2;

        private int playerPosition;
        private double stack;
        private int lowCard;
        private int highCard;
        private int playerId;

        public HumanPlayer(int playerId)
        {
            this.playerId = playerId;
            stack = Game.STACK;
        }

        public void Reset(int playerId, int position)
        {
            // Reset internal state for given position (no-op placeholder)
            playerPosition = position;
            this.playerId = playerId;
            stack = Game.STACK;
        }

        public void ReceiveDealCard(int card1, int card2)
        {
            // Receive dealt cards (no-op placeholder)
            if (card1 > card2)
            {
                highCard = card1;
                lowCard = card2;
            } else
            {
                highCard = card2;
                lowCard = card1;
            }
        }

        public double Play(IList<int> history, Span<int> board, double toCall, double minRaise, double pot)
        {
            // Decide and return the bet amount
            bool validResponse = false;
            double bet = -1;
            while (!validResponse)
            {
                Console.Write($"Player[{playerId}][{Game.CardToString(lowCard)}, {Game.CardToString(highCard)}] stack={stack} pot={pot}: call={toCall}, minRaise={minRaise}, allIn={ALL_IN_INPUT}, fold={FOLD_INPUT}: ");
                validResponse = double.TryParse(Console.ReadLine(), out bet);
            }

            if (bet == FOLD_INPUT)
            {
                bet = Game.FOLD_VALUE;
            } else if (bet == ALL_IN_INPUT || bet == stack)
            {
                // Betting the whole stack must be declared as all-in
                bet = Game.ALL_IN_VALUE;
            } else
            {
                Debug.Assert(bet <= stack, "Can't bet more than stack");
                stack -= bet;
            }
            return bet;
        }

        public (int card1, int card2) GetDealCard()
        {
            return (lowCard, highCard);
        }

        public double AllIn()
        {
            var allIn = stack;
            stack = 0;
            return allIn;
        }

        public int GetId()
        {
            return playerId;
        }

        public double GetStack()
        {
            return stack;
        }

        public void ReceiveReturn(double money)
        {
            stack += money;
        }

        public void WitnessShowdown(ReadOnlySpan<int> board, ReadOnlySpan<(int playerId, int card1, int card2)> shownHands)
        {
            var boardCards = new string[board.Length];
            for (int i = 0; i < board.Length; i++)
            {
                boardCards[i] = Game.CardToString(board[i]);
            }
            Console.WriteLine($"Player[{playerId}]: Board: [{string.Join(", ", boardCards)}]");
            foreach (var (shownId, card1, card2) in shownHands)
            {
                Console.WriteLine($"Player[{playerId}]: Player {shownId}: [{Game.CardToString(card1)}, {Game.CardToString(card2)}]");
            }
        }
    }
}
