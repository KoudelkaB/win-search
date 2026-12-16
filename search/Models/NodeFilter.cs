using System;
using System.Collections.Generic;
using System.Buffers;
using System.Text.RegularExpressions;
using System.Linq;
using System.IO;

namespace search.Models
{
    public class NodeFilter
    {
        /// <summary>
        /// Handles patterns in name search
        /// Format: [:]text[:][|]...
        /// : - means that the name should start/end or both (be equal) to text
        /// | is or in the pattern
        /// </summary>
        sealed class Pattern
        {
            const StringComparison Comparison = StringComparison.OrdinalIgnoreCase;
            readonly string pattern;
            readonly (string Text, bool Starts, bool Ends)[] alternatives;
            public readonly bool ComponentMatch;
            public readonly bool PlainContains;

            public Pattern(string pattern)
            {
                this.pattern = pattern;
                alternatives = pattern.Split('|').Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(x => (x.Trim(':'), x.StartsWith(':'), x.EndsWith(':')))
                    .ToArray();
                ComponentMatch = !pattern.Contains(PathText.Sep);
                PlainContains = ComponentMatch && alternatives.All(x => !x.Starts && !x.Ends);
            }

            // Compare slices of stored paths directly. Parsing the anchors once also
            // avoids compiling a new expression tree for every token as the user types.
            public bool Matches(ReadOnlySpan<char> text)
            {
                foreach (var (needle, starts, ends) in alternatives)
                {
                    if ((starts, ends) switch
                    {
                        (true, true) => text.Equals(needle, Comparison),
                        (true, false) => text.StartsWith(needle, Comparison),
                        (false, true) => text.EndsWith(needle, Comparison),
                        _ => text.Contains(needle, Comparison)
                    }) return true;
                }
                return false;
            }

            /// <summary>
            /// A pattern spanning separators. Anchors bind to component boundaries,
            /// including the start and end of the path. For a single trailing separator
            /// the last matched component must be the immediate parent.
            /// </summary>
            public bool MatchesPathText(ReadOnlySpan<char> path, bool endInLastComponent)
            {
                path = path.TrimEnd(PathText.Sep);
                var lastStart = endInLastComponent ? path.LastIndexOf(PathText.Sep) + 1 : 0;
                foreach (var (needle, starts, ends) in alternatives)
                {
                    // Ignore occurrences ending before the final component when required.
                    var from = Math.Max(0, lastStart - needle.Length);
                    while (from <= path.Length - needle.Length)
                    {
                        var offset = path[from..].IndexOf(needle, Comparison);
                        if (offset < 0) break;
                        var at = from + offset;
                        var end = at + needle.Length;
                        if ((!starts || at == 0 || path[at - 1] == PathText.Sep)
                            && (!ends || end == path.Length || path[end] == PathText.Sep))
                            return true;
                        from = at + 1;
                    }
                }
                return false;
            }

            public bool MatchesWalkedPath(INode node, bool endInLastComponent)
            {
                var length = node is PackedFile file ? file.PathLength : ((FileNode)node).PathLength;
                char[] rented = null;
                Span<char> path = length <= 512 ? stackalloc char[length]
                    : (rented = ArrayPool<char>.Shared.Rent(length)).AsSpan(0, length);
                try
                {
                    if (node is PackedFile packed) packed.CopyPathTo(path);
                    else ((FileNode)node).CopyPathTo(path);
                    return MatchesPathText(path, endInLastComponent);
                }
                finally
                {
                    if (rented != null) ArrayPool<char>.Shared.Return(rented);
                }
            }

            public override string ToString() => pattern;
            public static implicit operator Pattern(string p) => new Pattern(p);
        }

        /// <summary>
        /// A directory criterion: the filter path plus the indexed node it resolves to.
        /// Resolved once per NodeFilter instance (a new instance is created for every
        /// filter change), so node matching is pointer walks instead of string prefixes.
        /// </summary>
        class DirCriterion
        {
            public readonly string Path;
            public readonly string Prefix; // Path + '\' for the textual fallback
            public readonly bool Recursive;
            INode node;
            public INode Terminal { get; private set; }
            bool resolved;

            public DirCriterion(string path, bool recursive)
            {
                Path = path;
                Prefix = path.EndsWith(PathText.Sep) ? path : path + PathText.Sep;
                Recursive = recursive;
            }

            public INode Node
            {
                get
                {
                    if (!resolved)
                    {
                        node = Resolve(Path);
                        Terminal = NodePath.TerminalOf(node);
                        resolved = true;
                    }
                    return node;
                }
            }
        }

        /// <summary>
        /// Resolves a filter directory path to its indexed node (hook for tests)
        /// </summary>
        internal static Func<string, INode> Resolve = SearchModel.FindByPath;

