using System.Runtime.InteropServices;
using System.IO.Hashing;

namespace PokerBot2.Agents.CFR.Definitions
{
    internal class InformationSet: IEquatable<InformationSet>
    {
        readonly List<int> history;
        readonly int[] board;
        readonly int holeLowCard, holeHighCard;
        public InformationSet(List<int> history, ReadOnlySpan<int> board, int holeLowCard, int holeHighCard)
        {
            this.board = new int[board.Length];
            board.CopyTo(this.board);
            this.holeLowCard = holeLowCard;
            this.holeHighCard = holeHighCard;
            this.history = [.. history];
        }

        public override int GetHashCode()
        {
            return GetHash(history, board, holeLowCard, holeHighCard);
        }

        public static int GetHash(List<int> history, ReadOnlySpan<int> board,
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

        public bool Equals(InformationSet? other)
        {
            if (other == null)
            {
                return false;
            }

            return (this.holeLowCard == other.holeLowCard
                && this.holeHighCard == other.holeHighCard
                && this.board.SequenceEqual(other.board)
                && this.history.SequenceEqual(other.history));
        }
    }
}
