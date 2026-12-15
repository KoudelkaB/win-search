using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using search.Models;
using search.Tests;

namespace IndexPrototype;

internal static class MftBenchmark
{
    const int RecordBytes = 1024;
    static readonly string Root = OperatingSystem.IsWindows() ? @"Q:\" : "/";

    // One FILE template per leaf position. Rewrite only the parent, timestamp
    // and name digits. All attributes end before the first sector fixup.
    sealed class Records(int folders, bool scattered) : Stream
    {
        static readonly byte[] root = FakeMft.Record(RecordBytes, directory: true,
            attributes: new[] { FakeMft.FileName(5, ".") });
        static readonly byte[][] templates = Enumerable.Range(0, 25).Select(j =>
        {
            var name = j == 0 ? "zdroj-00000000" : j <= 16 ? $"common-file-{j:00}.dll"
                : j == 24 ? "modul-00000000.exe" : "modul-00000000.dat";
            var fileName = FakeMft.FileName(5, name);
            return FakeMft.Record(RecordBytes, directory: j == 0, sequence: 7,
                attributes: j == 0 ? new[] { fileName } : new[] { fileName, FakeMft.ResidentData(j) });
        }).ToArray();

        public override long Length => (6L + folders * 25L) * RecordBytes;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count % RecordBytes != 0) throw new InvalidOperationException("Expected whole records");
            count = (int)Math.Min(count, Length - Position);
            for (int i = 0; i < count; i += RecordBytes)
            {
                var record = buffer.AsSpan(offset + i, RecordBytes);
                int entry = (int)((Position + i) / RecordBytes);
                if (entry < 5) { record.Clear(); continue; }
                if (entry == 5) { root.CopyTo(record); continue; }
                int d = (entry - 6) / 25, j = (entry - 6) % 25;
                templates[j].CopyTo(record);
                // Rotate each column of leaf names independently so a directory
                // can come after its children and siblings occupy distant pages.
                int parent = j == 0 ? (d == 0 ? 5 : 6 + (d - 1) / 8 * 25)
                    : scattered ? 6 + (d + j * 7919) % folders * 25 : entry - j;
                var value = record[(BinaryPrimitives.ReadUInt16LittleEndian(record[20..]) + 24)..];
                BinaryPrimitives.WriteUInt64LittleEndian(value, (ulong)parent);
                uint key = unchecked((uint)entry * 2654435761u);
                BinaryPrimitives.WriteUInt64LittleEndian(value[16..], 133000000000000000UL + key);
                if (j == 0 || j > 16)
                    key.TryFormat(MemoryMarshal.Cast<byte, char>(value.Slice(66 + 12, 16)), out _, "x8");
            }
            Position += count;
            return count;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    static long Live()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        return GC.GetTotalMemory(false);
    }

    public static void Run(int folders, int rounds, bool report, bool scattered)
    {
        const double MiB = 1048576d;
        long before = Live();
        (IFrnNodeSource Source, DriveNodeIndex Index) Load()
        {
            using var stream = new Records(folders, scattered);
            var timer = Stopwatch.StartNew();
            var source = (IFrnNodeSource)MftDriveReader.GetNodes(stream, RecordBytes, stream.Length, Root);
            var files = new DriveNodeIndex();
            files.ReplaceDrive(Root, DriveNodeIndex.PrepareDrive(source, source.DenseNodes));
            var elapsed = timer.ElapsedMilliseconds;
            if (files.Count != 25 * folders + 1 || files[Root].Count != files.Count - 1
                || files[Root].Size != (ulong)folders * 300) throw new Exception("Invalid MFT totals");
            var t = source.LoadTiming;
            if (report) Console.WriteLine($"{source.DenseNodes.GetType().Name} {files.Count} rows, build {elapsed} ms, read {t.ReadParseMs}, link {t.LinkMs}, totals {t.AggregateDirectoryHashMs}, compact {t.FileHashDenseMs}");
            return (source, files);
        }
        var (source, files) = Load();
        var one = Live();
        if (report)
        {
            var replacement = Load();
            var both = Live();
            Console.WriteLine($"Managed MiB: one {(one - before) / MiB:F1}, both {(both - before) / MiB:F1}, peak RSS {Process.GetCurrentProcess().PeakWorkingSet64 / MiB:F1}");
            GC.KeepAlive(replacement);
        }
        var map = new UsnDriveWatcher.FrnMap();
        map.Populate(source);
        List<INode> programs = null;
        foreach (var (label, text) in new[] { ("exe scan", ".exe:"), ("date", ""), ("folder", ""), ("name+date", "file-10") })
        {
            var filter = new NodeFilter(text);
            var folder = label == "folder";
            Comparison<INode> compare = folder ? NodePath.ByFolderThenName.Compare
                : (a, b) => b.LastChangeTime.CompareTo(a.LastChangeTime);
            var sort = folder ? "+Folder" : "+LastChangeTime";
            List<INode> Window()
            {
                if (label == "exe scan") return files.ExecutableSnapshot();
                const int limit = SearchModel.MaterializedWindowLimit;
                if (files.TryPackedWindow(filter, compare, sort, limit, static () => false, out var rows, out _))
                    return rows;
                return SearchModel.SelectTop(filter.MatchesAll ? source.DenseNodes : files.FilterSnapshot(filter.Matches, null),
                    compare, limit, scalarKey: folder ? null : n => ulong.MaxValue - (ulong)n.LastChangeTime.Ticks);
            }
            var held = Window();
            int expected = label == "name+date" ? folders : files.Count;
            if (held.Count != (label == "exe scan" ? folders : Math.Min(expected, SearchModel.MaterializedWindowLimit)))
                throw new Exception(label);
            if (label == "exe scan")
            {
                programs = held;
                held.Sort(compare);
            }
            long checksum = 0;
            for (int i = 0; i < held.Count; i++)
            {
                var n = held[i];
                if (!filter.Matches(n) || i > 0 && compare(held[i-1], n) > 0 ||
                    !map.TryGetValue(n.Frn, out var hit) || !ReferenceEquals(files[n.FullName], hit) ||
                    label != "exe scan" && !ReferenceEquals(n, hit)) throw new Exception($"Invalid {label} row {i}");
                checksum = unchecked(checksum * 31 + (long)n.Frn);
            }
            var active = Live();
            var times = new double[rounds];
            for (int j = 0; j < rounds; j++)
            {
                var start = Stopwatch.GetTimestamp();
                var result = Window();
                times[j] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                GC.KeepAlive(result);
            }
            Array.Sort(times);
            var median = (times[rounds / 2] + times[(rounds - 1) / 2]) / 2;
            if (report) Console.WriteLine($"{label}: {median:F1} ms, live {(active-before)/MiB:F1} MiB, checksum {checksum:x16}");
            GC.KeepAlive(held);
        }
        GC.KeepAlive(programs);
        GC.KeepAlive(map);
        GC.KeepAlive(files);
    }
}