        readonly List<Pattern> inName = new();
        readonly List<Pattern> inParentName = new();
        readonly List<Pattern> inParentsName = new();
        readonly List<DirCriterion> dirs = new();

        /// <summary>
        /// Create the filter from text - list of OR directories and AND values separated by spaces except in quotes "..."
        /// if some items contains \ than it is taken as a directory name
        /// </summary>
        /// <param name="text"></param>
        public NodeFilter(string text)
        {
            if (text == null) return;
            foreach (Match m in Regex.Matches(text, "\"[^\"]+\"|[^ \"]+"))
            {
                var raw = m.Value.Trim('\"');
                var val = raw.AsSpan();
                var trailing = val.Length - val.TrimEnd(PathText.Sep).Length;
                if (PathText.IsAbsoluteFilterPath(val))
                {
                    bool recursive = trailing >= 2; // double backslash => recursive subtree
                    var path = TrimDirectory(raw);
                    if (!dirs.Any(d => d.Recursive == recursive && PathText.Equal(d.Path, path)))
                        dirs.Add(new DirCriterion(path, recursive));
                }
                else
                {
                    // Name filter tokens:
                    //  trailing 0 backslashes => inName (matches file/dir name)
                    //  trailing 1 backslash  => inParentName (matches immediate parent directory name;
                    //                           a '\'-crossing term matches the parent path, ending in its name)
                    //  trailing >=2          => inParentsName (matches any parent in full path)
                    //  A leading ':' makes a drive path (":C:\Work\") a pattern, not a folder
                    var core = raw[..^trailing];
                    if (trailing >= 2) inParentsName.Add(core);
                    else if (trailing == 1) inParentName.Add(core);
                    else inName.Add(core);
                }
            }
        }

        /// <summary>
        /// Remove last filter Move all dirs level up or clear the filter completely
        /// </summary>
        /// <returns></returns>
        public NodeFilter Up()
        {
            if (inName.Count > 0) inName.RemoveAt(inName.Count - 1); //Remove last name filter
            else if (inParentName.Count > 0) inParentName.RemoveAt(inParentName.Count - 1); //Remove last parent name filter
            else if (inParentsName.Count > 0) inParentsName.RemoveAt(inParentsName.Count - 1); //Remove last parents name filter
            else if (dirs.Count > 0)
            {
                dirs.RemoveAt(dirs.Count - 1); // Remove last directory criterion
            }
            return this;
        }

        /// <summary>
        /// True when the filter carries no criteria at all (empty search box) - every node
        /// matches, so bulk passes may skip the per-node filtering entirely
        /// </summary>
        public bool MatchesAll => inName.Count == 0 && inParentName.Count == 0
            && inParentsName.Count == 0 && dirs.Count == 0;

        /// <summary>
        /// Explicit directory criteria cache the resolved directory-node identity. Replacing
        /// a directory therefore requires a fresh filter snapshot; name/path-component-only
        /// filters can safely accept directory additions and removals as ordinary deltas.
        /// </summary>
        internal bool DependsOnDirectoryIdentity => dirs.Count != 0;

        /// <summary>
        /// If the node is matching the filter
        /// </summary>
        /// <param name="n"></param>
        /// <returns></returns>
        public bool Matches(INode n)
        {
            //Plain loops on purpose: this runs once per indexed node on every keystroke
            //(millions of calls). LINQ All/Any with a closure over n allocated two objects
            //per node per criterion list - hundreds of MB of garbage per filter change.
            if (inName.Count > 0)
            {
                var name = n.NameSpan;
                for (var i = 0; i < inName.Count; i++)
                    if (!inName[i].Matches(name)) return false;
            }
            if (inParentName.Count > 0)
            {
                ReadOnlySpan<char> parentName = default, parentPath = default;
                for (var i = 0; i < inParentName.Count; i++)
                {
                    var p = inParentName[i];
                    if (p.ComponentMatch)
                    {
                        if (parentName.IsEmpty) parentName = n.ParentNameSpan;
                        if (!p.Matches(parentName)) return false;
                    }
                    //A '\'-crossing pattern ends in the parent's own name: ":C:\Work\" = items
                    //directly inside C:\Work, C:\Working, ... - not in their subfolders
                    else if (n.PathParent is FileNode { PathParent: not null } walked)
                    {
                        if (!p.MatchesWalkedPath(walked, true)) return false;
                    }
                    else
                    {
                        if (parentPath.IsEmpty) parentPath = n.PathParent is { } parent
                            ? parent.FullName.AsSpan() : Path.GetDirectoryName(n.FullName.AsSpan());
                        if (parentPath.IsEmpty || !p.MatchesPathText(parentPath, true)) return false;
                    }
                }
            }
            string fullPath = null;
            for (var i = 0; i < inParentsName.Count; i++)
            {
                var p = inParentsName[i];
                var matches = p.ComponentMatch ? MatchesPath(p, n)
                    : n is PackedFile or FileNode { PathParent: not null } ? p.MatchesWalkedPath(n, false)
                    : p.MatchesPathText(fullPath ??= n.FullName, false);
                if (!matches) return false;
            }

            if (dirs.Count == 0) return true;

            //A directory term means the same whatever else the filter holds: a single '\'
            //is the immediate parent only, a double one the whole subtree
            for (var i = 0; i < dirs.Count; i++)
            {
                var d = dirs[i];
                if (d.Recursive ? IsUnder(n, d) : HasParent(n, d)) return true;
            }
            return false;
        }

