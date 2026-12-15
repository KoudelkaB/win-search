using System.Collections.Concurrent;
using search.Models;

namespace IndexPrototype;

internal sealed partial class PackedIndex
{
    // Alternative to copying all selected names and ancestors. Every retained row
    // keeps this snapshot alive, so old selections must be detached on swap.
    public INode[] View(int[] ids)
    {
        var page = new Page(this);
        return Array.ConvertAll<int, INode>(ids, page.Get);
    }

    sealed class Page(PackedIndex index)
    {
        public readonly PackedIndex Index = index;
        readonly ConcurrentDictionary<int, Row> directories = new();

        public INode Get(int id)
        {
            if (id < 0) return null;
            return Index.IsDirectory(id)
                ? directories.GetOrAdd(id, static (i, page) => new Row(page, i), this)
                : new Row(this, id);
        }
    }

    // The prototype is read-only. Mutating these rows would invalidate the
    // measurements and is deliberately unsupported.
    sealed class Row(Page page, int id) : INode
    {
        int Parent => page.Index.links[id].Parent;
        public override INode PathParent => page.Get(Parent);
        public override string Name => NameSpan.ToString();
        internal override ReadOnlySpan<char> NameSpan => id == 0 ? default : page.Index.Name(id);
        internal override ReadOnlySpan<char> ParentNameSpan => Parent <= 0 ? default : page.Index.Name(Parent);
        public override string ParentName => ParentNameSpan.ToString();
        public override string FullName => page.Index.PathOf(id);
        public override string Folder => id == 0 ? "" : page.Index.PathOf(Parent);
        public override FileAttributes Attributes { get => page.Index.attributes[id]; protected set => throw new NotSupportedException(); }
        public override DateTime LastChangeTime { get => page.Index.modified[id]; protected set => throw new NotSupportedException(); }
        public override ulong Size { get => page.Index.sizes[id]; protected set => throw new NotSupportedException(); }
        public override uint Count { get => page.Index.counts[id]; protected set => throw new NotSupportedException(); }
        internal override bool TryGetPathHash(out int hash)
        {
            hash = page.Index.links[id].Hash;
            return true;
        }
    }

    string PathOf(int id)
    {
        if (id == 0) return Corpus.Root;
        int length = Corpus.Root.Length;
        for (int i = id; i > 0; i = links[i].Parent)
            length += Name(i).Length + (links[i].Parent == 0 ? 0 : 1);
        return string.Create(length, (index: this, id), static (buffer, state) =>
        {
            int end = buffer.Length;
            for (int i = state.id; i > 0; i = state.index.links[i].Parent)
            {
                var name = state.index.Name(i);
                end -= name.Length;
                name.CopyTo(buffer[end..]);
                if (state.index.links[i].Parent != 0) buffer[--end] = PathText.Sep;
            }
            Corpus.Root.AsSpan().CopyTo(buffer[..end]);
        });
    }
}
