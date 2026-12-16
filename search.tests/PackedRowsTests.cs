using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using search.Models;
using Xunit;

namespace search.Tests
{
    public class PackedRowsTests
    {
        static readonly string Root = OperatingSystem.IsWindows() ? @"Q:\" : "/";
        static string Name(int i) => $"žluťoučký-{i:00000}🐎.txt";

        static PackedRows Rows(string path, params int[] sizes)
        {
            var parent = FileNode.Create(path, new NodeMetadataSnapshot(true, 0, default));
            var chunks = new List<PackedRows.Builder>();
            int number = 0;
            foreach (var size in sizes)
            {
                var chunk = new PackedRows.Builder();
                if (chunks.Count == 0) chunk.AddDirectory(parent);
                int start = chunk.Count;
                for (int i = 0; i < size; i++)
                {
                    number++;
                    chunk.AddFile(Encoding.UTF8.GetBytes(Name(number)),
                        new NodeMetadataSnapshot(false, (ulong)number, DateTime.UnixEpoch.AddTicks(number)));
                }
                chunk.Seal();
                chunk.Link(start, size, parent);
                chunks.Add(chunk);
            }
            return new PackedRows(chunks);
        }

        [Fact]
        public void PartialFramesAndPageBoundariesKeepPathAndIdentity()
        {
            var rows = Rows(Root, 0, 3, 1024, 2049, 7);
            var drive = DriveNodeIndex.PrepareDrive(rows, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Same(rows, drive.DenseNodes);
            Assert.Equal(3084, drive.Count);
            for (int i = 1; i < rows.Count; i++)
            {
                var path = Path.Join(Root, Name(i));
                var node = rows[i];
                Assert.Same(rows[0], node.PathParent);
                Assert.Equal(path, node.FullName);
                Assert.Equal(Root, node.Folder);
                Assert.Equal(Name(i), node.Name);
                Assert.Equal((ulong)i, node.Size);
                Assert.Equal(NodePath.KeyHashCode(path), NodePath.KeyHashCode(node));
                Assert.True(drive.Base.TryGetValue(path, out var found));
                Assert.Same(node, found);
            }
            Assert.False(drive.Base.Contains(Path.Join(Root, "missing")));
            Assert.Throws<ArgumentOutOfRangeException>(() => rows[rows.Count]);
        }

        [Fact]
        public void AsciiAndMixedPagesKeepExactNamesAcrossLinksFiltersAndConcurrentReads()
        {
            var path = Path.Join(Root, "přílohy");
            var dir = FileNode.Create(path, new NodeMetadataSnapshot(true, 0, default));
            var chunk = new PackedRows.Builder();
            var names = Enumerable.Range(0, PackedRows.Capacity + 3)
                .Select(i => $"File-{i:D4}.txt").ToArray();
            names[2] = new string('A', 255);
            names[3] = new string('b', 300);
            names[^2] = Name(99);
            foreach (var name in names)
                chunk.AddFile(Encoding.UTF8.GetBytes(name), new NodeMetadataSnapshot(false, 10, default));
            chunk.Seal();
            chunk.Link(0, names.Length, dir);
            var rows = new PackedRows(new[] { chunk });
            Assert.Equal(OperatingSystem.IsLinux(), rows.Pages[0].AsciiNames);
            Assert.False(rows.Pages[1].AsciiNames);
            var index = new DriveNodeIndex();
            index.ReplaceDrive(path, DriveNodeIndex.PrepareDrive(rows, cancellationToken: TestContext.Current.CancellationToken));

            var cursor = new PackedFile();
            for (int i = 0; i < names.Length; i++)
            {
                var full = Path.Join(path, names[i]);
                Assert.True(rows.Read(i, cursor).NameSpan.SequenceEqual(names[i]));
                Assert.Equal(names[i], rows[i].Name);
                Assert.Equal(full, rows[i].FullName);
                Assert.Same(rows[i], index[full]);
                Assert.Equal(NodePath.KeyHashCode(full), NodePath.KeyHashCode(rows[i]));
                Assert.Equal(0, NodePath.Compare(rows[i], FileNode.Create(full, NodeMetadataSnapshot.From(rows[i]))));
            }
            Parallel.For(0, 1000, i =>
            {
                var n = rows[i % 4];
                Assert.True(n.NameSpan.SequenceEqual(names[i % 4]));
                Assert.Equal(Path.Join(path, names[i % 4]), n.FullName);
            });
            foreach (var term in new[] { "fiLE-", "žluť", "0001" + new string(Path.DirectorySeparatorChar, 2) })
            {
                var filter = new NodeFilter(term);
                Assert.True(index.TryPackedWindow(filter, SearchModel.CompareNames, "+Name", 60,
                    () => false, out var actual, out _));
                Assert.Equal(rows.Where(filter.Matches).Order(Comparer<INode>.Create(SearchModel.CompareNames))
                    .Take(60), actual);
            }
        }

        [Fact]
        public void RepeatedNumericRefreshesUseOnlyCurrentKeysPositionsAndTies()
        {
            var index = new DriveNodeIndex();
            var rows = Rows(Root, 4096);
            index.ReplaceDrive(Root, DriveNodeIndex.PrepareDrive(rows, cancellationToken: TestContext.Current.CancellationToken));
            var path = Path.Join(Root, "live.txt");
            foreach (var limit in new[] { 100, 10, 500, 60 })
            {
                var live = FileNode.Create(path, new NodeMetadataSnapshot(false, (ulong)(limit + 5000), default));
                index[path] = live;
                foreach (var sort in new[] { "+Size", "-Count", "-Size" })
                {
                    var key = SearchModel.SortScalarKey(sort);
                    Assert.True(index.TryPackedWindow(new NodeFilter(""), (a, b) => key(a).CompareTo(key(b)),
                        sort, limit, () => false, out var result, out _));
                    Assert.Equal(rows.Append(live).Select(key).Order().Take(limit), result.Select(key));
                    Assert.Equal(limit, result.Distinct().Count());
                    if (sort == "+Size") Assert.Same(live, result[0]);
                }
            }
        }

        [Fact]
        public void ConcurrentReadersShareOneViewAndMetadataSurvivesItsCollection()
        {
            var rows = Rows(Root, 1);
            var updated = new NodeMetadataSnapshot(FileAttributes.Hidden | FileAttributes.ReadOnly,
                ulong.MaxValue - 7, DateTime.MaxValue);
            var weak = Update(rows, updated);
            GC.Collect();
            Assert.False(weak.IsAlive);
            Assert.Equal(updated, NodeMetadataSnapshot.From(rows[1]));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference Update(PackedRows rows, NodeMetadataSnapshot updated)
        {
            var views = new INode[100];
            Parallel.For(0, views.Length, i => views[i] = rows[1]);
            Assert.All(views, n => Assert.Same(views[0], n));
            views[0].ApplyMetadata(updated);
            return new WeakReference(views[0]);
        }

        [Fact]
        public void ReloadPreservesLiveEditsAndHidesShadowedBaseSlots()
        {
            var index = new DriveNodeIndex();
            var token = TestContext.Current.CancellationToken;
            var rows = Rows(Root, 2500);
            index.ReplaceDrive(Root, DriveNodeIndex.PrepareDrive(rows, cancellationToken: token));
            long watermark = index.BeginSnapshot(Root);
            var edited = rows[1024];
            edited.ApplyMetadata(new NodeMetadataSnapshot(false, 99999, DateTime.UnixEpoch));
            Assert.True(index.Touch(edited, edited));
            Assert.True(index.TryRemove(rows[2048], out _));
            var added = FileNode.Create(Path.Join(Root, "other.txt"), new NodeMetadataSnapshot(false, 88888, default));
            index[added] = added;
            index.ReplaceDrive(Root, DriveNodeIndex.PrepareDrive(Rows(Root, 2500), cancellationToken: token), watermark);
            Assert.Same(edited, index[edited.FullName]);
            Assert.False(index.ContainsKey(rows[2048]));
            Assert.Equal(rows.Count, index.Count);
            Assert.True(index.TryPackedWindow(new NodeFilter(".txt"), (a, b) => b.Size.CompareTo(a.Size),
                "+Size", 4, () => false, out var window, out bool truncated));
            Assert.True(truncated);
            Assert.Same(edited, window[0]);
            Assert.Same(added, window[1]);
            Assert.Equal(new ulong[] { 99999, 88888, 2500, 2499 }, window.Select(n => n.Size));
            var all = index.FilterSnapshot(n => !n.IsDirectory, null, allowPackedCursor: true);
            Assert.Equal(2500, all.Count);
            Assert.All(all, n => Assert.Same(n, index[n.FullName]));
        }

        [Fact]
        public void MixedDrivesAndFiltersMatchAFullSortAndCancelCleanly()
        {
            var index = new DriveNodeIndex();
            var token = TestContext.Current.CancellationToken;
            var first = Path.Join(Root, "one", "docs");
            var second = Path.Join(Root, "two", "docs");
            var other = Path.Join(Root, "archive");
            index.ReplaceDrive(first, DriveNodeIndex.PrepareDrive(Rows(first, 9, 2201), cancellationToken: token));
            index.ReplaceDrive(second, DriveNodeIndex.PrepareDrive(Rows(second, 45, 600), cancellationToken: token));
            index.ReplaceDrive(other, DriveNodeIndex.PrepareDrive(new[] {
                FileNode.Create(Path.Join(other, "first.txt"), new NodeMetadataSnapshot(false, 30, default))
            }, cancellationToken: token));
            var sep = Path.DirectorySeparatorChar;
            var all = index.Values.ToArray();
            foreach (var term in new[] { "", ".txt", "001", $"docs{sep}", $"one{sep}docs{sep}{sep}",
                $":two:{sep}{sep}", $"00012{sep}{sep}", "absent" })
            {
                var filter = new NodeFilter(term);
                var expected = all.Where(filter.Matches).OrderBy(n => n, NodePath.ByFolderThenName).ToArray();
                foreach (int limit in new[] { 23, 4000 })
                {
                    Assert.True(index.TryPackedWindow(filter, NodePath.ByFolderThenName.Compare, "+Folder",
                        limit, () => false, out var window, out bool truncated));
                    Assert.Equal(expected.Length > limit, truncated);
                    Assert.Equal(expected.Take(limit), window);
                    Assert.True(index.TryPackedWindow(filter, (a, b) => NodePath.ByFolderThenName.Compare(b, a),
                        "-Folder", limit, () => false, out var reversed, out _));
                    Assert.Equal(expected.Reverse().Take(limit), reversed);
                }
            }
            Assert.True(index.TryPackedWindow(new NodeFilter(""), null, null,
                23, () => true, out var canceled, out _));
            Assert.Null(canceled);
        }

        [Fact]
        public void OverlappingWindowsDoNotOverwriteEachOthersRowIds()
        {
            var index = new DriveNodeIndex();
            index.ReplaceDrive(Root, DriveNodeIndex.PrepareDrive(Rows(Root, 8000),
                cancellationToken: TestContext.Current.CancellationToken));
            // Start the second query inside the first sort, after filtering filled its buffer.
            bool nested = false;
            int Compare(INode a, INode b)
            {
                if (!nested)
                {
                    nested = true;
                    Assert.True(index.TryPackedWindow(new NodeFilter("00001"), null, null, 10,
                        () => false, out var other, out _));
                    Assert.Equal(Name(1), Assert.Single(other).Name);
                }
                return a.Size.CompareTo(b.Size);
            }
            Assert.True(index.TryPackedWindow(new NodeFilter("079"), Compare, "+Name", 1000,
                () => false, out var window, out _));
            Assert.True(nested);
            Assert.Equal(Enumerable.Range(1, 8000).Where(i => Name(i).Contains("079")).Select(Name),
                window.Select(n => n.Name));
        }

        [Fact]
        public void ParallelProjectionAndNumericSortsAgreeWithOrdinaryRows()
        {
            var rows = Rows(Root, 2233, 5123);
            var index = new DriveNodeIndex();
            index.ReplaceDrive(Root, DriveNodeIndex.PrepareDrive(rows, cancellationToken: TestContext.Current.CancellationToken));
            const int limit = 5000;
            foreach (var sort in new[] { "+LastChangeTime", "-LastChangeTime", "+Size", "-Size", "-Count", "+Count" })
            {
                var key = SearchModel.SortScalarKey(sort);
                Assert.True(index.TryPackedWindow(new NodeFilter(""), (a, b) => key(a).CompareTo(key(b)), sort,
                    limit, () => false, out var window, out bool truncated));
                Assert.True(truncated);
                Assert.Equal(rows.Select(key).Order().Take(limit), window.Select(key));
                Assert.Equal(limit, window.Distinct().Count());
                Assert.All(window, n => Assert.Same(n, index[n.FullName]));
            }
        }

        [Fact]
        public void DuplicatePathsAndContentRanksUseOnlyTheLastLiveIdentity()
        {
            var chunk = new PackedRows.Builder();
            var parent = FileNode.Create(Root, new NodeMetadataSnapshot(true, 0, default));
            chunk.AddDirectory(parent);
            for (int i = 0; i < 300; i++)
                chunk.AddFile(Encoding.UTF8.GetBytes(Name(i % 250)), new NodeMetadataSnapshot(false, (ulong)i, default));
            chunk.Seal();
            chunk.Link(1, 300, parent);
            var rows = new PackedRows(new[] { chunk });
            var index = new DriveNodeIndex();
            index.ReplaceDrive(Root, DriveNodeIndex.PrepareDrive(rows, cancellationToken: TestContext.Current.CancellationToken));
            var hit = rows[251];
            Assert.Same(hit, index[rows[1].FullName]);
            Assert.True(index.TryRemove(rows[2], out _));
            Assert.True(index.TryPackedWindow(new NodeFilter(""),
                (a, b) => ReferenceEquals(b, hit).CompareTo(ReferenceEquals(a, hit)), "+C",
                300, () => false, out var window, out bool truncated));
            Assert.False(truncated);
            Assert.Same(hit, window[0]);
            Assert.Equal(250, window.Count);
            Assert.DoesNotContain(rows[1], window);
            Assert.DoesNotContain(rows[252], window);
            Assert.All(window, n => Assert.Same(n, index[n.FullName]));
        }

        [Fact]
        public void OneSelectedRowCannotPinTheWholePreviousDrive()
        {
            var (held, oldRows, otherPage) = HoldOneRow();
            GC.Collect();
            Assert.False(oldRows.IsAlive);
            Assert.False(otherPage.IsAlive);
            Assert.Equal(Path.Join(Root, Name(1)), held.FullName);
            GC.KeepAlive(held);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (INode, WeakReference, WeakReference) HoldOneRow()
        {
            var rows = Rows(Root, 2048);
            return (rows[1], new WeakReference(rows), new WeakReference(rows.Pages[^1]));
        }
    }
}
