using System.Collections;

namespace HexEditor;

/// <summary>Starts of changed regions in aligned cells. For positional comparisons
/// keep one entry per nonempty block, even if every other byte is different.</summary>
internal sealed class ChangeIndex(Version? left, Version? right) : IEnumerable<long>
{
    readonly record struct Page(long First, long Before, long Left, long Right, int Length);
    readonly List<Page> pages = [];
    static readonly int[] Single = [0];
    int[] cachedStarts = [];
    int cachedPage = -1;
    public long Count { get; private set; }

    // A gap changes the mapping and cannot be expanded by reading paired bytes.
    internal void AddGap(long cell)
    {
        pages.Add(new Page(cell, Count, 0, 0, 0));
        Count++;
    }

    // Adjacent anchors in a log can delimit millions of tiny substitutions.
    // Combine their index entries while both streams use the same diagonal.
    internal void AddPaired(long cell, long a, long b, int length = 1, int count = 1)
    {
        if (pages.Count != 0)
        {
            var last = pages[^1];
            long delta = cell - last.First;
            if (last.Length > 0 && delta + length <= 128 * 1024 &&
                a - last.Left == delta && b - last.Right == delta)
            {
                pages[^1] = last with { Length = (int)delta + length };
                Count += count;
                return;
            }
        }
        pages.Add(new Page(cell, Count, a, b, length));
        Count += count;
    }

    // Carry the previous byte's state across block boundaries. A region crossing
    // a boundary must be visited only once in either direction.
    internal bool AddBlock(long cell, long a, long b, ReadOnlySpan<byte> x, ReadOnlySpan<byte> y, bool changed)
    {
        if (x.SequenceEqual(y)) return false;
        int first = -1;
        int count = 0;
        for (int i = 0; i < x.Length; i++)
        {
            bool different = x[i] != y[i];
            if (different && !changed)
            {
                if (first < 0) first = i;
                count++;
            }
            changed = different;
        }
        if (first >= 0)
        {
            // Singletons need no further I/O to navigate.
            int length = count == 1 ? 1 : x.Length - first;
            AddPaired(cell + first, a + first, b + first, length, count);
        }
        return changed;
    }

    int[] Load(int index)
    {
        var page = pages[index];
        if (page.Length <= 1) return Single;
        if (cachedPage == index) return cachedStarts;

        var a = left!.Bytes(page.Left, page.Length);
        var b = right!.Bytes(page.Right, page.Length);
        long end = index + 1 < pages.Count ? pages[index + 1].Before : Count;
        var starts = new int[(int)(end - page.Before)];
        int count = 0;
        for (int i = 0; i < page.Length; i++)
        {
            if (a[i] == b[i] || (i > 0 && a[i - 1] != b[i - 1])) continue;
            if (count == starts.Length) throw new IOException("File changed. Compare the files again.");
            starts[count++] = i;
        }
        if (count != starts.Length || starts[0] != 0) throw new IOException("File changed. Compare the files again.");
        cachedPage = index;
        return cachedStarts = starts;
    }

    public (long Cell, long Number) Jump(long cell, int step)
    {
        if (Count == 0) throw new InvalidOperationException("No differences");
        // Upper bound on the first change of each page, then on the local offsets.
        int lo = 0, hi = pages.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (pages[mid].First <= cell) lo = mid + 1;
            else hi = mid;
        }
        int index = Math.Max(0, lo - 1);
        var offsets = Load(index);
        long distance = cell - pages[index].First;
        int i = Array.BinarySearch(offsets, (int)Math.Clamp(distance, -1, int.MaxValue));
        i = i >= 0 ? i + step : ~i + (step < 0 ? -1 : 0);
        if (i < 0 || i >= offsets.Length)
        {
            index = step > 0 ? (index + 1) % pages.Count : index == 0 ? pages.Count - 1 : index - 1;
            offsets = Load(index);
            i = step > 0 ? 0 : offsets.Length - 1;
        }
        return (pages[index].First + offsets[i], pages[index].Before + i + 1);
    }

    public IEnumerator<long> GetEnumerator()
    {
        for (int i = 0; i < pages.Count; i++)
            foreach (int offset in Load(i))
                yield return pages[i].First + offset;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
