using System.Runtime.InteropServices;
using System.IO.Hashing;

namespace PokerBot2.Agents.CFR.Definitions
{
    internal ref struct InformationSet: IEquatable<InformationSet>
    {
        public readonly ReadOnlySpan<int> infoValue;

        public InformationSet(Span<int> infoValue)
        {
            this.infoValue = infoValue;
        }

        public static void ConstructInfoValue(Span<int> buffer, List<int> history, Span<int> board, 
            int holeLowCard, int holeHighCard)
        {
            CollectionsMarshal.AsSpan(history).CopyTo(buffer);
            board.CopyTo(buffer[history.Count..]);
            var pointer = history.Count + board.Length;
            buffer[pointer] = holeLowCard;
            buffer[pointer + 1] = holeHighCard;
        }

        public bool Equals(InformationSet other)
        {
            return infoValue.SequenceEqual(other.infoValue);
        }

        public override int GetHashCode()
        {
            return (int) XxHash3.HashToUInt64(MemoryMarshal.AsBytes(this.infoValue));
        }
    }
}
