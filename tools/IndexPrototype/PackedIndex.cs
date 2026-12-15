using System.Collections.Concurrent;
using System.Text;
using search.Models;

namespace IndexPrototype;

// Immutable prototype. ID 0 is the drive root. Stored names are adjacent
// UTF-16 slices, so the search and culture-aware comparison use spans.
internal sealed partial class PackedIndex
{
    readonly record struct Link(int Parent, int Start, int Hash);
    readonly Link[] links;
    readonly char[] text;
    readonly DateTime[] modified;
    readonly ulong[] sizes;
    readonly uint[] counts;
    readonly FileAttributes[] attributes;
    readonly int[] slots;
    readonly byte[] fingerprints;
    int Count => modified.Length;

    public PackedIndex(Corpus source)
    {
        int n = source.Count;
        links = new Link[n + 1]; // Sentinel supplies the final name's end.
        text = new char[source.Bytes]; // UTF-8 bytes bound the UTF-16 code unit count.
        modified = new DateTime[n];
        sizes = new ulong[n];
        counts = new uint[n];
        attributes = new FileAttributes[n];
        int capacity = 4;
        while ((long)capacity * 7 / 10 < n) capacity = checked(capacity * 2);
        slots = new int[capacity];
        fingerprints = new byte[capacity];

        int next = 0;
        for (int i = 0; i < n; i++)
        {
            int parent = Corpus.Parent(i);
            int start = next;
            next += Encoding.UTF8.GetChars(source.Name(i), text.AsSpan(start));
            var meta = Corpus.Metadata(i);
            attributes[i] = meta.Attributes;
            modified[i] = meta.LastChangeTime;
            sizes[i] = meta.Size;
            counts[i] = meta.IsDirectory ? 0u : 1u;
            // Same incremental FNV hash as NodePath. The root includes its separator.
            uint hash = i == 0 ? 2166136261u : (uint)links[parent].Hash;
            if (parent > 0) hash = (hash ^ PathText.Sep) * 16777619u;
            foreach (char c in text.AsSpan(start, next - start))
                hash = (hash ^ (PathText.IgnoreCase ? char.ToUpperInvariant(c) : c)) * 16777619u;
            links[i] = new(parent, start, (int)hash);
        }
        links[n] = new(-1, next, 0);
        for (int i = n - 1; i > 0; --i)
        {
            int parent = links[i].Parent;
            sizes[parent] += sizes[i];
            counts[parent] += IsDirectory(i) ? 1 + counts[i] : 1;
        }
        for (int i = 0; i < n; ++i) Insert(i);
    }

    bool IsDirectory(int i) => (attributes[i] & FileAttributes.Directory) != 0;
    ReadOnlySpan<char> Name(int i) => text.AsSpan(links[i].Start, links[i + 1].Start - links[i].Start);

    // Mirror DriveNodeIndex's load factor, probe sequence and fingerprint.
    static byte Fingerprint(uint h) => (byte)((h >> 24) ^ (h >> 8));
    static int Step(uint h) => (int)(((h >> 16) ^ h) | 1);
    void Insert(int id)
    {
        uint h = (uint)links[id].Hash;
        int mask = slots.Length - 1;
        int at = (int)h & mask;
        while (slots[at] != 0)
        {
            int other = slots[at] - 1;
            if (fingerprints[at] == Fingerprint(h) && links[id].Parent == links[other].Parent
                && PathText.Equal(Name(id), Name(other)))
                throw new InvalidDataException("Duplicate path in corpus");
            at = (at + Step(h)) & mask;
        }
        slots[at] = id + 1;
        fingerprints[at] = Fingerprint(h);
    }

    public int Find(string path)
    {
        uint h = (uint)NodePath.KeyHashCode(path);
        int mask = slots.Length - 1;
        for (int at = (int)h & mask; slots[at] != 0; at = (at + Step(h)) & mask)
            if (fingerprints[at] == Fingerprint(h) && Matches(slots[at] - 1, path))
                return slots[at] - 1;
        return -1;
    }

    bool Matches(int id, ReadOnlySpan<char> path)
    {
        while (id > 0)
        {
            var name = Name(id);
            if (!path.EndsWith(name, PathText.Comparison)) return false;
            path = path[..^name.Length];
            id = links[id].Parent;
            if (id > 0)
            {
                if (path.IsEmpty || path[^1] != PathText.Sep) return false;
                path = path[..^1];
            }
        }
        return PathText.Equal(path, Name(0));
    }

    // Only the two query types used by the experiment. No INodes during scans.
    public List<int> Filter(string needle, bool ancestors) => Collect(
        i => Name(i).Contains(needle, StringComparison.OrdinalIgnoreCase), ancestors: ancestors);

