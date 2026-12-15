namespace HexEditor;

/// <summary>Map the two byte streams onto a common axis. Each run consumes one or
/// both streams. Gaps therefore cost one entry regardless of their length.</summary>
internal sealed class Alignment
{
    readonly record struct Run(long Cell, long Left, long Right, long Count, bool HasLeft, bool HasRight);
    readonly List<Run> runs = [];
    long left, right;
    public long Length { get; private set; }
    public bool Approximate { get; private set; }
    public List<long> Changes { get; } = [];

    void Add(long count, bool hasLeft = true, bool hasRight = true)
    {
        if (count == 0) return;
        runs.Add(new(Length, left, right, count, hasLeft, hasRight));
        Length = checked(Length + count);
        if (hasLeft) left += count;
        if (hasRight) right += count;
    }

    void Change(long a, long b)
    {
        if (a == 0 && b == 0) return;
        Changes.Add(Length);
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

    // Myers with a bounded frontier. A trace of at most ~8 MiB avoids quadratic
    // work for unrelated binaries. Always compare actual bytes in the viewport.
    const int MaxDistance = 1024;
    public static Alignment Compare(Version a, Version b, CancellationToken token, bool againstOriginal = false)
    {
        var result = new Alignment();
        var x = new Reader(a, token);
        var y = new Reader(b, token);
        if (againstOriginal)
        {
            foreach (var span in a.Unchanged())
            {
                token.ThrowIfCancellationRequested();
                result.CompareRange(x, y, span.Start, span.Source, token);
                result.Add(span.Count);
            }
        }
        result.CompareRange(x, y, a.Length, b.Length, token);
        return result;
    }

    void CompareRange(Reader x, Reader y, long endA, long endB, CancellationToken token)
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
        if (n == 0 || m == 0) Change(n, m);
        else if (Math.Abs(n - m) > MaxDistance || !AlignMiddle(x, y, left, right, n, m, token))
        {
            Approximate = true;
            Change(n, m);
        }
        Add(suffix);
    }

    bool AlignMiddle(Reader a, Reader b, long startA, long startB, long n, long m, CancellationToken token)
    {
        // At distance d, index i represents diagonal k = 2*i - d.
        var trace = new List<long[]> { new long[] { 0 } };
        for (int d = 1; d <= MaxDistance; d++)
        {
            token.ThrowIfCancellationRequested();
            var previous = trace[^1];
            var current = new long[d + 1];
            trace.Add(current);
            for (int i = 0; i <= d; i++)
            {
                long x = Down(previous, i) ? previous[i] : previous[i - 1] + 1;
                long y = x - (2 * i - d);
                long same = Common(a, b, startA + x, startB + y, Math.Min(n - x, m - y));
                current[i] = x + same;
                if (x + same != n || y + same != m) continue;
                // Walk the shortest path backwards, retaining just its equal spans.
                var matches = new Stack<(long X, long Y, long Size)>();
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
        readonly byte[] cache = new byte[128 * 1024];
        long start = -1;
        int length;

        int Load(long offset)
        {
            long block = offset / cache.Length * cache.Length;
            if (block != start)
            {
                token.ThrowIfCancellationRequested();
                length = data.Read(block, cache);
                start = block;
            }
            return (int)(offset - block);
        }

        public ReadOnlySpan<byte> Forward(long offset)
        {
            int i = Load(offset);
            return cache.AsSpan(i, length - i);
        }

        public ReadOnlySpan<byte> Back(long end) => cache.AsSpan(0, Load(end - 1) + 1);
    }
}
