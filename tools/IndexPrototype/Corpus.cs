using System.Text;
using search.Models;

namespace IndexPrototype;

// A normalized, parent-first snapshot. Both builders pay for UTF-8 decoding,
// linking, totals, hashing and path lookup. Neither retains these input buffers.
internal sealed class Corpus
{
    internal static readonly string Root = OperatingSystem.IsWindows() ? @"X:\" : "/";
    readonly int[] ends;
    readonly byte[] utf8;
    public int Count => ends.Length;
    public int Bytes => utf8.Length;

    public Corpus(int folders, bool asciiLeaves = false)
    {
        ends = new int[checked(1 + folders * 25)];
        using var buffer = new MemoryStream(checked(Count * 24));
        Write(0, Root);
        for (int d = 0; d < folders; d++)
        {
            int dir = 1 + d * 25;
            // Permute the names so traversal order does not give away folder order.
            Write(dir, $"složka-{unchecked((uint)d * 2654435761u):x8}");
            for (int j = 1; j <= 24; j++)
                Write(dir + j, j % 2 == 0 ? $"example-data-file-{j:000}.js"
                    : j != 1 ? $"module-{d:000000}-{j:00}.js"
                    : asciiLeaves ? $"Priloha-{d:000000}-XX.txt" : $"Příloha-{d:000000}-📄.txt");
        }
        utf8 = buffer.ToArray();

        void Write(int id, string name)
        {
            buffer.Write(Encoding.UTF8.GetBytes(name));
            ends[id] = checked((int)buffer.Position);
        }
    }

    public ReadOnlySpan<byte> Name(int i)
    {
        int start = i == 0 ? 0 : ends[i - 1];
        return utf8.AsSpan(start, ends[i] - start);
    }

    // Eight subdirectories per folder, plus 24 files. Every parent precedes its children.
    public static int Parent(int id) => id switch
    {
        0 => -1,
        1 => 0,
        _ when id % 25 == 1 => 1 + ((id - 1) / 25 - 1) / 8 * 25,
        _ => id - (id - 1) % 25
    };

    public static NodeMetadataSnapshot Metadata(int i)
    {
        var attr = i == 0 || i % 25 == 1 ? FileAttributes.Directory : FileAttributes.Normal;
        var ticks = 638001234567891237L + unchecked((uint)i * 2246822519u);
        return new(attr, attr == FileAttributes.Directory ? 0 : (ulong)i * 7919, new DateTime(ticks, DateTimeKind.Local));
    }
}

// The same parent-first input, loaded into production Linux pages. This
// isolates storage and querying from transport and the directory walk.
internal static class PageIndex
{
    public static DriveNodeIndex Build(Corpus source, bool linkAfterSeal = false)
    {
        var rows = new PackedRows.Builder();
        var folders = new FileNode[(source.Count - 1) / 25 + 1];
        folders[0] = FileNode.Create(Corpus.Root, Corpus.Metadata(0));
        rows.AddDirectory(folders[0]);
        for (int d = 1; d < folders.Length; d++)
        {
            int i = 1 + (d - 1) * 25;
            var dir = FileNode.Create(Encoding.UTF8.GetString(source.Name(i)), Corpus.Metadata(i));
            dir.LinkTo(folders[d == 1 ? 0 : (d - 2) / 8 + 1]);
            folders[d] = dir;
            rows.AddDirectory(dir);
            for (int j = i + 1; j <= i + 24; j++)
            {
                var metadata = Corpus.Metadata(j);
                rows.AddFile(source.Name(j), metadata);
                dir.AddSize(metadata.Size);
            }
            if (!linkAfterSeal) rows.Link(i + 1, 24, dir);
            dir.AddCountDelta(24);
        }
        rows.Seal();
        // The Linux service finishes decoding before parent folders are known.
        if (linkAfterSeal)
            for (int d = 1; d < folders.Length; d++)
                rows.Link(2 + (d - 1) * 25, 24, folders[d]);
        for (int d = folders.Length - 1; d > 0; d--)
        {
            var dir = folders[d];
            var parent = (FileNode)dir.PathParent;
            parent.AddSize(dir.Size);
            parent.AddCountDelta(1L + dir.Count);
        }
        var files = new DriveNodeIndex();
        files.ReplaceDrive(Corpus.Root, DriveNodeIndex.PrepareDrive(new PackedRows(new[] { rows })));
        return files;
    }
}

// Use the actual application types, path index and query routines as the control.
internal sealed class ObjectIndex
{
    public readonly INode[] Rows;
    public readonly DriveNodeIndex Files = new();
    public readonly DriveNodeIndex.CompactPathIndex Paths;
    public ObjectIndex(Corpus source)
    {
        Rows = new INode[source.Count];
        for (int i = 0; i < Rows.Length; i++)
        {
            var node = FileNode.Create(Encoding.UTF8.GetString(source.Name(i)), Corpus.Metadata(i));
            if (i > 0) node.LinkTo((FileNode)Rows[Corpus.Parent(i)]);
            Rows[i] = node;
        }
        for (int i = Rows.Length - 1; i > 0; --i)
        {
            var parent = (FileNode)Rows[i].PathParent;
            parent.AddSize(Rows[i].Size);
            parent.AddCountDelta(Rows[i].IsDirectory ? 1L + Rows[i].Count : 1);
        }
        var index = DriveNodeIndex.PrepareDrive(Rows);
        Paths = index.Base;
        Files.ReplaceDrive(Corpus.Root, index);
    }

    public INode[] Window(bool folder, int limit)
    {
        if (folder) return SearchModel.SelectTop(Rows, NodePath.ByFolderThenName.Compare, limit).ToArray();
        return SearchModel.SelectTop(Rows, (x, y) => y.LastChangeTime.CompareTo(x.LastChangeTime),
            limit, scalarKey: n => ulong.MaxValue - (ulong)n.LastChangeTime.Ticks).ToArray();
    }
}