    List<int> Collect(Func<int, bool> include, int maximum = int.MaxValue, bool ancestors = false)
    {
        var chunks = new List<List<int>>();
        int total = 0;
        Parallel.ForEach(Partitioner.Create(0, Count, 16384), () => new List<int>(),
            (range, state, local) =>
            {
                int before = local.Count;
                int lastParent = -1;
                bool inherited = false;
                for (int i = range.Item1; i < range.Item2; i++)
                {
                    // Neighboring siblings can share a single walk up the tree.
                    if (ancestors && links[i].Parent != lastParent)
                    {
                        lastParent = links[i].Parent;
                        inherited = false;
                        for (int p = lastParent; p >= 0; p = links[p].Parent)
                            if (include(p)) { inherited = true; break; }
                    }
                    if (inherited || include(i)) local.Add(i);
                }
                if (Interlocked.Add(ref total, local.Count - before) > maximum) state.Stop();
                return local;
            }, local => { if (local.Count != 0) lock (chunks) chunks.Add(local); });
        if (chunks.Count == 1) return chunks[0];
        var result = new List<int>(total);
        foreach (var chunk in chunks) result.AddRange(chunk);
        return result;
    }

    int Depth(int id)
    {
        int n = 0;
        for (; id >= 0; id = links[id].Parent) n++;
        return n;
    }

    int CompareDirectories(int a, int da, int b, int db)
    {
        if (a == b) return 0;
        if (da > db)
        {
            int c = CompareDirectories(links[a].Parent, da - 1, b, db);
            return c != 0 ? c : 1;
        }
        if (da < db)
        {
            int c = CompareDirectories(a, da, links[b].Parent, db - 1);
            return c != 0 ? c : -1;
        }
        int parents = CompareDirectories(links[a].Parent, da - 1, links[b].Parent, db - 1);
        return parents != 0 ? parents : Name(a).CompareTo(Name(b), NodePath.ComponentOrder);
    }

    int CompareFolders(int a, int b)
    {
        int x = links[a].Parent, y = links[b].Parent;
        int c = x == y ? 0 : CompareDirectories(x, Depth(x), y, Depth(y));
        return c != 0 ? c : Name(a).CompareTo(Name(b), NodePath.NameOrder);
    }

    // Same sampled quantile as SearchModel.SelectTop, using int IDs. An unlucky
    // sample falls back to an exact bounded heap rather than dropping results.
    public int[] Window(bool folder, int limit)
    {
        Comparison<int> compare = folder ? CompareFolders : (a, b) => modified[b].CompareTo(modified[a]);
        if (Count <= limit)
        {
            // A complete result needs no threshold. Sampling just below the
            // maximum would send almost every such query to the heap fallback.
            var all = Enumerable.Range(0, Count);
            if (!folder) return all.OrderByDescending(i => modified[i]).ToArray();
            var order = Comparer<int>.Create(compare);
            return Count <= 4096 ? all.OrderBy(i => i, order).ToArray()
                : all.AsParallel().OrderBy(i => i, order).ToArray();
        }
        int stride = Math.Max(1, Count >> 12);
        var sample = new List<int>();
        for (int i = 0; i < Count; i += stride) sample.Add(i);
        sample.Sort(compare);
        int cut = sample[(int)Math.Min(sample.Count - 1.0, sample.Count * 1.5 * limit / Count)];
        int cap = limit * 3 + 1024;
        var ids = Collect(i => compare(i, cut) <= 0, cap);
        if (ids.Count < limit || ids.Count > cap)
        {
            var heap = new PriorityQueue<int, int>(Comparer<int>.Create((a, b) => compare(b, a)));
            for (int i = 0; i < Count; i++)
                if (heap.Count < limit) heap.Enqueue(i, i);
                else heap.EnqueueDequeue(i, i);
            var result = new int[limit];
            for (int i = limit - 1; i >= 0; i--) result[i] = heap.Dequeue();
            return result;
        }
        if (folder)
            return ids.AsParallel().OrderBy(i => i, Comparer<int>.Create(compare)).Take(limit).ToArray();

        // Read each candidate's timestamp once before the final sort.
        var pairs = ids.ConvertAll(i => (Date: modified[i], Id: i));
        pairs.Sort((a, b) => b.Date.CompareTo(a.Date));
        var window = new int[limit];
        for (int i = 0; i < limit; i++) window[i] = pairs[i].Id;
        return window;
    }

    // Build actual FileNodes only for a published window and its ancestors.
    // These are detached snapshots, not handles retaining the entire old index.
    public INode[] Detach(int[] ids)
    {
        var directories = new Dictionary<int, FileNode>();
        FileNode Materialize(int id)
        {
            bool directory = IsDirectory(id);
            if (directory && directories.TryGetValue(id, out var existing)) return existing;
            var node = FileNode.Create(Name(id).ToString(), new NodeMetadataSnapshot(attributes[id], sizes[id], modified[id]));
            if (id > 0) node.LinkTo(Materialize(links[id].Parent));
            if (directory)
            {
                node.AddSize(sizes[id]);
                node.AddCountDelta(counts[id]);
                directories.Add(id, node);
            }
            return node;
        }
        return Array.ConvertAll<int, INode>(ids, id => Materialize(id));
    }
}
