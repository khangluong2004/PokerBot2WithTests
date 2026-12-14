using System.Runtime.InteropServices;
using System.IO.Hashing;

namespace PokerBot2.Agents.CFR.Definitions
{
    internal static class InformationSet
    {
        public static int GetHash(List<int> history, Span<int> board,
            int holeLowCard, int holeHighCard)
        {
            Span<int> infoValue = stackalloc int[history.Count + board.Length + 2];
            CollectionsMarshal.AsSpan(history).CopyTo(infoValue);
            board.CopyTo(infoValue[history.Count..]);
            var pointer = history.Count + board.Length;
            infoValue[pointer] = holeLowCard;
            infoValue[pointer + 1] = holeHighCard;
            return (int) XxHash3.HashToUInt64(MemoryMarshal.AsBytes(infoValue));
        }
    }
}
