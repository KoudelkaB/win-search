using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace search.Models
{
    // Walk and MFT files share names and mutable metadata in small, independent pages.
    // Directories keep their normal identity and aggregates. Neither a published
    // file nor a parent points back to the full drive or another page.
    internal sealed class PackedRows : IReadOnlyList<INode>
    {
        internal const int Capacity = 1024;
        // Linux file components normally fit in NAME_MAX bytes.
        internal const int NameBufferSize = 255;

        internal struct Entry
        {
            public ulong Size;
            public DateTime Modified;
            public FileAttributes Attributes;
            // Text offset on walks. For MFT files the same word stores the
            // sequence number and original slot + 1 within this record page.
            public int Start, Hash;
            // Non-negative = local parent ID. Negative = complemented ID of
            // an ordinary node (root, directory or hard-link alias).
            public int Parent;

            // Until the directory tree is linked the page slot and path hash
            // are free. Use them for the full NTFS parent reference, including
            // its sequence number. Compaction replaces both fields.
            internal ulong PendingParent
            {
                readonly get => ((ulong)(uint)Hash << 32) | (uint)Parent;
                set { Parent = (int)value; Hash = (int)(value >> 32); }
            }
        }

        internal sealed class Page
        {
            internal Entry[] Entries = new Entry[Capacity];
            readonly List<FileNode> folders = new();
            // NTFS already interns names across the drive. Keep those references
            // and the original record range even after removing empty slots.
            internal string[] MftNames;
            readonly int firstRecord;
            char[] text = Array.Empty<char>();
            byte[] ascii;
            int used;
            internal int First, Count;
            const int GroupSize = 32;
            WeakReference<PackedFile[]>[] views;

            internal Page() { }
            internal Page(int firstRecord)
            {
                this.firstRecord = firstRecord;
                MftNames = new string[Capacity];
            }

            internal ulong Frn(int i)
            {
                if (MftNames == null) return 0;
                uint id = (uint)Entries[i].Start;
                return ((ulong)(id >> 16) << 48) | ((uint)firstRecord + (ushort)id - 1);
            }

            internal void AddNode(FileNode node)
            {
                if (MftNames != null) MftNames[Count] = null;
                Entries[Count++] = new Entry { Start = used, Parent = ~folders.Count };
                folders.Add(node);
            }

            // Source slots are consumed in record order. The dense destination
            // never overtakes an unread slot, even in a very sparse MFT.
            internal void CompactFile(int slot, FileNode parent)
            {
                var name = MftNames[slot];
                var entry = Entries[slot];
                if (folders.Count == 0 || !ReferenceEquals(folders[^1], parent)) folders.Add(parent);
                entry.Parent = folders.Count - 1;
                entry.Hash = NodePath.ComputeChildPathHash(parent, name);
                MftNames[Count] = name;
                Entries[Count++] = entry;
            }

            internal void AddFile(ReadOnlySpan<byte> utf8, NodeMetadataSnapshot metadata)
            {
                int start = used;
                Ensure(utf8.Length);
                used += Encoding.UTF8.GetChars(utf8, text.AsSpan(used));
                Entries[Count++] = new Entry { Start = start, Attributes = metadata.Attributes,
                    Size = metadata.Size, Modified = metadata.LastChangeTime };
            }

            // In-process listings have already linked and hashed each child.
            internal void AddLinkedFile(FileNode node)
            {
                var name = node.NameSpan;
                Ensure(name.Length);
                name.CopyTo(text.AsSpan(used));
                var parent = (FileNode)node.PathParent;
                if (folders.Count == 0 || folders[^1] != parent) folders.Add(parent);
                node.TryGetPathHash(out int hash);
                Entries[Count++] = new Entry { Start = used, Attributes = node.Attributes,
                    Size = node.Size, Modified = node.LastChangeTime, Hash = hash, Parent = folders.Count - 1 };
                used += name.Length;
            }

            void Ensure(int extra)
            {
                int needed = checked(used + extra);
                if (needed <= text.Length) return;
                var next = ArrayPool<char>.Shared.Rent(Math.Max(needed, 16384));
                if (text.Length != 0)
                {
                    text.AsSpan(0, used).CopyTo(next);
                    ArrayPool<char>.Shared.Return(text);
                }
                text = next;
            }

            internal int NameLength(int i)
            {
                if (MftNames != null) return MftNames[i].Length;
                int end = i + 1 == Count ? used : Entries[i + 1].Start;
                return end - Entries[i].Start;
            }

            internal bool AsciiNames => ascii != null;

            internal ReadOnlySpan<char> Name(int i, Span<char> scratch)
            {
                if (MftNames != null) return MftNames[i];
                int start = Entries[i].Start;
                int length = NameLength(i);
                if (ascii == null) return text.AsSpan(start, length);
                if (scratch.Length < length) return NameString(i);
                Encoding.ASCII.GetChars(ascii.AsSpan(start, length), scratch);
                return scratch[..length];
            }

            internal string NameString(int i) => MftNames?[i] ?? (ascii == null
                ? new string(text, Entries[i].Start, NameLength(i))
                : Encoding.ASCII.GetString(ascii, Entries[i].Start, NameLength(i)));

            internal void CopyNameTo(int i, Span<char> target)
            {
                if (ascii != null) Encoding.ASCII.GetChars(ascii.AsSpan(Entries[i].Start, target.Length), target);
                else Name(i, default).CopyTo(target);
            }

            internal FileNode Folder(int slot) => folders[slot];

            internal void Link(int from, int to, FileNode parent)
            {
                int slot = -1;
                uint prefix = NodePath.ChildPrefixHash(parent);
                for (int i = from; i < to; i++)
                {
                    ref var entry = ref Entries[i];
                    if (entry.Parent < 0)
                    {
                        var dir = folders[~entry.Parent];
                        if (dir.PathParent == null) dir.LinkTo(parent);
                        continue;
                    }
                    if (slot < 0)
                    {
                        slot = folders.Count;
                        folders.Add(parent);
                    }
                    entry.Parent = slot;
                    int length = NameLength(i);
                    entry.Hash = ascii == null
                        ? (int)NodePath.HashChars(prefix, text.AsSpan(entry.Start, length))
                        : NodePath.HashAsciiLeaf(prefix, ascii.AsSpan(entry.Start, length));
                }
            }

            internal void Seal()
            {
                if (MftNames != null)
                {
                    if (Count < Capacity * 7 / 8)
                    {
                        Array.Resize(ref Entries, Count);
                        Array.Resize(ref MftNames, Count);
                    }
                    else Array.Clear(MftNames, Count, Capacity - Count);
                    return;
                }
                if (Count < Capacity) Array.Resize(ref Entries, Count);
                if (text.Length == 0) return;
                var buffer = text;
                // ASCII has identical byte and UTF-16 offsets. Keep mixed pages
                // in UTF-16 so even supplementary characters remain direct slices.
                var names = buffer.AsSpan(0, used);
                if (OperatingSystem.IsLinux() && Ascii.IsValid(names))
                {
                    ascii = GC.AllocateUninitializedArray<byte>(used);
                    Encoding.ASCII.GetBytes(names, ascii);
                    text = Array.Empty<char>();
                }
                else text = names.ToArray();
                ArrayPool<char>.Shared.Return(buffer);
            }

            // A live view keeps its small group alive, preserving reference
            // identity across UI, clipboard and watcher lookups. The page itself
            // holds only one weak handle per 32 visited rows. Metadata survives
            // collection of the group. A rank lookup may borrow a cursor on a
            // miss: a node with no live view cannot be a key in content results.
            internal INode Get(int i, PackedFile onMiss = null)
            {
                int parent = Entries[i].Parent;
                if (parent < 0) return folders[~parent];
                lock (folders)
                {
                    int slot = i / GroupSize, at = i % GroupSize;
                    var weak = views?[slot];
                    if (weak == null || !weak.TryGetTarget(out var group))
                    {
                        if (onMiss != null) return onMiss.At(this, i);
                        group = new PackedFile[GroupSize];
                        views ??= new WeakReference<PackedFile[]>[(Count + GroupSize - 1) / GroupSize];
                        if (weak == null) views[slot] = new(group);
                        else weak.SetTarget(group);
                    }
                    if (group[at] != null) return group[at];
                    if (onMiss != null) return onMiss.At(this, i);
                    return group[at] = new PackedFile(this, i, group);
                }
            }

            // The caller owns the scratch object. A reusable cursor must never
            // escape the predicate/comparison or be used as an identity key.
            internal INode Read(int i, PackedFile scratch)
            {
                int parent = Entries[i].Parent;
                return parent < 0 ? folders[~parent] : scratch.At(this, i);
            }
        }

        // A worker appends one or more complete pages, never sharing a write
        // buffer. Folder paths are resolved after all chunks have arrived.
        internal sealed class Builder
        {
            internal readonly List<Page> Pages = new();
            internal int Count { get; private set; }

            Page Next()
            {
                if (Count % Capacity == 0)
                {
                    if (Count != 0) Pages[^1].Seal();
                    Pages.Add(new Page());
                }
                Count++;
                return Pages[^1];
            }

            public void AddDirectory(FileNode node) => Next().AddNode(node);
            public void AddAlias(FileNode node) => Next().AddNode(node);
            public void AddLinkedFile(FileNode node) => Next().AddLinkedFile(node);
            public void AddFile(ReadOnlySpan<byte> utf8, NodeMetadataSnapshot metadata)
                => Next().AddFile(utf8, metadata);

            public void Link(int start, int count, FileNode parent)
            {
                while (count > 0)
                {
                    int local = start % Capacity;
                    int length = Math.Min(count, Capacity - local);
                    Pages[start / Capacity].Link(local, local + length, parent);
                    start += length;
                    count -= length;
                }
            }

            public void Seal()
            {
                if (Count != 0) Pages[^1].Seal();
            }
        }

        internal readonly Page[] Pages;
        readonly int[] firstPage;
        public int Count { get; }

        internal PackedRows(IEnumerable<Builder> chunks) : this(chunks.SelectMany(chunk => chunk.Pages)) { }

        internal PackedRows(IEnumerable<Page> source)
        {
            var pages = new List<Page>();
            var offsets = new List<int>();
            foreach (var page in source)
            {
                page.First = Count;
                Count = checked(Count + page.Count);
                if ((long)offsets.Count * Capacity < Count) offsets.Add(pages.Count);
                pages.Add(page);
            }
            Pages = pages.ToArray();
            firstPage = offsets.ToArray();
        }

        // Partial pages can occur at frame boundaries. Start at the page
        // containing the previous multiple of Capacity, then cross any tails.
        internal Page Locate(int index, out int pageIndex)
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            pageIndex = firstPage[index / Capacity];
            var page = Pages[pageIndex];
            while (index >= page.First + page.Count) page = Pages[++pageIndex];
            return page;
        }

        public INode this[int index]
        {
            get
            {
                var page = Locate(index, out _);
                return page.Get(index - page.First);
            }
        }

        internal INode Read(int index, PackedFile scratch)
        {
            var page = Locate(index, out _);
            return page.Read(index - page.First, scratch);
        }

        public IEnumerator<INode> GetEnumerator()
        {
            foreach (var page in Pages)
                for (int i = 0; i < page.Count; i++) yield return page.Get(i);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal sealed class PackedFile : INode
    {
        PackedRows.Page page;
        int index;
        // Strong back-reference while anyone retains this view. The isolated
        // cycle is collectible when the last external holder releases it.
        // Only private query cursors have scratch space. Published views must
        // be safe to read concurrently, so their group never shares a buffer.
        readonly object groupOrScratch;
        internal PackedFile() => groupOrScratch = OperatingSystem.IsLinux() ? new char[PackedRows.NameBufferSize] : null;
        internal PackedFile(PackedRows.Page page, int index, PackedFile[] group)
        {
            groupOrScratch = group;
            At(page, index);
        }

        internal PackedFile At(PackedRows.Page source, int slot)
        {
            page = source;
            index = slot;
            return this;
        }

        ref PackedRows.Entry Data => ref page.Entries[index];
        FileNode Parent => page.Folder(Data.Parent);
        public override INode PathParent => Parent;
        public override ulong Frn => page.Frn(index);
        public override string Name => page.NameString(index);
        internal override ReadOnlySpan<char> NameSpan => page.Name(index, groupOrScratch as char[]);
        internal bool NeedsNameBuffer => page.AsciiNames && groupOrScratch is not char[];
        internal ReadOnlySpan<char> ReadName(Span<char> scratch) => page.Name(index, scratch);
        public override string ParentName => Parent.Name;
        internal override ReadOnlySpan<char> ParentNameSpan => Parent.NameSpan;
        public override string Folder => Parent.FullName;
        public override FileAttributes Attributes { get => Data.Attributes; protected set => Data.Attributes = value; }
        public override ulong Size { get => Data.Size; protected set => Data.Size = value; }
        public override DateTime LastChangeTime { get => Data.Modified; protected set => Data.Modified = value; }
        internal override bool TryGetPathHash(out int hash) { hash = Data.Hash; return true; }
        internal int PathLength => Parent.ChildPrefixLength + page.NameLength(index);

        internal void CopyPathTo(Span<char> target)
        {
            var parent = Parent;
            int prefix = target.Length - page.NameLength(index);
            int length = parent.PathLength;
            parent.CopyPathTo(target[..length]);
            if (prefix > length) target[length] = PathText.Sep;
            page.CopyNameTo(index, target[prefix..]);
        }

        public override string FullName => string.Create(PathLength, this,
            static (span, node) => node.CopyPathTo(span));
    }
}
