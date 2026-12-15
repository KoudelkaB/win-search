using Microsoft.Win32.SafeHandles;

namespace HexEditor;

/// <summary>One open file. Versions share this handle and immutable inserted bytes.
/// Readers (including background comparisons) have independent offsets.</summary>
internal sealed class Document : IDisposable
{
    readonly SafeFileHandle handle;
    readonly DateTime modified;
    readonly long size;
    public string Path { get; }
    public Version Original { get; }
    public Version Current { get; private set; }
    readonly List<Version> undo = [];
    readonly Stack<Version> redo = [];
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;

    public Document(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        handle = File.OpenHandle(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            size = RandomAccess.GetLength(handle);
            modified = File.GetLastWriteTimeUtc(handle);
            Original = Current = new Version(handle, size);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void CheckSource()
    {
        if (RandomAccess.GetLength(handle) != size || File.GetLastWriteTimeUtc(handle) != modified)
            throw new IOException("The source changed on disk. Reopen it before continuing.");
    }

    public void Replace(long start, long count, byte[] bytes)
    {
        var next = Current.Replace(start, count, bytes);
        if (undo.Count == 256) undo.RemoveAt(0);
        undo.Add(Current);
        redo.Clear();
        Current = next;
    }

    public void Undo()
    {
        if (!CanUndo) return;
        redo.Push(Current);
        Current = undo[^1];
        undo.RemoveAt(undo.Count - 1);
    }

    public void Redo()
    {
        if (!CanRedo) return;
        undo.Add(Current);
        Current = redo.Pop();
    }

    // Write beside the destination so a cancellation or a full disk leaves it intact.
    public void SaveAs(string destination, CancellationToken token)
    {
        destination = System.IO.Path.GetFullPath(destination);
        string temporary = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(destination)!, System.IO.Path.GetRandomFileName());
        var version = Current;
        CheckSource();
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(temporary, options);
        try
        {
            using (stream)
            {
                var block = new byte[1024 * 1024];
                for (long offset = 0; offset < version.Length;)
                {
                    token.ThrowIfCancellationRequested();
                    int n = version.Read(offset, block);
                    stream.Write(block, 0, n);
                    offset += n;
                }
                stream.Flush(true);
            }
            CheckSource();
            token.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows() && File.Exists(destination))
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(destination) & (UnixFileMode)0x1ff);
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public void Dispose() => handle.Dispose();
}

/// <summary>Piece table indexed by logical offset. A null buffer denotes a slice of the file.</summary>
internal sealed class Version
{
    readonly record struct Piece(long Start, long Count, long Source, byte[]? Buffer);
    readonly SafeFileHandle handle;
    readonly List<Piece> pieces = [];
    public long Length { get; private set; }

    public Version(SafeFileHandle handle, long length)
    {
        this.handle = handle;
        Append(0, length, null);
    }

    void Append(long source, long count, byte[]? buffer)
    {
        if (count == 0) return;
        pieces.Add(new Piece(Length, count, source, buffer));
        Length = checked(Length + count);
    }

    public Version Replace(long start, long count, byte[] bytes)
    {
        if (start < 0 || count < 0 || start > Length - count) throw new ArgumentOutOfRangeException(nameof(start));
        var result = new Version(handle, 0);
        void Slice(long from, long to)
        {
            foreach (var p in pieces)
            {
                long first = Math.Max(from, p.Start), end = Math.Min(to, p.Start + p.Count);
                if (first < end) result.Append(p.Source + (first - p.Start), end - first, p.Buffer);
            }
        }
        Slice(0, start);
        result.Append(0, bytes.Length, bytes);
        Slice(start + count, Length);
        return result;
    }

    // Unchanged slices are anchors for comparison with the original. Editing a
    // few bytes in a multi-gigabyte file must not start a scan of the whole disk.
    public IEnumerable<(long Start, long Source, long Count)> Unchanged()
    {
        foreach (var piece in pieces)
            if (piece.Buffer == null) yield return (piece.Start, piece.Source, piece.Count);
    }

    public int Read(long offset, Span<byte> destination)
    {
        if (offset < 0 || offset > Length) throw new ArgumentOutOfRangeException(nameof(offset));
        int lo = 0, hi = pieces.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (pieces[mid].Start <= offset) lo = mid + 1;
            else hi = mid;
        }
        int written = 0;
        for (int i = lo - 1; i >= 0 && i < pieces.Count && written < destination.Length; i++)
        {
            var p = pieces[i];
            long skip = offset - p.Start;
            int n = (int)Math.Min(destination.Length - written, p.Count - skip);
            var target = destination.Slice(written, n);
            long source = p.Source + skip;
            if (p.Buffer is { } buffer)
                buffer.AsSpan((int)source, n).CopyTo(target);
            else
                while (!target.IsEmpty)
                {
                    int read = RandomAccess.Read(handle, target, source);
                    if (read == 0) throw new EndOfStreamException("File truncated. Please reopen it.");
                    source += read;
                    target = target[read..];
                }
            written += n;
            offset += n;
        }
        return written;
    }

    public byte[] Bytes(long offset, int count)
    {
        var bytes = new byte[(int)Math.Min(count, Length - offset)];
        Read(offset, bytes);
        return bytes;
    }
}
