using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace search.Models
{
    internal sealed partial class DriveNodeIndex
    {
        // A window needs one ID per indexed row. Keep one buffer across worker
        // threads instead of retaining a rounded-up ArrayPool bucket per thread.
        // Overlapping queries take exclusive ownership of separate arrays.
        sealed class WindowBuffers(int capacity)
        {
            public readonly int[] Ids = GC.AllocateUninitializedArray<int>(capacity);
            public readonly SearchModel.ScalarBuffers Scalars = new();
        }

        WindowBuffers windowBuffers;

        WindowBuffers TakeWindowBuffers(int capacity)
        {
            var buffers = Interlocked.Exchange(ref windowBuffers, null);
            if (buffers != null && buffers.Ids.Length >= capacity && buffers.Ids.Length / 2 <= capacity)
                return buffers;
            // Leave room for live additions without resizing on every new file.
            int spare = Math.Min(8192, capacity / 16);
            if (capacity > Array.MaxLength - spare) spare = 0;
            return new WindowBuffers(capacity + spare);
        }

        // Capture the bases and their live overlays once, exactly as FilterSnapshot
        // does. IDs are local to this query. Positive IDs address a page and slot,
        // complemented IDs refer to overlay, archive and other conventional nodes.
        internal bool TryPackedWindow(NodeFilter filter, Comparison<INode> compare,
            string sort, int limit, Func<bool> canceled,
            out List<INode> window, out bool truncated)
        {
            window = null;
            truncated = false;
            var snapshot = shards;
            if (!Array.Exists(snapshot, s => s.Base.Packed != null)) return false;
            var sources = snapshot.Select(s => (Shard: s, Changes: s.Delta.ToArray())).ToArray();
            int capacity = sources.Sum(s => checked(s.Shard.Base.Count + s.Changes.Length));
            var buffers = TakeWindowBuffers(capacity);
            try
            {
                var query = new PackedQuery(buffers.Ids, filter, canceled);
                foreach (var (shard, changes) in sources)
                {
                    if (canceled()) return true;
                    if (shard.Base.Packed is { } packed)
                    {
                        var skip = shard.ShadowedIndices(changes, canceled);
                        if (skip == null) return true;
                        query.IncludePages(packed, skip);
                    }
                    else
                    {
                        var skip = changes.Select(c => c.Key).ToHashSet(NodePath.KeyComparer);
                        IEnumerable<INode> source = shard.DenseNodes is { } dense ? dense : shard.Base;
                        int seen = 0;
                        foreach (var node in source)
                        {
                            if ((++seen & 4095) == 0 && canceled()) return true;
                            if (skip.Count == 0 || !skip.Contains(node)) query.IncludeNode(node);
                        }
                    }
                    foreach (var change in changes)
                        if (change.Value.Node is { } node) query.IncludeNode(node);
                }
                if (canceled()) return true;
                truncated = query.Count > limit;
                window = query.Select(compare, sort, limit, buffers.Scalars);
                return true;
            }
            finally { Interlocked.CompareExchange(ref windowBuffers, buffers, null); }
        }

        sealed class PackedQuery
        {
            readonly int[] ids;
            readonly List<PackedRows.Page> pages = new();
            readonly List<INode> ordinary = new();
            readonly NodeFilter filter;
            readonly Func<bool> canceled;
            int count;
            public int Count => count;

            public PackedQuery(int[] ids, NodeFilter filter, Func<bool> canceled)
            {
                this.ids = ids;
                this.filter = filter.MatchesAll ? null : filter;
                this.canceled = canceled;
            }

            public void IncludeNode(INode node)
            {
                if (filter != null && !filter.Matches(node)) return;
                ids[count++] = ~ordinary.Count;
                ordinary.Add(node);
            }

            public void IncludePages(PackedRows rows, List<int> skip)
            {
                int offset = pages.Count;
                pages.AddRange(rows.Pages);
                Parallel.For(0, rows.Pages.Length, () => new PackedFile(), (p, state, cursor) =>
                {
                    if (canceled()) state.Stop();
                    else IncludePage(rows.Pages[p], checked((offset + p) * PackedRows.Capacity), skip, cursor);
                    return cursor;
                }, _ => { });
            }

            void IncludePage(PackedRows.Page page, int start, List<int> skip, PackedFile cursor)
            {
                int at = skip.BinarySearch(page.First);
                if (at < 0) at = ~at;
                int next = at < skip.Count ? skip[at] - page.First : int.MaxValue;
                if (filter == null && next >= page.Count)
                {
                    int dest = Interlocked.Add(ref count, page.Count) - page.Count;
                    for (int i = 0; i < page.Count; i++) ids[dest + i] = start + i;
                    return;
                }
                Span<int> matches = stackalloc int[PackedRows.Capacity];
                var matcher = new NodeFilter.PageMatcher(filter);
                int found = 0;
                for (int i = 0; i < page.Count; i++)
                {
                    if (i == next)
                    {
                        next = ++at < skip.Count ? skip[at] - page.First : int.MaxValue;
                        continue;
                    }
                    if (filter == null || matcher.Matches(page, i, cursor))
                        matches[found++] = start + i;
                }
                if (found != 0)
                    matches[..found].CopyTo(ids.AsSpan(Interlocked.Add(ref count, found) - found, found));
            }

            INode Get(int id, PackedFile onMiss = null) => id < 0 ? ordinary[~id]
                : pages[id / PackedRows.Capacity].Get(id % PackedRows.Capacity, onMiss);

            INode Read(int id, PackedFile cursor) => id < 0 ? ordinary[~id]
                : pages[id / PackedRows.Capacity].Read(id % PackedRows.Capacity, cursor);

            // Read scalar keys straight from the record during the parallel sweep.
            // Directory aggregates and live overlays still belong to ordinary nodes.
            Func<int, ulong> ScalarKey(string sort)
            {
                var scalar = SearchModel.SortScalarKey(sort);
                if (scalar == null) return null;
                bool descending = sort[0] == '+';
                bool size = sort.AsSpan(1).SequenceEqual(nameof(INode.Size));
                bool date = sort.AsSpan(1).SequenceEqual(nameof(INode.LastChangeTime));
                return id =>
                {
                    if (id < 0) return scalar(ordinary[~id]);
                    var page = pages[id / PackedRows.Capacity];
                    ref var entry = ref page.Entries[id % PackedRows.Capacity];
                    if (entry.Parent < 0) return scalar(page.Folder(~entry.Parent));
                    ulong key = date ? (ulong)entry.Modified.Ticks : size ? entry.Size : 1;
                    return descending ? ulong.MaxValue - key : key;
                };
            }

            // During threshold selection the right operand stays fixed for a
            // whole range. Consecutive siblings usually have the same ordering
            // against its folder. Cache just that comparison per worker.
            sealed class Operands
            {
                public readonly PackedFile Left = new(), Right = new();
                INode lastX, lastY;
                int order;

                public int CompareFolders(INode a, INode b)
                {
                    if (a.PathParent is not { } x || b.PathParent is not { } y)
                        return NodePath.ByFolderThenName.Compare(a, b);
                    if (!ReferenceEquals(lastX, x) || !ReferenceEquals(lastY, y))
                    {
                        order = NodePath.Compare(x, y);
                        lastX = x;
                        lastY = y;
                    }
                    return order != 0 ? order : SearchModel.CompareNames(a, b);
                }
            }

            public List<INode> Select(Comparison<INode> compare, string sort, int limit,
                SearchModel.ScalarBuffers buffers)
            {
                // Both comparison operands must be independent. No cursor may
                // escape the synchronous comparison. Content ranks use the
                // canonical object because content results are keyed by identity.
                using var scratch = new ThreadLocal<Operands>(static () => new());
                bool needsIdentity = sort is "+C" or "-C";
                bool folder = sort is "+Folder" or "-Folder";
                int Compare(int a, int b)
                {
                    var pair = scratch.Value;
                    if (needsIdentity) return compare(Get(a, pair.Left), Get(b, pair.Right));
                    var left = Read(a, pair.Left);
                    var right = Read(b, pair.Right);
                    if (!folder) return compare(left, right);
                    return sort[0] == '+' ? pair.CompareFolders(left, right) : pair.CompareFolders(right, left);
                }
                var selected = compare == null ? new ArraySegment<int>(ids, 0, Math.Min(limit, count)).ToList()
                    : SearchModel.SelectTopCore<int>(new ArraySegment<int>(ids, 0, count), Compare,
                        limit, canceled, ScalarKey(sort), buffers);
                if (selected == null || canceled()) return null;
                var result = new List<INode>(selected.Count);
                if (selected.Count < 4096)
                {
                    foreach (var id in selected) result.Add(Get(id));
                    return result;
                }
                // Date order often touches every page in a random order. Fill
                // disjoint ranges concurrently without mutating the list size.
                CollectionsMarshal.SetCount(result, selected.Count);
                Parallel.ForEach(Partitioner.Create(0, selected.Count, 2048), (range, state) =>
                {
                    if (canceled()) { state.Stop(); return; }
                    var target = CollectionsMarshal.AsSpan(result);
                    for (int i = range.Item1; i < range.Item2; i++) target[i] = Get(selected[i]);
                });
                return canceled() ? null : result;
            }
        }
    }
}
