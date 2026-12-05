using PokerBot2.GameSpace;

namespace PokerBot2UnitTests
{
    // WinLoseRateExactCalculator's heads-up turn and river rates (computed directly, no tables needed) against brute
    // force over every river card and every opponent hand. The reference uses Game.EvalHandValue, so it doesn't depend
    // on EvalHandRank's tables
    [TestFixture]
    public class WinLoseRateTurnRiverTest
    {
        private const double TOLERANCE = 1e-12;

        private static int[] Cards(params string[] cards)
        {
            return cards.Select(Game.StringToCard).ToArray();
        }

        private static string Show(int[] board, int lowCard, int highCard)
        {
            return $"board {string.Join(' ', board.Select(Game.CardToString))}, hole {Game.CardToString(lowCard)} {Game.CardToString(highCard)}";
        }

        // Board and hole cards (low card first) of a random spot, all different
        private static (int[] board, int lowCard, int highCard) RandomSpot(Random random, int[] deck, int boardSize)
        {
            for (int i = 0; i < boardSize + 2; i++)
            {
                int j = random.Next(i, 52);
                (deck[i], deck[j]) = (deck[j], deck[i]);
            }
            return (deck[..boardSize], Math.Min(deck[boardSize], deck[boardSize + 1]), Math.Max(deck[boardSize], deck[boardSize + 1]));
        }

        // (wins, losses) of the hole cards on a 5-card board, against every opponent hand from the 45 cards left
        private static (int wins, int losses) RiverCounts(int[] board, int lowCard, int highCard)
        {
            ulong boardMask = 0, used = (1UL << lowCard) | (1UL << highCard);
            foreach (var card in board)
            {
                boardMask |= Game.ToCardMask(card);
                used |= 1UL << card;
            }

            long own = Game.EvalHandValue(boardMask | Game.ToCardMask(lowCard) | Game.ToCardMask(highCard));
            int wins = 0, losses = 0;
            for (int a = 0; a < 51; a++)
            {
                if (((used >> a) & 1) != 0)
                {
                    continue;
                }
                for (int b = a + 1; b < 52; b++)
                {
                    if (((used >> b) & 1) != 0)
                    {
                        continue;
                    }
                    long opponent = Game.EvalHandValue(boardMask | Game.ToCardMask(a) | Game.ToCardMask(b));
                    if (opponent < own)
                    {
                        wins++;
                    }
                    else if (opponent > own)
                    {
                        losses++;
                    }
                }
            }
            return (wins, losses);
        }

        private static (double, double) RiverRates(int[] board, int lowCard, int highCard)
        {
            var (wins, losses) = RiverCounts(board, lowCard, highCard);
            return (wins / 990.0, losses / 990.0);
        }

        // Every river card of the 46 left after a 4-card board and the hole cards
        private static IEnumerable<int> RiverCards(int[] board, int lowCard, int highCard)
        {
            return Enumerable.Range(0, 52).Where(card => !board.Contains(card) && card != lowCard && card != highCard);
        }

        private static (double, double) TurnRates(int[] board, int lowCard, int highCard)
        {
            long wins = 0, losses = 0;
            foreach (var river in RiverCards(board, lowCard, highCard))
            {
                var (riverWins, riverLosses) = RiverCounts([.. board, river], lowCard, highCard);
                wins += riverWins;
                losses += riverLosses;
            }
            return (wins / (46 * 990.0), losses / (46 * 990.0));
        }

        private static bool Same((double, double) a, (double, double) b)
        {
            return Math.Abs(a.Item1 - b.Item1) < TOLERANCE && Math.Abs(a.Item2 - b.Item2) < TOLERANCE;
        }

        [Test]
        public void GetWinLoseRateRiverHeadup_ShouldMatchBruteForceOnRandomSpots()
        {
            var random = new Random(1);
            int[] deck = Enumerable.Range(0, 52).ToArray();
            int mismatches = 0;
            string firstMismatch = "";
            for (int spot = 0; spot < 2000; spot++)
            {
                var (board, lowCard, highCard) = RandomSpot(random, deck, 5);
                var expected = RiverRates(board, lowCard, highCard);
                var actual = WinLoseRateExactCalculator.GetWinLoseRateRiverHeadup(board, lowCard, highCard);
                if (!Same(actual, expected) && mismatches++ == 0)
                {
                    firstMismatch = $"{Show(board, lowCard, highCard)}: expected {expected}, got {actual}";
                }
            }
            Assert.That(mismatches, Is.Zero, $"{mismatches} of 2000 spots wrong, first: {firstMismatch}");
        }