        // A page is usually a series of siblings. For a single recursive
        // component pattern, test their common ancestry just once per run.
        // The leaf itself can still match, independently of the parent.
        internal struct PageMatcher
        {
            readonly NodeFilter filter;
            readonly Pattern component;
            FileNode previous;
            bool parentMatches;

            public PageMatcher(NodeFilter filter)
            {
                this.filter = filter;
                if (filter != null && filter.dirs.Count == 0 && filter.inName.Count == 0
                    && filter.inParentName.Count == 0 && filter.inParentsName.Count == 1
                    && filter.inParentsName[0].ComponentMatch)
                    component = filter.inParentsName[0];
            }

            public bool Matches(PackedRows.Page page, int i, PackedFile cursor)
            {
                int slot = page.Entries[i].Parent;
                if (component == null || slot < 0) return filter.Matches(page.Read(i, cursor));
                var folder = page.Folder(slot);
                if (!ReferenceEquals(previous, folder))
                {
                    previous = folder;
                    parentMatches = MatchesPath(component, folder, 1);
                }
                return parentMatches || component.Matches(cursor.At(page, i).NameSpan);
            }
        }

        /// <summary>
        /// The pattern matched against the path's components, without building the path:
        /// a '\'-less pattern cannot span a separator, so each component is tested on its
        /// own - plain terms behave exactly as a full-path contains, and anchors bind to
        /// a single component name (":download:" = a component named exactly "download").
        /// Only '\'-crossing patterns are matched against the materialized full path.
        /// </summary>
        static bool MatchesPath(Pattern p, INode n, int guard = 0)
        {
            var m = n;
            for (; m.PathParent != null && guard < 512; guard++)
            {
                if (p.Matches(m.NameSpan)) return true;
                m = m.PathParent;
            }
            var path = m.FullName.AsSpan();
            if (p.PlainContains) return p.Matches(path);

            // Anchored: test the remaining path-backed prefix component by component
            foreach (var part in path.Split(PathText.Sep))
                if (!path[part].IsEmpty && p.Matches(path[part])) return true;
            return false;
        }

        /// <summary>
        /// The node lies strictly inside the directory subtree - by ancestor identity for
        /// indexed chains, by path prefix for path-backed nodes (zip entries, walked drives)
        /// </summary>
        static bool IsUnder(INode n, DirCriterion d)
            => NodePath.IsUnder(n, d.Node, d.Prefix, d.Terminal);

        /// <summary>
        /// The directory is the node's immediate parent
        /// </summary>
        static bool HasParent(INode n, DirCriterion d)
        {
            if (n.PathParent != null)
                return d.Node != null ? NodePath.HasParent(n, d.Node)
                    : NodePath.KeyEquals(n.PathParent, PathText.TrimEndSeparators(d.Path));
            var parentDir = Path.GetDirectoryName(n.FullName.AsSpan());
            if (parentDir.IsEmpty) return false;
            if (OperatingSystem.IsWindows()) parentDir = parentDir.TrimEnd(PathText.Sep);
            return PathText.Equal(parentDir, d.Path);
        }

        /// <summary>
        /// A directory term without its trailing separators. Windows keeps the historic
        /// "C:" form of a drive root; the Linux root stays "/".
        /// </summary>
        static string TrimDirectory(string path)
            => OperatingSystem.IsWindows() ? path.TrimEnd(PathText.Sep) : PathText.TrimEndSeparators(path);

        /// <summary>
        ///String represenation of the filter
        /// </summary>
        /// <returns></returns>
        public override string ToString()
        {
            // A bare "C:" would read back as a name term - a drive root keeps its backslash
            // The Linux root "/" already ends with its separator
            var sep = PathText.SepString;
            var tokens = dirs.Select(d => d.Recursive
                    ? d.Path.EndsWith(PathText.Sep) ? d.Path + sep : d.Path + sep + sep
                    : d.Path.EndsWith(':') ? d.Path + sep : d.Path)
                .Concat(inParentsName.Select(x => x + sep + sep))
                .Concat(inParentName.Select(x => x + sep))
                .Concat(inName.Select(x => $"{x}"));
            return string.Join(" ", tokens.Select(x => x.IndexOf(' ') == -1 ? x : $"\"{x}\""));
        }
    }
}
