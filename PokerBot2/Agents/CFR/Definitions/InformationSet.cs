using System.Runtime.InteropServices;
using System.IO.Hashing;
using PokerBot2.GameSpace;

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

        public override string ToString()
        {
            return $"[HoleCard: {Game.CardToString(this.holeLowCard)} {Game.CardToString(this.holeHighCard)}; " +
                $"Board: {string.Join(",", board.Select(card => Game.CardToString(card)))}; " +
                $"History: ({string.Join("\n", Arena.DecodeHistoryToDisplay(history))})]";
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

        // Saves the whole key, since the hash can't be turned back into one.
        // Every value is small and non-negative, so the 7-bit encoding takes 1 byte per card
        // and at most 4 per history entry
        public void Write(BinaryWriter writer)
        {
            writer.Write7BitEncodedInt(history.Count);
            foreach (var entry in history)
            {
                writer.Write7BitEncodedInt(entry);
            }

            writer.Write7BitEncodedInt(board.Length);
            foreach (var card in board)
            {
                writer.Write7BitEncodedInt(card);
            }

            writer.Write7BitEncodedInt(holeLowCard);
            writer.Write7BitEncodedInt(holeHighCard);
        }

        // Reads back a key saved by Write
        public static InformationSet Read(BinaryReader reader)
        {
            var historyCount = reader.Read7BitEncodedInt();
            List<int> history = new(historyCount);
            for (int i = 0; i < historyCount; i++)
            {
                history.Add(reader.Read7BitEncodedInt());
            }

            var board = new int[reader.Read7BitEncodedInt()];
            for (int i = 0; i < board.Length; i++)
            {
                board[i] = reader.Read7BitEncodedInt();
            }

            var holeLowCard = reader.Read7BitEncodedInt();
            var holeHighCard = reader.Read7BitEncodedInt();
            return new InformationSet(history, board, holeLowCard, holeHighCard);
        }
    }
}
