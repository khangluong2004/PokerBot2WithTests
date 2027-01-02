using PokerBot2;
using PokerBot2.Agents;
using PokerBot2.Agents.CFR;
using PokerBot2.Agents.CFR.Definitions;
using PokerBot2.GameSpace;
using System.Text;

// Need to set console to utf8 so it's able to print out the card
Console.OutputEncoding = Encoding.UTF8;

//// Build the winrate table
//WinLoseRateExactCalculator.LoadOrBuildTables();
//Console.WriteLine($"Warm-up to build/load the winLoseRateTable: {WinLoseRateExactCalculator.GetWinLoseRateRiverHeadup(
//    [0, 1, 2, 5, 7],
//    9, 15
//    )}");

//// Call the eval hand once to build the table (if not built)
//Span<int> testHand = [1, 2, 3, 4, 5, 6, 7];
//Console.WriteLine($"Warm-up to build/load the rank tables: {Game.EvalHandRank(Game.HandKeyMask(testHand))}");

//// Test the WinRateCalc
//Span<int> testBoard = [1, 2, 3, 4, 5];
//Console.WriteLine($"Test win-rate calc {WinLoseRateExactCalculator.GetWinLoseRateRiverHeadup(testBoard, 0, 50)}");

//Logger.DebugOnlyConsoleLog("Test play: Human player vs EV player");
//Arena arena = new(2, [new HumanPlayer(1), new EVPlayerTuned(2, 2)]);
//while (true)
//{
//    arena.RoundPlay();
//}

Logger.DebugOnlyConsoleLog("Test CFR single hand");
string[] boardStr = {"2♠", "A♠", "K♣", "5♦", "5♠"};
int[] board = [.. boardStr.Select(card => Game.StringToCard(card))];
int player0Card1 = Game.StringToCard("A♣"), player0Card2 = Game.StringToCard("3♥");
int player1Card1 = Game.StringToCard("J♠"), player1Card2 = Game.StringToCard("10♠");

Dictionary<InformationSet, double[]> cumStrategy = CFRHeadupTraining.TrainCFRHeadupSingleHand(
    1000,
    0.2,
    board,
    player0Card1,
    player0Card2,
    player1Card1,
    player1Card2
);

Logger.DebugOnlyConsoleLog($"Board: {string.Join(",", boardStr)}");
Logger.DebugOnlyConsoleLog($"Player0: {Game.CardToString(player0Card1)} | {Game.CardToString(player0Card2)}," +
    $" Player 1: {Game.CardToString(player1Card1)} | {Game.CardToString(player1Card2)}");

foreach ( var (infoSet, strategy) in cumStrategy)
{
    // Unreachable branch might have bogus strategy 
    Logger.DebugOnlyConsoleLog($"InfosetHash: {infoSet.GetHashCode()}");
    Logger.DebugOnlyConsoleLog($"{infoSet}");
    string strategyDisplay = "Strategy: ";
    double normalize = strategy.Sum();

    // Skip the one
    foreach (PokerBot2.Agents.CFR.Definitions.Action action in 
        Enum.GetValues<PokerBot2.Agents.CFR.Definitions.Action>())
    {
        if (action == PokerBot2.Agents.CFR.Definitions.Action.NUM_ACTIONS)
        {
            continue;
        }
        strategyDisplay += $"{action}={strategy[(int) action]/normalize}; ";
    }
    Logger.DebugOnlyConsoleLog(strategyDisplay);
    Logger.DebugOnlyConsoleLog("----------------------");
}