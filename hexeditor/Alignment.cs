namespace HexEditor;

/// <summary>Map the two byte streams onto a common axis. Each run consumes one or
/// both streams. Gaps therefore cost one entry regardless of their length.</summary>
internal sealed partial class Alignment(Version? a = null, Version? b = null)
{
    readonly record struct Run(long Cell, long Left, long Right, long Count, bool HasLeft, bool HasRight);
    readonly List<Run> runs = [];
    long left, right;
    public long Length { get; private set; }
    public bool Approximate { get; private set; }
    public ChangeIndex Changes { get; } = new(a, b);

    void Add(long count, bool hasLeft = true, bool hasRight = true)
    {
        if (count == 0) return;
        if (runs.Count > 0 && runs[^1].HasLeft == hasLeft && runs[^1].HasRight == hasRight)
            runs[^1] = runs[^1] with { Count = runs[^1].Count + count };
        else
            runs.Add(new(Length, left, right, count, hasLeft, hasRight));
        Length = checked(Length + count);
        if (hasLeft) left += count;
        if (hasRight) right += count;
    }

    void Change(long a, long b)
    {
        if (a == 0 && b == 0) return;
        if (a == b) Changes.AddPaired(Length, left, right);
        else Changes.AddGap(Length);
        Add(Math.Min(a, b));
        if (a != b) Add(Math.Abs(a - b), a > b, b > a);
    }

    public static Alignment ByOffset(long a, long b)
    {
        var result = new Alignment();
        result.Add(Math.Min(a, b));
        result.Add(Math.Abs(a - b), a > b, b > a);
        return result;
    }

    // Negative offsets represent a gap. For a selection in either pane map back
    // using the latest run starting at or before that byte (skips zero-width gaps).
    public long Offset(long cell, bool second)
    {
        if (cell < 0 || cell >= Length) return -1;
        var r = Find(cell, null);
        if (!(second ? r.HasRight : r.HasLeft)) return -1;
        return (second ? r.Right : r.Left) + (cell - r.Cell);
    }

    public long Cell(long offset, bool second)
    {
        if (offset >= (second ? right : left)) return Length;
        var r = Find(offset, second);
        return r.Cell + (offset - (second ? r.Right : r.Left));
    }

