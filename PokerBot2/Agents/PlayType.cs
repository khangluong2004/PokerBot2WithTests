namespace PokerBot2.Agents
{
    // What a player does on their turn. IAgent.Play returns it with the chips put in: (PlayType, amount)
    public enum PlayType : byte
    {
        // amount is ignored (return 0)
        Fold,
        // amount = toCall exactly. toCall = 0 is a check
        Call,
        // amount = toCall + r, with r >= minRaise, and less than the stack
        Raise,
        // amount = the whole stack, which the player sets to 0 before returning
        AllIn,

        PlayTypeSize
    }
}
