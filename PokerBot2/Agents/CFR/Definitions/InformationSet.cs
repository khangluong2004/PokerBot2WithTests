using System.Runtime.InteropServices;
using System.IO.Hashing;

namespace PokerBot2.Agents.CFR.Definitions
{
    internal static class InformationSet
    {
        public static int GetHash(List<int> history, ReadOnlySpan<int> board,
            int boardCount,
            int holeLowCard, int holeHighCard)
        {
            Span<int> infoValue = stackalloc int[history.Count + boardCount + 2];
            CollectionsMarshal.AsSpan(history).CopyTo(infoValue);
            board[..boardCount].CopyTo(infoValue[history.Count..]);
            var pointer = history.Count + boardCount;
            infoValue[pointer] = holeLowCard;
            infoValue[pointer + 1] = holeHighCard;
            return (int) XxHash3.HashToUInt64(MemoryMarshal.AsBytes(infoValue));
        }
    }
}
