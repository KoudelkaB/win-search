using System.Buffers.Binary;

namespace HexEditor;

internal sealed partial class Alignment
{
    /// <summary>Look for an exact common block in two forward streams. Prefer
    /// recent occurrences so repeated records stay close to the current offset.</summary>
    sealed class AnchorFinder
    {
        public const int Width = 32;
        const int Bits = 14;
        const int Near = 4096;
        const int Stride = 96;

        readonly record struct Slot(ulong Hash, long Offset);
        readonly Slot[] first = new Slot[1 << Bits], second = new Slot[1 << Bits];

        // Hashes only nominate candidates. Verify all 32 bytes before alignment.
        static ulong Hash(ReadOnlySpan<byte> window)
        {
            const ulong prime = 0x9E3779B97F4A7C15UL;
            ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(window);
            for (int i = 8; i < Width; i += 8)
                hash = unchecked(hash * prime + BinaryPrimitives.ReadUInt64LittleEndian(window[i..]));
            return unchecked(hash * prime);
        }

        // Pick a window ending at a low byte in each stride. Overlapping
        // strides often choose the same byte even after an arbitrary shift.
        static int Sample(ReadOnlySpan<byte> ends)
        {
            int marker = ends.IndexOfAnyInRange((byte)0, (byte)7);
            if (marker >= 0) return marker;
            int best = 0;
            while (ends[best] != 0)
            {
                int next = ends[(best + 1)..].IndexOfAnyInRange((byte)0, (byte)(ends[best] - 1));
                if (next < 0) break;
                best += next + 1;
            }
            return best;
        }

        static bool Match(Slot slot, ulong hash, long start, long last, Reader reader, ReadOnlySpan<byte> window)
            => slot.Hash == hash && slot.Offset >= start && slot.Offset - start <= last &&
                window.IndexOfAnyExcept(window[0]) >= 0 && reader.Matches(slot.Offset, window);

        public (long A, long B)? Find(Reader a, Reader b, long startA, long startB, long endA, long endB,
            CancellationToken token)
        {
            long lengthA = endA - startA - Width + 1, lengthB = endB - startB - Width + 1;
            if (Math.Min(lengthA, lengthB) <= 0) return null;
            // Each search starts beyond the previous anchor. Older slots are
            // rejected by their absolute offsets, without clearing either table.
            for (long pos = 0; pos < Math.Max(lengthA, lengthB);)
            {
                token.ThrowIfCancellationRequested();
                var x = pos < lengthA ? a.Forward(startA + pos) : default;
                var y = pos < lengthB ? b.Forward(startB + pos) : default;
                bool near = pos < Near;
                int count = near ? Near - (int)pos : int.MaxValue;
                if (!x.IsEmpty) count = (int)Math.Min(count, Math.Min(x.Length - Width + 1, lengthA - pos));
                if (!y.IsEmpty) count = (int)Math.Min(count, Math.Min(y.Length - Width + 1, lengthB - pos));
                // Probe every byte nearby, then switch to one sample per stride
                // to limit the cost of scanning large unrelated regions.
                for (int i = 0; i < count; i += near ? 1 : Stride)
                {
                    int size = near ? 1 : Math.Min(Stride, count - i);
                    int ix = near || x.IsEmpty ? i : i + Sample(x.Slice(i + Width - 1, size));
                    int iy = near || y.IsEmpty ? i : i + Sample(y.Slice(i + Width - 1, size));
                    var one = x.IsEmpty ? default : x.Slice(ix, Width);
                    var two = y.IsEmpty ? default : y.Slice(iy, Width);
                    ulong hx = one.IsEmpty ? 0 : Hash(one), hy = two.IsEmpty ? 0 : Hash(two);
                    int bx = (int)(hx >> (64 - Bits)), by = (int)(hy >> (64 - Bits));
                    if (!one.IsEmpty) first[bx] = new(hx, startA + pos + ix);
                    if (!two.IsEmpty) second[by] = new(hy, startB + pos + iy);
                    long last = pos + i + size - 1;
                    if (!one.IsEmpty && Match(second[bx], hx, startB, last, b, one))
                        return (startA + pos + ix, second[bx].Offset);
                    if (!two.IsEmpty && Match(first[by], hy, startA, last, a, two))
                        return (first[by].Offset, startB + pos + iy);
                }
                pos += count;
            }
            return null;
        }
    }
}
