namespace PokerBot2.Agents.CFR.Definitions
{
    enum Action
    {
        FOLD,
        CALL,
        POT_RAISE_OR_ALLIN, // After 3-bet, auto all-in
        NUM_ACTIONS
    }

    internal static class ActionSet
    {
        public const int NUM_ACTIONS = (int) Action.NUM_ACTIONS; // last value trick to get enum length in compile time 
    }
}