    Run Find(long position, bool? second)
    {
        int lo = 0, hi = runs.Count;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) / 2;
            var r = runs[mid];
            long start = second switch { null => r.Cell, true => r.Right, false => r.Left };
            if (start <= position) lo = mid;
            else hi = mid;
        }
        return runs[lo];
    }

    // A small global probe handles sparse edits. Spend the larger distance
    // budget only on individual gaps. Never retain the trace in the UI.
    const int ProbeDistance = 128;
    const int MaxDistance = 2048;

    sealed class Work
    {
        public readonly List<long[]> Trace = [new long[1]];
        public readonly Stack<(long X, long Y, long Size)> Matches = new();
        public AnchorFinder? Finder;
        // A file full of difficult gaps must not incur quadratic work per gap.
        public int Remaining = 6_000_000;
    }

    public static Alignment Compare(Version a, Version b, CancellationToken token, bool againstOriginal = false)
    {
        var result = new Alignment(a, b);
        var work = new Work();
        var x = new Reader(a, token);
        var y = new Reader(b, token);
        if (againstOriginal)
        {
            foreach (var span in a.Unchanged())
            {
                token.ThrowIfCancellationRequested();
                result.CompareRange(work, x, y, span.Start, span.Source, token);
                result.Add(span.Count);
            }
        }
        result.CompareRange(work, x, y, a.Length, b.Length, token);
        return result;
    }

    void CompareRange(Work work, Reader x, Reader y, long endA, long endB, CancellationToken token, bool local = false)
    {
        long prefix = Common(x, y, left, right, Math.Min(endA - left, endB - right));
        Add(prefix);
        long n = endA - left, m = endB - right;
        long suffix = 0;
        while (suffix < Math.Min(n, m))
        {
            var tailX = x.Back(endA - suffix);
            var tailY = y.Back(endB - suffix);
            int size = (int)Math.Min(Math.Min(tailX.Length, tailY.Length), Math.Min(n, m) - suffix);
            if (!tailX[^size..].SequenceEqual(tailY[^size..]))
            {
                for (int i = 1; i <= size && tailX[^i] == tailY[^i]; i++) suffix++;
                break;
            }
            suffix += size;
        }
        n -= suffix;
        m -= suffix;
        if (n == 0 || m == 0 || (n == 1 && m == 1)) Change(n, m);
        else if (local && FixedField(x, y, n, m))
            CompareByPosition(x, y, n, m);
        else
        {
            bool split = !local && Math.Min(n, m) >= AnchorFinder.Width;
            // Long gaps with no usable anchor are very unlikely to be within
            // the edit limit. Avoid a full trace for unrelated large binaries.
            int limit = split ? ProbeDistance : MaxDistance;
            if (local && Math.Max(n, m) > 32 * 1024) limit = 0;
            if (Math.Abs(n - m) > limit || !AlignMiddle(work, x, y, n, m, limit, local, token))
            {
                if (split) AlignBlocks(work, x, y, left + n, right + m, token);
                else
                {
                    Approximate = true;
                    CompareByPosition(x, y, n, m);
                }
            }
        }
        Add(suffix);
    }

    // For short fixed-width fields between anchors, require more evidence of
    // a shift than one or two matching digits in different timestamps.
    bool FixedField(Reader x, Reader y, long n, long m)
    {
        if (n != m || n == 0 || n > 16) return false;
        var a = x.Forward(left)[..(int)n];
        var b = y.Forward(right)[..(int)m];
        for (int i = 0; i + 3 <= a.Length; i++)
        {
            var sample = a.Slice(i, 3);
            int j = b.IndexOf(sample);
            if (j >= 0 && (j != i || b[(i + 1)..].IndexOf(sample) >= 0)) return false;
        }
        return true;
    }

    // Only the gaps are passed back to CompareRange, never the whole remaining
    // suffix. This keeps both recursion depth and repeated scanning bounded.
    void AlignBlocks(Work work, Reader x, Reader y, long endA, long endB, CancellationToken token)
    {
        var finder = work.Finder ??= new AnchorFinder();
        while (finder.Find(x, y, left, right, endA, endB, token) is { } anchor)
        {
            CompareRange(work, x, y, anchor.A, anchor.B, token, local: true);
            Add(AnchorFinder.Width);
            Add(Common(x, y, left, right, Math.Min(endA - left, endB - right)));
        }
        CompareRange(work, x, y, endA, endB, token, local: true);
    }

    void CompareByPosition(Reader x, Reader y, long n, long m)
    {
        long commonLength = Math.Min(n, m);
        bool changed = false;
        for (long offset = 0; offset < commonLength;)
        {
            var a = x.Forward(left + offset);
            var b = y.Forward(right + offset);
            int size = (int)Math.Min(commonLength - offset, Math.Min(a.Length, b.Length));
            changed = Changes.AddBlock(Length + offset, left + offset, right + offset, a[..size], b[..size], changed);
            offset += size;
        }
        Add(commonLength);
        if (n == m) return;
        // An unmatched tail continues the last region unless preceded by equal bytes.
        if (!changed) Changes.AddGap(Length);
        Add(Math.Abs(n - m), n > m, m > n);
    }

    bool AlignMiddle(Work work, Reader a, Reader b, long n, long m, int limit, bool local, CancellationToken token)
    {
        long startA = left, startB = right;
        // At distance d, index i represents diagonal k = 2*i - d.
        var trace = work.Trace;
        for (int d = 1; d <= limit; d++)
        {
            token.ThrowIfCancellationRequested();
            if (work.Remaining < d + 1)
            {
                work.Remaining = 0;
                return false;
            }
            work.Remaining -= d + 1;
            var previous = trace[d - 1];
            if (trace.Count == d) trace.Add(new long[d + 1]);
            var current = trace[d];
            for (int i = 0; i <= d; i++)
            {
                long x = Down(previous, i) ? previous[i] : previous[i - 1] + 1;
                long y = x - (2 * i - d);
                long same = Common(a, b, startA + x, startB + y, Math.Min(n - x, m - y));
                current[i] = x + same;
                if (x + same != n || y + same != m) continue;
                // Walk the shortest path backwards, retaining just its equal spans.
                var matches = work.Matches;
                matches.Clear();
                long end = n;
                for (int distance = d; distance > 0; distance--)
                {
                    var prev = trace[distance - 1];
                    int diagonal = 2 * i - distance;
                    bool down = Down(prev, i);
                    if (!down) i--;
                    long begin = prev[i] + (down ? 0 : 1);
                    if (end > begin) matches.Push((begin, begin - diagonal, end - begin));
                    end = prev[i];
                }
                foreach (var match in matches)
                {
                    Change(startA + match.X - left, startB + match.Y - right);
                    Add(match.Size);
                    // The first field following an insertion can be part of
                    // the same gap as the insertion, before the next anchor.
                    long remaining = startA + n - left;
                    if (local && match.Size >= 3 && FixedField(a, b, remaining, startB + m - right))
                    {
                        CompareByPosition(a, b, remaining, remaining);
                        return true;
                    }
                }
                Change(startA + n - left, startB + m - right);
                return true;
            }
        }
        return false;

        static bool Down(long[] previous, int i) => i == 0 || (i < previous.Length && previous[i - 1] < previous[i]);
    }

    static long Common(Reader a, Reader b, long x, long y, long maximum)
    {
        long equal = 0;
        while (equal < maximum)
        {
            var one = a.Forward(x + equal);
            var two = b.Forward(y + equal);
            int size = (int)Math.Min(maximum - equal, Math.Min(one.Length, two.Length));
            int count = one[..size].CommonPrefixLength(two[..size]);
            equal += count;
            if (count < size) break;
        }
        return equal;
    }

    sealed class Reader(Version data, CancellationToken token)
    {
        const int Block = 128 * 1024;
        // A rolling window can start at the last byte of a block.
        readonly byte[] cache = new byte[Block + AnchorFinder.Width - 1];
        long start = -1;
        int length;

        int Load(long offset)
        {
            long block = offset / Block * Block;
            if (block != start)
            {
                token.ThrowIfCancellationRequested();
                length = data.Read(block, cache);
                start = block;
            }
            return (int)(offset - block);
        }

        public bool Matches(long offset, ReadOnlySpan<byte> candidate)
        {
            if (start >= 0 && offset >= start && offset - start <= length - candidate.Length)
                return cache.AsSpan((int)(offset - start), candidate.Length).SequenceEqual(candidate);
            // Do not evict the streaming buffer when checking a distant hit.
            Span<byte> actual = stackalloc byte[AnchorFinder.Width];
            return data.Read(offset, actual) == actual.Length && actual.SequenceEqual(candidate);
        }

        public ReadOnlySpan<byte> Forward(long offset)
        {
            int i = Load(offset);
            return cache.AsSpan(i, length - i);
        }

        public ReadOnlySpan<byte> Back(long end) => cache.AsSpan(0, Load(end - 1) + 1);
    }
}