        [Test]
        public void GetWinLoseRateTurnHeadup_ShouldMatchBruteForceOnRandomSpots()
        {
            var random = new Random(2);
            int[] deck = Enumerable.Range(0, 52).ToArray();
            int mismatches = 0;
            string firstMismatch = "";
            for (int spot = 0; spot < 100; spot++)
            {
                var (board, lowCard, highCard) = RandomSpot(random, deck, 4);
                var expected = TurnRates(board, lowCard, highCard);
                var actual = WinLoseRateExactCalculator.GetWinLoseRateTurnHeadup(board, lowCard, highCard);
                if (!Same(actual, expected) && mismatches++ == 0)
                {
                    firstMismatch = $"{Show(board, lowCard, highCard)}: expected {expected}, got {actual}";
                }
            }
            Assert.That(mismatches, Is.Zero, $"{mismatches} of 100 spots wrong, first: {firstMismatch}");
        }

        // The turn rate is the average of the river rates over the 46 river cards
        [Test]
        public void GetWinLoseRateTurnHeadup_ShouldBeTheAverageOfTheRiverRates()
        {
            var random = new Random(3);
            int[] deck = Enumerable.Range(0, 52).ToArray();
            for (int spot = 0; spot < 50; spot++)
            {
                var (board, lowCard, highCard) = RandomSpot(random, deck, 4);
                double win = 0, lose = 0;
                foreach (var river in RiverCards(board, lowCard, highCard))
                {
                    var (riverWin, riverLose) = WinLoseRateExactCalculator.GetWinLoseRateRiverHeadup([.. board, river], lowCard, highCard);
                    win += riverWin / 46;
                    lose += riverLose / 46;
                }
                var turn = WinLoseRateExactCalculator.GetWinLoseRateTurnHeadup(board, lowCard, highCard);
                Assert.That(Same(turn, (win, lose)), Is.True, $"{Show(board, lowCard, highCard)}: turn {turn}, average of the rivers {(win, lose)}");
            }
        }

        // Everyone plays the royal flush on the board: every opponent hand ties
        [Test]
        public void GetWinLoseRateRiverHeadup_RoyalFlushOnTheBoard_ShouldTieEveryHand()
        {
            var board = Cards("A♠", "K♠", "Q♠", "J♠", "10♠");
            var (lowCard, highCard) = (Game.StringToCard("2♣"), Game.StringToCard("3♦"));
            Assert.That(WinLoseRateExactCalculator.GetWinLoseRateRiverHeadup(board, lowCard, highCard), Is.EqualTo((0.0, 0.0)));
        }

        // The hole cards make the only royal flush: every opponent hand loses
        [Test]
        public void GetWinLoseRateRiverHeadup_RoyalFlush_ShouldWinEveryHand()
        {
            var board = Cards("A♠", "K♠", "Q♠", "2♦", "3♣");
            var (lowCard, highCard) = (Game.StringToCard("10♠"), Game.StringToCard("J♠"));
            Assert.That(WinLoseRateExactCalculator.GetWinLoseRateRiverHeadup(board, lowCard, highCard), Is.EqualTo((1.0, 0.0)));
        }

        // A royal flush made on the turn wins whatever the river
        [Test]
        public void GetWinLoseRateTurnHeadup_RoyalFlushMadeOnTheTurn_ShouldWinEveryRunout()
        {
            var board = Cards("A♠", "K♠", "Q♠", "J♠");
            var (lowCard, highCard) = (Game.StringToCard("2♦"), Game.StringToCard("10♠"));
            var (win, lose) = WinLoseRateExactCalculator.GetWinLoseRateTurnHeadup(board, lowCard, highCard);
            Assert.That(win, Is.EqualTo(1.0).Within(TOLERANCE));
            Assert.That(lose, Is.EqualTo(0.0).Within(TOLERANCE));
        }
    }
}
