using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace search.Models
{
    /// <summary>
    /// Directory paths asked whether they contain a path: a path is covered when it is one
    /// of them or lies below one. The answer comes from hash lookups of the path's own
    /// leading folders - only those exactly as long as one of the directories - so it does
    /// not grow with the number of directories, and a path outside the text they all start
    /// with is rejected by one comparison. Follows the platform's path rules (PathText).
    /// Not for concurrent changes; any number of threads may ask while nothing changes.
    /// </summary>
    internal sealed class PathTreeSet
    {
        readonly HashSet<string> paths = new(PathText.Comparer);
        readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup;
        string common;
        int shortest = int.MaxValue, longest;
        bool[] lengths = new bool[128]; //Which lengths the directories have
        bool anyRoot; //"/" or "C:\": the separator that ends it belongs to the paths below it

        public PathTreeSet() => lookup = paths.GetAlternateLookup<ReadOnlySpan<char>>();

        /// <param name="directories">Paths without a trailing separator, but for a bare root</param>
        public PathTreeSet(IEnumerable<string> directories) : this()
        {
            foreach (var directory in directories) Add(directory);
        }

        public int Count => paths.Count;

        public void Add(string directory)
        {
            if (string.IsNullOrEmpty(directory) || !paths.Add(directory)) return;
            shortest = Math.Min(shortest, directory.Length);
            longest = Math.Max(longest, directory.Length);
            if (directory.Length >= lengths.Length)
                Array.Resize(ref lengths, Math.Max(directory.Length + 1, lengths.Length * 2));
            lengths[directory.Length] = true;
            anyRoot |= directory[^1] == PathText.Sep;
            if (common == null)
            {
                common = directory;
                return;
            }
            var same = 0;
            while (same < common.Length && same < directory.Length && common[same] == directory[same]) same++;
            if (same < common.Length) common = common.Substring(0, same);
        }

        public void Clear()
        {
            paths.Clear();
            common = null;
            shortest = int.MaxValue;
            longest = 0;
            anyRoot = false;
            Array.Clear(lengths);
        }

        /// <summary>The path is one of the directories or lies below one</summary>
        public bool Covers(string path)
        {
            if (path == null || path.Length < shortest || !path.StartsWith(common ?? "", PathText.Comparison))
                return false;
            //A directory covers the path when it is the whole path or ends where one of the
            //path's separators stands (a bare root: right after its own)
            var text = path.AsSpan();
            for (var at = path.IndexOf(PathText.Sep, anyRoot ? shortest - 1 : shortest); at >= 0 && at <= longest;
                at = at + 1 < path.Length ? path.IndexOf(PathText.Sep, at + 1) : -1)
            {
                if (at >= shortest && lengths[at] && lookup.Contains(text.Slice(0, at))) return true;
                if (anyRoot && at < longest && lengths[at + 1] && lookup.Contains(text.Slice(0, at + 1))) return true;
            }
            return path.Length <= longest && lengths[path.Length] && lookup.Contains(text);
        }
    }

    /// <summary>
    /// Path identity, ordering and containment for INodes without materializing full-path
    /// strings. A node's canonical path is its PathParent chain of names on top of the
    /// terminal node's FullName ("C:\" for MFT roots/orphans, a stored path for
    /// FileNode/ZipNode); the terminal string itself decomposes into a base prefix plus
    /// '\'-separated segments, so two nodes with the same textual path are equal no matter
    /// how they are represented. KeyComparer lets a single dictionary be keyed by nodes
    /// (no path strings held) yet still be queried by plain path strings.
    /// </summary>
    internal static class NodePath
    {
        // Caps walks over corrupt parent cycles; mirrors the old FullName depth cap.
        // Materialize, hashing, equality and ordering all cut over to the same fallback
        // at the same depth, so they stay mutually consistent even for degenerate chains.
        const int MaxWalk = 256;

        /// <summary>
        /// Ordering of one path COMPONENT. Every component of every path passes through
        /// here, so the rule is chosen by measurement: a culture-aware collation costs
        /// ~2.3x per comparison (cs-CZ, 2M nodes: bounded window sort 270 -> 622 ms, full
        /// index threshold scan 3 -> 41 ms), which is a visible slowdown of the path and
        /// folder sorts. Case-insensitive, like everything else about Windows paths.
        /// </summary>
        internal const StringComparison ComponentOrder = StringComparison.CurrentCultureIgnoreCase;

        /// <summary>
        /// Ordering of a leaf NAME the way the user reads it in a column. This comparison
        /// was already culture-aware, so keeping the collation and only dropping case
        /// sensitivity costs nothing (measured slightly faster than the previous
        /// case-sensitive compare) - accented names keep their alphabet position instead
        /// of falling to the end in code-point order.
        /// </summary>
        internal const StringComparison NameOrder = StringComparison.CurrentCultureIgnoreCase;

        //Path IDENTITY (KeyEquals/KeyHashCode and the Leaf/Component helpers) stays
        //ordinal-ignore-case: it keys the index, so it must match its hash exactly and must
        //never merge two paths a culture collator happens to call equal.
        public static readonly IEqualityComparer<object> KeyComparer = new PathKeyComparer();
        public static readonly IComparer<INode> ByPath = Comparer<INode>.Create(Compare);
        public static readonly IComparer<INode> ByFolderThenName =
            Comparer<INode>.Create((a, b) =>
            {
                var c = a.PathParent is { } x && b.PathParent is { } y
                    ? Compare(x, y) : CompareCursors(Cursor.Folder(a), Cursor.Folder(b));
                return c != 0 ? c : CompareNames(a, b);
            });

        internal static int CompareNames(INode a, INode b)
            => NeedsBuffer(a) || NeedsBuffer(b)
                ? Cursor.CompareBuffered(Cursor.Leaf(a), Cursor.Leaf(b), NameOrder)
                : a.NameSpan.CompareTo(b.NameSpan, NameOrder);

        static bool NeedsBuffer(INode node) => OperatingSystem.IsLinux() && node is PackedFile { NeedsNameBuffer: true };

        /// <summary>
        /// Filesystem root of a node without materializing a chained MFT path.
        /// </summary>
        internal static string RootOf(INode n)
        {
            var terminal = n;
            for (var guard = 0; terminal.PathParent != null && guard < MaxWalk; guard++)
                terminal = terminal.PathParent;
            try { return FsRoots.RootOf(terminal.FullName); }
            catch { return null; }
        }

        /// <summary>
        /// Build the full path of a chained node: terminal path + '\'-joined names.
        /// This is the single definition of a chained node's FullName - hashing,
        /// equality and ordering mirror this walk exactly.
        /// </summary>
        public static string Materialize(INode n)
        {
            if (n.PathParent == null || n is FileNode or PackedFile) return n.FullName;

            var names = new List<string>(8);
            var m = n;
            while (m.PathParent != null && names.Count < MaxWalk)
            {
                names.Add(m.Name);
                m = m.PathParent;
            }

            var prefix = m.PathParent == null ? m.FullName : m.Name; // Name only when the cycle guard tripped
            var result = new StringBuilder(prefix.Length + names.Count * 12).Append(prefix);
            for (var i = names.Count - 1; i >= 0; i--)
            {
                if (result.Length == 0 || result[^1] != PathText.Sep) result.Append(PathText.Sep);
                result.Append(names[i]);
            }
            return result.ToString();
        }

        /// <summary>
        /// Same order as comparing FullName strings component-wise with OrdinalIgnoreCase
        /// (a folder always groups with its content), computed from the chains alone.
        /// </summary>
        public static int Compare(INode a, INode b)
            => ReferenceEquals(a, b) ? 0 : CompareCursors(Cursor.For(a), Cursor.For(b));

        static int CompareCursors(Cursor x, Cursor y) => CompareAligned(x, x.Count(), y, y.Count());

        static int CompareAligned(Cursor x, int dx, Cursor y, int dy)
        {
            // The longer path's extra segments make it sort after its own prefix
            if (dx > dy) { var c = CompareAligned(x.Up(), dx - 1, y, dy); return c != 0 ? c : 1; }
            if (dx < dy) { var c = CompareAligned(x, dx, y.Up(), dy - 1); return c != 0 ? c : -1; }
            if (x.SameAs(y)) return 0;
            if (dx == 0) return x.Span.CompareTo(y.Span, ComponentOrder);

            var parents = CompareAligned(x.Up(), dx - 1, y.Up(), dy - 1);
            return parents != 0 ? parents : x.CompareSegment(y);
        }

        /// <summary>
        /// Path equality regardless of representation (chain node, path-backed node)
        /// </summary>
        public static bool PathEquals(INode a, INode b)
            => ReferenceEquals(a, b) || CursorsEqual(Cursor.For(a), Cursor.For(b));

        static bool PathEquals(INode a, string path) => CursorsEqual(Cursor.For(a), Cursor.ForString(path));

        static bool CursorsEqual(Cursor x, Cursor y)
        {
            for (var guard = 0; guard < MaxWalk * 2; guard++)
            {
                if (x.SameAs(y)) return true;
                bool xb = x.IsBase, yb = y.IsBase;
                if (xb || yb) return xb && yb && x.Span.Equals(y.Span, PathText.Comparison);
                if (!x.SegmentEquals(y)) return false;
                x = x.Up();
                y = y.Up();
            }
            return string.Equals(x.MaterializeRest(), y.MaterializeRest(), PathText.Comparison);
        }

        /// <summary>
        /// True when the node lies strictly below dir. Chained ancestors match by identity
        /// (they are the indexed instances); a path-backed node - or a chain rooted in one -
        /// falls back to the textual prefix, exactly like the old FullName.StartsWith.
        /// </summary>
        public static bool IsUnder(INode n, INode dir, string dirPrefixWithSlash)
            => IsUnder(n, dir, dirPrefixWithSlash, TerminalOf(dir));

        internal static INode TerminalOf(INode node)
        {
            for (var guard = 0; node?.PathParent != null && guard < MaxWalk; guard++)
                node = node.PathParent;
            return node;
        }

        internal static bool IsUnder(INode n, INode dir, string dirPrefixWithSlash, INode directoryTerminal)
        {
            // A stored path is conclusive. A root already ends with the separator,
            // so matching the prefix alone would also include the root itself.
            if (n.PathParent == null)
            {
                var path = n.FullName;
                return path.Length > dirPrefixWithSlash.Length && path.StartsWith(dirPrefixWithSlash, PathText.Comparison);
            }
            var m = n;
            for (var guard = 0; m.PathParent != null && guard < MaxWalk; guard++)
            {
                m = m.PathParent;
                if (dir != null && ReferenceEquals(m, dir)) return true;
            }
            //Within one immutable tree, the identity walk is conclusive. NodeFilter
            //caches the criterion's terminal once, keeping its normal hot loop unchanged.
            if (dir != null && ReferenceEquals(m, directoryTerminal)) return false;
            if (m.FullName.StartsWith(dirPrefixWithSlash, PathText.Comparison)) return true;

            //A live overlay can retain a child from the preceding scan while its
            //directory comes from the new one. Only mixed trees need path comparison.
            var target = dir != null ? Cursor.For(dir) : Cursor.ForDirectoryPrefix(dirPrefixWithSlash);
            var cursor = Cursor.For(n);
            for (var guard = 0; !cursor.IsBase && guard < MaxWalk * 2; guard++)
            {
                cursor = cursor.Up();
                if (CursorsEqual(cursor, target)) return true;
            }
            return false;
        }

        /// <summary>
        /// <see cref="IsUnder"/> against several directories in one chain walk - removing
        /// N sibling trees must not cost N passes over a chain (or N index scans upstream).
        /// dirs holds the directories' indexed nodes with KeyComparer, prefixes their
        /// paths with a trailing slash for the textual fallback.
        /// </summary>
        public static bool IsUnderAny(INode n, HashSet<object> dirs, IReadOnlyList<string> prefixes)
        {
            var m = n;
            for (var guard = 0; m.PathParent != null && guard < MaxWalk; guard++)
            {
                m = m.PathParent;
                if (dirs.Contains(m)) return true;
            }
            var full = m.FullName;
            for (var i = 0; i < prefixes.Count; i++)
                if (full.StartsWith(prefixes[i], PathText.Comparison)) return true;
            return false;
        }

        /// <summary>
        /// True when the node is one of the directories or lies below one - the membership
        /// test of a tree removal, run once for every indexed node. dirs holds the
        /// directories' indexed nodes with KeyComparer, paths the same directories as text.
        /// Chained nodes answer by identity (their path hash is cached); a path-backed node
        /// - or the path-backed end of a chain - is looked up in paths, which costs the same
        /// for one directory as for thousands. Hashing every path-backed node's whole path
        /// against dirs instead made one pass over a few million nodes take half a second.
        /// </summary>
        public static bool IsInAnyTree(INode n, HashSet<object> dirs, PathTreeSet paths)
        {
            var m = n;
            for (var guard = 0; m.PathParent != null && guard < MaxWalk; guard++)
            {
                if (dirs.Contains(m)) return true;
                m = m.PathParent;
            }
            return paths.Covers(m.FullName);
        }

        /// <summary>
        /// True when the node's immediate parent is dir (by identity or by path)
        /// </summary>
        public static bool HasParent(INode n, INode dir)
            => n.PathParent is INode p && dir != null && (ReferenceEquals(p, dir) || PathEquals(p, dir));

        /// <summary>
        /// The node's leaf name equals name; for path-backed nodes the stored path
        /// must end with '\' + name (same thing, no allocation)
        /// </summary>
        public static bool LeafEquals(INode n, string name)
            => n.PathParent != null
                ? n.NameSpan.Equals(name, PathText.Comparison)
                : n.FullName.Length > name.Length
                  && n.FullName[^(name.Length + 1)] == PathText.Sep
                  && n.FullName.EndsWith(name, PathText.Comparison);

        /// <summary>
        /// The node's leaf name ends with the suffix (e.g. ".exe"), without allocation
        /// </summary>
        public static bool LeafEndsWith(INode n, string suffix)
            => n.PathParent != null ? n.NameSpan.EndsWith(suffix, PathText.Comparison)
                : n.FullName.EndsWith(suffix, PathText.Comparison);

        /// <summary>
        /// True when some directory component of the path equals name
        /// (the equivalent of FullName.Contains("\" + name + "\"))
        /// </summary>
        public static bool HasPathComponent(INode n, string name)
        {
            var m = n;
            for (var guard = 0; m.PathParent != null && guard < MaxWalk; guard++)
            {
                m = m.PathParent;
                if (m.PathParent != null && string.Equals(m.Name, name, PathText.Comparison))
                    return true;
            }
            return m.FullName.Contains(PathText.Sep + name + PathText.Sep, PathText.Comparison);
        }

        // ------------------------------------------------------------------
        // Hashing - must equal HashChars over the node's FullName string
        // ------------------------------------------------------------------

        const uint FnvSeed = 2166136261;
        const uint FnvPrime = 16777619;

        static int HashPath(INode n) => n.TryGetPathHash(out var hash)
            ? hash : (int)HashUp(n, MaxWalk).Hash;

        /// <summary>Compute a path hash before an immutable node publishes its cached value.</summary>
        internal static int ComputePathHash(INode n) => (int)HashUp(n, MaxWalk).Hash;

        /// <summary>
        /// Compute a child's canonical path hash from an already finalized parent hash.
        /// MFT finalization processes directories top-down, so this avoids walking the
        /// complete ancestor chain independently for every one of millions of records.
        /// </summary>
        internal static int ComputeChildPathHash(INode parent, ReadOnlySpan<char> name)
            => (int)HashChars(ChildPrefixHash(parent), name);

        internal static uint ChildPrefixHash(INode parent)
        {
            if (parent == null) return FnvSeed;
            var hash = parent.TryGetPathHash(out var cached)
                ? (uint)cached : HashUp(parent, MaxWalk).Hash;
            var tail = parent.PathParent == null ? parent.FullName : parent.Name;
            if (string.IsNullOrEmpty(tail) || tail[^1] != PathText.Sep)
                hash = (hash ^ PathText.Sep) * FnvPrime;
            return hash;
        }

        // Case-sensitive Linux paths only. ASCII bytes equal their UTF-16 code units.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static int HashAsciiLeaf(uint hash, ReadOnlySpan<byte> name)
        {
            foreach (byte value in name) hash = (hash ^ value) * FnvPrime;
            return (int)hash;
        }

        static (uint Hash, char Last) HashUp(INode n, int budget)
        {
            var prefix = n.PathParent == null ? n.FullName : budget <= 0 ? n.Name : null;
            if (prefix != null)
                return (HashChars(FnvSeed, prefix), prefix.Length > 0 ? prefix[^1] : '\0');

            var (hash, last) = HashUp(n.PathParent, budget - 1);
            if (last != PathText.Sep)
            {
                hash = (hash ^ PathText.Sep) * FnvPrime;
                last = PathText.Sep;
            }
            var name = n.Name;
            return (HashChars(hash, name), name.Length > 0 ? name[^1] : last);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static uint HashChars(uint hash, ReadOnlySpan<char> s)
        {
            if (PathText.IgnoreCase)
            {
                foreach (var c in s) hash = (hash ^ char.ToUpperInvariant(c)) * FnvPrime;
            }
            else
            {
                foreach (var c in s) hash = (hash ^ c) * FnvPrime;
            }
            return hash;
        }

        internal static bool KeyEquals(object a, object b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is string sa)
                return b is string sb
                    ? string.Equals(sa, sb, PathText.Comparison)
                    : b is INode nb && PathEquals(nb, sa);
            if (a is INode na)
                return b is string s ? PathEquals(na, s) : b is INode n && PathEquals(na, n);
            return false;
        }

        internal static int KeyHashCode(object key) => key switch
        {
            string s => (int)HashChars(FnvSeed, s),
            INode n => HashPath(n),
            _ => 0
        };

        sealed class PathKeyComparer : IEqualityComparer<object>
        {
            public new bool Equals(object a, object b) => KeyEquals(a, b);

            public int GetHashCode(object key) => KeyHashCode(key);
        }

        // ------------------------------------------------------------------
        // Cursor - one path segment plus everything above it, walked leaf->root.
        // Chain mode follows PathParent; when the terminal node is reached its
        // FullName continues to decompose in string mode, so every node yields
        // the same segment sequence as its materialized path.
        // ------------------------------------------------------------------

        readonly struct Cursor
        {
            readonly INode node;   // Chain mode: segment = node.Name, invariant node.PathParent != null
            readonly int budget;   // Chain mode: remaining hops before the cycle guard cuts the chain
            readonly string s;     // String mode: the path prefix is s[0..end)
            readonly int end;
            readonly int firstSep; // Index of the first '\' in s (the root separator stays in the base)

            Cursor(INode node, int budget) { this.node = node; this.budget = budget; s = null; end = 0; firstSep = 0; }

            Cursor(string s, int end)
            {
                node = null;
                budget = 0;
                this.s = s;
                this.end = end;
                firstSep = s.IndexOf(PathText.Sep);
            }

            public static Cursor For(INode n)
                => n.PathParent != null ? new Cursor(n, MaxWalk) : ForString(n.FullName);

            public static Cursor ForString(string path) => new Cursor(path, path.Length);

            public static Cursor ForDirectoryPrefix(string path)
            {
                var end = path.Length;
                var rootEnd = path.IndexOf(PathText.Sep) + 1;
                while (end > rootEnd && path[end - 1] == PathText.Sep) end--;
                return new Cursor(path, end);
            }

            /// <summary>The node's path without its leaf segment (its folder); empty for a base-only path</summary>
            public static Cursor Folder(INode n)
            {
                var c = For(n);
                return c.IsBase ? ForString("") : c.Up();
            }

            public bool IsBase => node == null && (firstSep < 0 || end <= firstSep + 1);

            public static Cursor Leaf(INode node) => new(node, 0);

            public int CompareSegment(Cursor other) => NeedsBuffer(node) || NeedsBuffer(other.node)
                ? CompareBuffered(this, other, ComponentOrder) : Span.CompareTo(other.Span, ComponentOrder);

            public bool SegmentEquals(Cursor other) => NeedsBuffer(node) || NeedsBuffer(other.node)
                ? CompareBuffered(this, other, PathText.Comparison) == 0 : Span.Equals(other.Span, PathText.Comparison);

            // Lookups and sorts of published rows use shared views. Use independent
            // local buffers for their ASCII leaves, without allocating strings.
            public static int CompareBuffered(Cursor a, Cursor b, StringComparison order)
            {
                Span<char> left = stackalloc char[PackedRows.NameBufferSize];
                Span<char> right = stackalloc char[PackedRows.NameBufferSize];
                var x = a.node is PackedFile fileA ? fileA.ReadName(left) : a.Span;
                var y = b.node is PackedFile fileB ? fileB.ReadName(right) : b.Span;
                return x.CompareTo(y, order);
            }

            public ReadOnlySpan<char> Span
            {
                get
                {
                    if (node != null) return node.NameSpan;
                    if (IsBase) return s.AsSpan(0, end);
                    var sep = s.LastIndexOf(PathText.Sep, end - 1);
                    return s.AsSpan(sep + 1, end - sep - 1);
                }
            }

            public Cursor Up()
            {
                if (node != null)
                {
                    var p = node.PathParent;
                    if (p.PathParent == null) return ForString(p.FullName);
                    // Walked paths are acyclic and may exceed the MFT cycle guard.
                    if (budget <= 1) return ForString(p is FileNode ? p.FullName : p.Name);
                    return new Cursor(p, budget - 1);
                }
                var sep = s.LastIndexOf(PathText.Sep, end - 1);
                return new Cursor(s, sep == firstSep ? sep + 1 : sep);
            }

            public bool SameAs(Cursor y)
                => node != null
                    ? ReferenceEquals(node, y.node)
                    : y.node == null && ReferenceEquals(s, y.s) && end == y.end;

            /// <summary>Segments above the base; O(chain depth + separators in the terminal string)</summary>
            public int Count()
            {
                var count = 0;
                var c = this;
                while (!c.IsBase && count < MaxWalk * 2)
                {
                    count++;
                    c = c.Up();
                }
                return count;
            }

            public string MaterializeRest()
                => node != null ? Materialize(node) : s.Substring(0, end);
        }
    }
}
