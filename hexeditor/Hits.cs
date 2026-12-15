namespace HexEditor;

/// <summary>Store a cumulative count per matching block, not a long per match.
/// Expand only the block requested by the viewport or a jump to hit N.</summary>
internal sealed class Hits
{
    const int Block = 64 * 1024;
    readonly Version version;
    readonly byte[] pattern;
    readonly List<(long Offset, long Total)> index = [];
    readonly List<int>[] pages = [[], []];
    readonly long[] cached = [-1, -1];
    public long Count => index.Count == 0 ? 0 : index[^1].Total;
    public int Width => pattern.Length;

    public Hits(Version version, byte[] pattern, CancellationToken token)
    {
        this.version = version;
        this.pattern = pattern;
        if (pattern.Length is 0 or > Block) throw new ArgumentException("Search for 1 to 65,536 bytes.");
        var buffer = new byte[Block + Width - 1];
        for (long offset = 0; offset <= version.Length - Width; offset += Block)
        {
            token.ThrowIfCancellationRequested();
            int count = Scan(offset, buffer, null);
            if (count > 0) index.Add((offset, Count + count));
        }
    }

    int Scan(long offset, byte[] buffer, List<int>? results)
    {
        var bytes = buffer.AsSpan(0, version.Read(offset, buffer));
        int count = 0, start = 0;
        while (bytes[start..].IndexOf(pattern) is int match && match >= 0)
        {
            results?.Add(start + match);
            start += match + 1; // overlapping occurrences
            count++;
        }
        return count;
    }

    // A hit can cross a block boundary. Keep both neighbors to avoid
    // rescanning each block once per displayed byte at that boundary.
    List<int> Load(long offset)
    {
        int slot = (int)(offset / Block % 2);
        var offsets = pages[slot];
        if (cached[slot] != offset)
        {
            offsets.Clear();
            Scan(offset, new byte[Block + Width - 1], offsets);
            cached[slot] = offset;
        }
        return offsets;
    }

    public long Offset(long hit)
    {
        if (hit == 0) return 0;
        if (hit < 1 || hit > Count) throw new ArgumentOutOfRangeException(nameof(hit));
        int lo = 0, hi = index.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (index[mid].Total < hit) lo = mid + 1;
            else hi = mid;
        }
        var offsets = Load(index[lo].Offset);
        long local = hit - (lo == 0 ? 0 : index[lo - 1].Total) - 1;
        if (local >= offsets.Count) throw new IOException("File changed. Run the search again.");
        return index[lo].Offset + offsets[(int)local];
    }

    public bool Contains(long position)
    {
        if (Count == 0) return false;
        long block = position / Block * Block;
        var offsets = Load(block);
        int i = offsets.BinarySearch((int)(position - block));
        if (i >= 0) return true;
        if (~i > 0) return position - block - offsets[~i - 1] < Width;
        if (block == 0 || position - block >= Width - 1) return false;
        offsets = Load(block - Block);
        return offsets.Count != 0 && position - (block - Block) - offsets[^1] < Width;
    }
}
