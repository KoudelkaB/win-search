using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using search.Models;
using Xunit;

namespace search.Tests
{
    public class PackedMftTests
    {
        static readonly string Root = OperatingSystem.IsWindows() ? @"Q:\" : "/";
        static ulong Frn(uint entry, ushort generation) => ((ulong)generation << 48) | entry;

        static IFrnNodeSource Read(FakeMft image)
        {
            using var stream = new MemoryStream(image.Image());
            var source = MftDriveReader.GetNodes(stream, image.BytesPerRecord, stream.Length, Root,
                chunkBytes: 13 * image.BytesPerRecord, cancellationToken: TestContext.Current.CancellationToken);
            return Assert.IsAssignableFrom<IFrnNodeSource>(source);
        }

        [Fact]
        public void SparsePagesKeepTheOriginalFrnAndSupportParentsInLaterChunks()
        {
            var image = new FakeMft(1024).AddEmpty(5).AddRoot().AddEmpty(1017)
                .AddRecord(sequence: ushort.MaxValue, attributes: new[] { // 1023
                    FakeMft.FileName(Frn(3072, 4), "příloha 📄.bin"), FakeMft.NonResidentData(1UL << 36) })
                .AddRecord(sequence: 32768, attributes: new[] { FakeMft.FileName(5, "direct.exe") }) // 1024
                .AddRecord(attributes: new[] { FakeMft.FileName(Frn(3072, 3), "stale.bin") })
                .AddEmpty(2046)
                .AddRecord(directory: true, sequence: 4, attributes: new[] { FakeMft.FileName(5, "docs") });
            var source = Read(image);
            var rows = Assert.IsType<PackedRows>(source.DenseNodes);
            Assert.Equal(3, rows.Pages.Length);
            Assert.Equal(new[] { 5UL, Frn(1023, 65535), Frn(1024, 32768), Frn(3072, 4) },
                rows.Select(n => n.Frn));
            Assert.Same(rows[3], rows[1].PathParent);
            Assert.Equal(1UL << 36, rows[0].Size);
            Assert.Equal(3U, rows[0].Count);
            Assert.False(source.TryGetByFrn(Frn(1023, 0), out _));
            Assert.False(source.TryGetByFrn(1025, out _));
            Assert.False(source.TryGetByFrn(2048, out _));
            Assert.False(source.TryGetByFrn(1UL << 40, out _));

            var drive = DriveNodeIndex.PrepareDrive(source, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Same(rows, drive.DenseNodes);
            var map = new UsnDriveWatcher.FrnMap();
            map.Populate(source);
            foreach (var node in rows)
            {
                Assert.True(map.TryGetValue(node.Frn, out var fromJournal));
                Assert.True(drive.Base.TryGetValue(node.FullName, out var fromPath));
                Assert.Same(node, fromJournal);
                Assert.Same(node, fromPath);
                Assert.Equal(NodePath.KeyHashCode(node.FullName), NodePath.KeyHashCode(node));
            }
            Assert.Equal(Path.Join(Root, "docs", "příloha 📄.bin"), rows[1].FullName);
        }

        [Fact]
        public void AliasesInOverflowRecordsShareOneFrnAndContributePerName()
        {
            var frn = Frn(8, 39);
            var image = new FakeMft(1024).AddEmpty(5).AddRoot()
                .AddRecord(directory: true, attributes: new[] { FakeMft.FileName(5, "A") })
                .AddRecord(directory: true, attributes: new[] { FakeMft.FileName(5, "B") })
                .AddRecord(sequence: 39, attributes: new[] {
                    FakeMft.FileName(6, "first.dll"), FakeMft.FileName(6, "second.dll") })
                .AddEmpty(1020)
                .AddRecord(baseReference: frn, attributes: new[] {
                    FakeMft.FileName(7, "third.dll"), FakeMft.FileName(7, "THIRD~1.DLL", ns: 2),
                    FakeMft.NonResidentData(912) });
            var source = Read(image);
            var index = new DriveNodeIndex();
            index.ReplaceDrive(Root, DriveNodeIndex.PrepareDrive(source, cancellationToken: TestContext.Current.CancellationToken));
            Assert.True(source.TryGetByFrn(frn, out var primary));
            Assert.Same(index[Path.Join(Root, "A", "first.dll")], primary);
            Assert.Equal(3 * 912UL, index[Root].Size);
            Assert.Equal(5U, index[Root].Count);
            Assert.Equal(2U, index[Path.Join(Root, "A")].Count);
            Assert.Equal(912UL, index[Path.Join(Root, "B")].Size);
            Assert.True(source.TryGetLinkParents(frn, out var parents));
            Assert.Equal(new ulong[] { 6, 6, 7 }, parents.ToArray());
            Assert.Empty(source.GetFileLinks(Frn(8, 40)));
            Assert.True(index.TryPackedWindow(new NodeFilter(".dll:"), NodePath.ByFolderThenName.Compare,
                "+Folder", 100, () => false, out var files, out bool truncated));
            Assert.False(truncated);
            Assert.Equal(new[] { "first.dll", "second.dll", "third.dll" }, files.Select(n => n.Name));
            Assert.Equal(source.GetFileLinks(frn), files);
            Assert.All(files, n =>
            {
                Assert.Same(index[n.FullName], n);
                Assert.Equal(frn, n.Frn);
                Assert.Equal(912UL, n.Size);
            });
        }

        [Fact]
        public void ExtensionsOfDifferentGenerationsCannotMixNamesAndSizes()
        {
            var image = new FakeMft(1024).AddEmpty(5).AddRoot()
                .AddRecord(sequence: 15, attributes: new[] { FakeMft.FileName(5, "BASE~1.EXE", ns: 2) })
                .AddRecord(baseReference: Frn(6, 14), attributes: new[] {
                    FakeMft.FileName(5, "previous.exe"), FakeMft.NonResidentData(123) })
                .AddRecord(baseReference: Frn(6, 15), attributes: new[] {
                    FakeMft.FileName(5, "current.exe", ns: 3), FakeMft.NonResidentData(456) })
                .AddRecord(baseReference: Frn(6, 15) | (1UL << 40), attributes: new[] {
                    FakeMft.FileName(5, "unrelated.exe"), FakeMft.NonResidentData(777) });
            var source = Read(image);
            Assert.Equal(2, source.Count);
            var file = Assert.Single(source.GetFileLinks(Frn(6, 15)));
            Assert.Equal("current.exe", file.Name);
            Assert.Equal(456UL, file.Size);
            Assert.Equal(file.Size, file.PathParent.Size);
            Assert.False(source.HasMultipleLinks(file.Frn));
        }

        [Fact]
        public void ExecutableCacheKeepsItsOwnPathsAcrossQueriesAndLiveChanges()
        {
            var source = Read(new FakeMft(1024).AddEmpty(5).AddRoot()
                .AddRecord(directory: true, attributes: new[] { FakeMft.FileName(5, "dir.exe") })
                .AddRecord(attributes: new[] { FakeMft.FileName(6, "first.exe") })
                .AddRecord(attributes: new[] { FakeMft.FileName(6, "second.exe") })
                .AddRecord(attributes: new[] { FakeMft.FileName(6, "data.txt") }));
            var index = new DriveNodeIndex();
            index.ReplaceDrive(Root, DriveNodeIndex.PrepareDrive(source, cancellationToken: TestContext.Current.CancellationToken));
            var first = Path.Join(Root, "dir.exe", "first.exe");
            var second = Path.Join(Root, "dir.exe", "second.exe");
            var programs = index.ExecutableSnapshot();
            Assert.True(index.TryRemove(first, out _));
            Assert.Equal(second, Assert.Single(index.ExecutableSnapshot()).FullName);
            Assert.Equal(new[] { first, second }, programs.Select(n => n.FullName).Order());
            Assert.Same(source.DenseNodes[3], index[second]);
        }

        [Fact]
        public void FileViewCanDieWithoutLosingWatcherMetadataOrPooledName()
        {
            var source = Read(new FakeMft(1024).AddEmpty(5).AddRoot()
                .AddRecord(sequence: 3, attributes: new[] { FakeMft.FileName(5, "old.txt") }));
            var (reference, name) = Edit(source);
            GC.Collect();
            Assert.False(reference.IsAlive);
            Assert.True(source.TryGetByFrn(Frn(6, 3), out var current));
            Assert.Same(name, current.Name);
            Assert.Equal(8765UL, current.Size);
            Assert.Equal(DateTime.UnixEpoch, current.LastChangeTime);
            Assert.Same(current, source.DenseNodes[1]);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (WeakReference, string) Edit(IFrnNodeSource source)
        {
            var file = source.DenseNodes[1];
            file.ApplyMetadata(new NodeMetadataSnapshot(false, 8765, DateTime.UnixEpoch));
            return (new WeakReference(file), file.Name);
        }
    }
}
