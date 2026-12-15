using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using search.Models;
using Xunit;

namespace search.Tests
{
    public class DriveNodeIndexTests
    {
        const string WindowsOnly = "the samples are paths on Windows drives (C:\\, D:\\)";

        sealed class TestNode : INode
        {
            readonly string path;

            public TestNode(string path) => this.path = path;
            public override string FullName => path;
            public override string Name => Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
            public override FileAttributes Attributes { get; protected set; }
            public override ulong Size { get; protected set; }
            public override DateTime LastChangeTime { get; protected set; }
        }

        static NonBlocking.ConcurrentDictionary<object, INode> Map(params INode[] nodes)
        {
            var result = new NonBlocking.ConcurrentDictionary<object, INode>(NodePath.KeyComparer);
            foreach (var node in nodes) result[node] = node;
            return result;
        }

        [Fact]
        public void FreshSingleDriveSnapshotReusesTheMftDenseArray()
        {
            var root = new TestNode(@"C:\");
            var file = new TestNode(@"C:\one.txt");
            IReadOnlyList<INode> dense = new INode[] { root, file };
            var index = new DriveNodeIndex();

            index.ReplaceDrive(@"C:\", Map(root, file), dense);

            Assert.Equal(2, index.Count);
            Assert.True(index.TryGetValue(@"C:\one.txt", out var found));
            Assert.Same(file, found);
            Assert.True(index.TryGetDenseSnapshot(out var snapshot));
            Assert.Same(dense, snapshot);
        }

        [Fact]
        public void MembershipChangeInvalidatesDenseSnapshot()
        {
            var root = new TestNode(@"C:\");
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", Map(root), new INode[] { root });

            var added = new TestNode(@"C:\new.txt");
            Assert.Same(added, index.GetOrAdd(added, added));

            Assert.False(index.TryGetDenseSnapshot(out _));
            Assert.True(index.TryGetValue(@"C:\new.txt", out var found));
            Assert.Same(added, found);
        }

        [Fact]
        public void CompactBaseAndDeltaExposeOneLogicalEntryPerPath()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            var original = new TestNode(@"C:\one.txt");
            IReadOnlyList<INode> dense = new INode[] { original };
            var prepared = DriveNodeIndex.PrepareDrive(dense, dense, cancellationToken: TestContext.Current.CancellationToken);
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", prepared);

            var replacement = new TestNode(@"C:\one.txt");
            index[replacement.FullName] = replacement;

            Assert.Equal(1, index.Count);
            Assert.True(index.TryGetValue(original, out var found));
            Assert.Same(replacement, found);
            Assert.Single(index);
            Assert.Same(replacement, Assert.Single(index).Value);
        }

        [Fact]
        public void RemovingTransientAdditionRestoresZeroCopyDenseSnapshot()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            var original = new TestNode(@"C:\one.txt");
            IReadOnlyList<INode> dense = new INode[] { original };
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", DriveNodeIndex.PrepareDrive(dense, dense, cancellationToken: TestContext.Current.CancellationToken));
            var added = new TestNode(@"C:\two.txt");
            index.GetOrAdd(added, added);

            Assert.True(index.TryRemove(added.FullName, out var removed));
            Assert.Same(added, removed);
            Assert.True(index.TryGetDenseSnapshot(out var restored));
            Assert.Same(dense, restored);
            Assert.Equal(1, index.Count);
        }

        [Fact]
        public void DenseScanCopiesRunsBetweenChangedEntriesAndKeepsLiveReplacements()
        {
            var root = OperatingSystem.IsWindows() ? @"Q:\" : "/";
            var parent = FileNode.Create(root, new NodeMetadataSnapshot(true, 0, default));
            var state = new NodeMetadataSnapshot(false, 10, default);
            var nodes = Enumerable.Range(0, 100).Select(i =>
            {
                var file = FileNode.Create($"file-{i}", state);
                file.LinkTo(parent);
                return file;
            }).ToArray();
            var index = new DriveNodeIndex();
            index.ReplaceDrive(root, DriveNodeIndex.PrepareDrive(nodes, cancellationToken: TestContext.Current.CancellationToken));
            Assert.True(index.TryRemove(nodes[^1], out _));
            Assert.True(index.TryRemove(nodes[0].FullName, out _));
            Assert.True(index.TryRemove(nodes[50], out _));
            var replacement = FileNode.Create(nodes[49].FullName, state);
            var added = FileNode.Create(Path.Join(root, "new"), state);
            index[replacement.FullName] = replacement;
            index[added.FullName] = added;
            var expected = nodes[1..49].Concat(nodes[51..^1]).Append(replacement).Append(added).ToHashSet<INode>();
            var copy = index.CopySnapshot(() => false);
            Assert.Equal(expected.Count, copy.Count);
            Assert.True(expected.SetEquals(copy));
            Assert.True(expected.SetEquals(index.FilterSnapshot(_ => true, null)));
            Assert.Null(index.CopySnapshot(() => true));
        }

        [Fact]
        public void WideFilterCombinesCompletePartialAndShadowedRanges()
        {
            const int block = 16384;
            var root = OperatingSystem.IsWindows() ? @"Q:\" : "/";
            var nodes = Enumerable.Range(0, 3 * block + 5)
                .Select(i => new TestNode(Path.Join(root, $"file-{i}"))).ToArray();
            var index = new DriveNodeIndex();
            index.ReplaceDrive(root, DriveNodeIndex.PrepareDrive(nodes, cancellationToken: TestContext.Current.CancellationToken));
            Assert.True(index.TryRemove(nodes[block], out _));
            Assert.True(index.TryRemove(nodes[2 * block - 1], out _));
            var matches = index.FilterSnapshot(n => !ReferenceEquals(n, nodes[2 * block + 8]), null);
            Assert.Equal(nodes.Length - 3, matches.Count);
            Assert.True(matches.ToHashSet().SetEquals(nodes.Except(new[]
                { nodes[block], nodes[2 * block - 1], nodes[2 * block + 8] })));
        }

        [Fact]
        public void CopySnapshotMergesBaseReplacementsRemovalsAndAdditions()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            var keep = new TestNode(@"C:\keep.txt");
            var remove = new TestNode(@"C:\remove.txt");
            var replace = new TestNode(@"C:\replace.txt");
            IReadOnlyList<INode> dense = new INode[] { keep, remove, replace };
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", DriveNodeIndex.PrepareDrive(dense, dense, cancellationToken: TestContext.Current.CancellationToken));
            var replacement = new TestNode(replace.FullName);
            var added = new TestNode(@"C:\added.txt");

            Assert.True(index.TryRemove(remove.FullName, out _));
            index[replace.FullName] = replacement;
            index[added.FullName] = added;
            var snapshot = index.CopySnapshot(() => false);

            Assert.Equal(3, snapshot.Count);
            Assert.Contains(keep, snapshot);
            Assert.Contains(replacement, snapshot);
            Assert.Contains(added, snapshot);
            Assert.DoesNotContain(remove, snapshot);
            Assert.DoesNotContain(replace, snapshot);
        }

        [Fact]
        public void FilterSnapshotMatchesOverBaseAndDeltaWithoutTheFullCopy()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            var keep = new TestNode(@"C:\keep.txt");
            var remove = new TestNode(@"C:\remove.txt");
            var replace = new TestNode(@"C:\replace.txt");
            var other = new TestNode(@"C:\other.log");
            IReadOnlyList<INode> dense = new INode[] { keep, remove, replace, other };
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", DriveNodeIndex.PrepareDrive(dense, dense, cancellationToken: TestContext.Current.CancellationToken));
            var replacement = new TestNode(replace.FullName);
            var added = new TestNode(@"C:\added.txt");
            var addedMiss = new TestNode(@"C:\added.log");

            //No delta yet: the dense array is matched directly
            var fresh = index.FilterSnapshot(n => n.Name.EndsWith(".txt"), () => false);
            Assert.Equal(new INode[] { keep, remove, replace }, fresh.OrderBy(n => n.Name).ToArray());

            Assert.True(index.TryRemove(remove.FullName, out _));
            index[replace.FullName] = replacement;
            index[added.FullName] = added;
            index[addedMiss.FullName] = addedMiss;
            var filtered = index.FilterSnapshot(n => n.Name.EndsWith(".txt"), () => false);

            //Same membership CopySnapshot would produce, then filtered - tombstoned and
            //shadowed base nodes are gone, delta additions are matched too
            Assert.Equal(3, filtered.Count);
            Assert.Contains(keep, filtered);
            Assert.Contains(replacement, filtered);
            Assert.Contains(added, filtered);
            Assert.DoesNotContain(remove, filtered);
            Assert.DoesNotContain(replace, filtered);
            Assert.DoesNotContain(other, filtered);
            Assert.DoesNotContain(addedMiss, filtered);
            var expected = index.CopySnapshot(() => false).Where(n => n.Name.EndsWith(".txt"));
            Assert.Equal(expected.OrderBy(n => n.Name), filtered.OrderBy(n => n.Name));

            Assert.Null(index.FilterSnapshot(_ => true, () => true));
        }

        [Fact]
        public void FilterSnapshotSearchesWhileADrivesFirstScanIsStillReadingTheDisk()
        {
            //BeginSnapshot marks the drive before its first scan publishes anything, so the
            //shard carries an EMPTY dense array. A search in that window must still work.
            var indexed = new TestNode(@"D:\already.txt");
            IReadOnlyList<INode> dense = new INode[] { indexed };
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"D:\", DriveNodeIndex.PrepareDrive(dense, dense, cancellationToken: TestContext.Current.CancellationToken));
            index.BeginSnapshot(@"C:\");

            Assert.Equal(new INode[] { indexed },
                index.FilterSnapshot(n => n.Name.EndsWith(".txt"), () => false));

            //A file created during that scan lives only in the empty shard's delta
            var live = new TestNode(@"C:\live.txt");
            index[live.FullName] = live;
            var filtered = index.FilterSnapshot(n => n.Name.EndsWith(".txt"), () => false);

            Assert.Equal(2, filtered.Count);
            Assert.Contains(live, filtered);
            Assert.Contains(indexed, filtered);

            //And the same holds for an empty replacement that had to preserve that delta
            index.ReplaceDrive(@"C:\", DriveNodeIndex.Empty, preserveMutationsAfter: 0,
                existsOnDisk: _ => true);
            Assert.Contains(live,
                index.FilterSnapshot(n => n.Name.EndsWith(".txt"), () => false));
        }

        [Fact]
        public void CompactBaseResolvesProbeChainsAndMisses()
        {
            var nodes = Enumerable.Range(0, 5000)
                .Select(i => (INode)new TestNode($@"C:\group{i % 37}\file{i}.bin"))
                .ToArray();
            var prepared = DriveNodeIndex.PrepareDrive(nodes, nodes, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(nodes.Length, prepared.Count);
            foreach (var node in nodes)
            {
                Assert.True(prepared.Base.TryGetValue(node.FullName, out var found));
                Assert.Same(node, found);
            }
            for (var i = 0; i < 1000; i++)
                Assert.False(prepared.Base.TryGetValue($@"C:\missing\file{i}.bin", out _));
        }

        [Fact]
        public void CompactBaseKeepsOneEntryAndLatestValueForDuplicatePath()
        {
            var first = new TestNode(@"C:\same.txt");
            var latest = new TestNode(@"C:\same.txt");
            var prepared = DriveNodeIndex.PrepareDrive(new INode[] { first, latest }, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, prepared.Count);
            Assert.True(prepared.Base.TryGetValue(first.FullName, out var found));
            Assert.Same(latest, found);
            Assert.Null(prepared.DenseNodes);
        }

        [Fact]
        public void CompactBaseBuildIsCancellable()
        {
            var nodes = new INode[] { new TestNode(@"C:\one.txt") };
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();

            Assert.Throws<OperationCanceledException>(() =>
                DriveNodeIndex.PrepareDrive(nodes, nodes, canceled.Token));
        }

        [Fact]
        public void ReplacingOneDriveKeepsTheOtherDriveAndDropsOldEntries()
        {
            var oldC = new TestNode(@"C:\old.txt");
            var newC = new TestNode(@"C:\new.txt");
            var d = new TestNode(@"D:\kept.txt");
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", Map(oldC));
            index.ReplaceDrive(@"D:\", Map(d));

            index.ReplaceDrive(@"C:\", Map(newC));

            Assert.False(index.TryGetValue(oldC, out _));
            Assert.True(index.TryGetValue(newC, out _));
            Assert.True(index.TryGetValue(d, out _));

            index.ReplaceDrive(@"C:\", Map());
            Assert.False(index.TryGetValue(newC, out _));
            Assert.True(index.TryGetValue(d, out _));
            Assert.Equal(1, index.Count);
        }

        [Fact]
        public void RemovalHookRunsWhileTheEntryAndItsShardAreStillPublished()
        {
            var root = new TestNode(@"C:\");
            var parent = new TestNode(@"C:\Users");
            var file = new TestNode(@"C:\Users\probe.bin");
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", Map(root, parent, file));
            var observedFile = false;
            var observedParent = false;

            Assert.True(index.TryRemove(file.FullName, current =>
            {
                observedFile = index.TryGetValue(file.FullName, out var indexedFile)
                    && ReferenceEquals(indexedFile, current);
                observedParent = index.TryGetValue(parent.FullName, out var indexedParent)
                    && ReferenceEquals(indexedParent, parent);
            }, out var removed));

            Assert.True(observedFile);
            Assert.True(observedParent);
            Assert.Same(file, removed);
            Assert.False(index.TryGetValue(file.FullName, out _));
            Assert.True(index.TryGetValue(parent.FullName, out _));
        }

        [Fact]
        public void ScanPublicationPreservesOnlyLiveMutationsNewerThanItsWatermark()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            var root = new TestNode(@"C:\");
            var renamedOld = new TestNode(@"C:\draft.tmp");
            var changedBeforeScan = new TestNode(@"C:\already-live.txt");
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", Map(root, renamedOld));
            index[changedBeforeScan.FullName] = changedBeforeScan;
            var watermark = index.BeginSnapshot(@"C:\");

            //These are the create + rename mutations delivered while the immutable MFT
            //snapshot is being built. Its stale result still contains draft.tmp and an
            //older identity for already-live.txt, but does not contain final.txt.
            Assert.True(index.TryRemove(renamedOld.FullName, out _));
            var final = new TestNode(@"C:\final.txt");
            index[final.FullName] = final;
            Assert.True(index.Touch(root, root));
            var scannedRoot = new TestNode(root.FullName);
            var staleDraft = new TestNode(renamedOld.FullName);
            var freshAlreadyLive = new TestNode(changedBeforeScan.FullName);

            index.ReplaceDrive(@"C:\", DriveNodeIndex.PrepareDrive(
                new INode[] { scannedRoot, staleDraft, freshAlreadyLive }, cancellationToken: TestContext.Current.CancellationToken), watermark);

            Assert.False(index.TryGetValue(renamedOld.FullName, out _));
            Assert.True(index.TryGetValue(final.FullName, out var publishedFinal));
            Assert.Same(final, publishedFinal);
            Assert.True(index.TryGetValue(root.FullName, out var publishedRoot));
            Assert.Same(root, publishedRoot); //the in-place post-watermark touch survived
            Assert.True(index.TryGetValue(changedBeforeScan.FullName, out var publishedPrior));
            Assert.Same(freshAlreadyLive, publishedPrior); //an older delta did not shadow the scan
        }

        /// <summary>
        /// A temp file written before a scan and renamed away while the scan reads the
        /// disk: its record may already have been read under the old name. The removal of
        /// an entry the current base never held leaves no trace by default; while a
        /// snapshot is pending it must leave a tombstone, or the stale scan resurrects the
        /// name as a phantom row.
        /// </summary>
        [Fact]
        public void RemovalWhileASnapshotIsPendingKeepsAStaleScanFromResurrectingTheEntry()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            var root = new TestNode(@"C:\");
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", Map(root));
            var temp = new TestNode(@"C:\save.tmp");
            index[temp.FullName] = temp;

            var watermark = index.BeginSnapshot(@"C:\");
            Assert.True(index.TryRemove(temp.FullName, out _)); //renamed away mid-scan
            var final = new TestNode(@"C:\save.txt");
            index[final.FullName] = final;
            Assert.False(index.TryGetValue(temp.FullName, out _));

            index.ReplaceDrive(@"C:\", DriveNodeIndex.PrepareDrive(new INode[]
                { new TestNode(root.FullName), new TestNode(temp.FullName) }, cancellationToken: TestContext.Current.CancellationToken), watermark,
                _ => true); //the disk is not even asked: the removal is newer than the scan

            Assert.False(index.TryGetValue(temp.FullName, out _));
            Assert.True(index.TryGetValue(final.FullName, out var published));
            Assert.Same(final, published);

            //No snapshot pending => a transient add/remove pair leaves nothing behind, as
            //before: the zero-copy dense snapshot of a clean publication survives it
            var clean = new INode[] { new TestNode(root.FullName) };
            index.ReplaceDrive(@"C:\", DriveNodeIndex.PrepareDrive(clean, clean, cancellationToken: TestContext.Current.CancellationToken));
            Assert.True(index.TryGetDenseSnapshot(out _));
            index[final.FullName] = final;
            Assert.True(index.TryRemove(final.FullName, out _));
            Assert.True(index.TryGetDenseSnapshot(out _));
        }

        [Fact]
        public void SkippedSnapshotReleasesItsMarkAndLeavesNoEmptyShardBehind()
        {
            var index = new DriveNodeIndex();
            index.BeginSnapshot(@"D:\");
            Assert.True(index.IsEmpty);
            index.EndSnapshot(@"D:\");
            Assert.True(index.TryGetDenseSnapshot(out var nodes));
            Assert.Empty(nodes);

            var kept = new TestNode(@"D:\kept.txt");
            index[kept.FullName] = kept;
            index.BeginSnapshot(@"D:\");
            index.EndSnapshot(@"D:\");
            Assert.True(index.TryGetValue(kept.FullName, out _)); //a used shard stays
        }

        [Fact]
        public void MetadataOnlyUpdatesKeepTheDenseSnapshotOutsideAScan()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            var node = new TestNode(@"C:\growing.log");
            var dense = new INode[] { node };
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", DriveNodeIndex.PrepareDrive(dense, dense, cancellationToken: TestContext.Current.CancellationToken));
            node.AddSizeDelta(42);
            Assert.True(index.Touch(node, node));
            Assert.True(index.TryGetDenseSnapshot(out var snapshot));
            Assert.Same(dense, snapshot);
            Assert.Equal(42UL, snapshot[0].Size);

            index.BeginSnapshot(@"C:\");
            Assert.True(index.Touch(node, node));
            index.EndSnapshot(@"C:\"); //cancelled F12 releases metadata-only overlays
            Assert.True(index.TryGetDenseSnapshot(out snapshot));
            Assert.Same(dense, snapshot);
        }

        /// <summary>
        /// Changes the journal reported before the scan started normally lose to the scan.
        /// Where the scan disagrees with such a change - a path it lacks that the live
        /// pipeline added, a path it still holds that the live pipeline removed - the disk
        /// decides, and the live pipeline wins when the disk cannot say.
        /// </summary>
        [Fact]
        public void ScanPublicationLetsTheDiskArbitratePreWatermarkDisagreements()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            var root = new TestNode(@"C:\");
            var stale = new TestNode(@"C:\gone.txt");
            var index = new DriveNodeIndex();
            index.ReplaceDrive(@"C:\", Map(root, stale));
            var unseen = new TestNode(@"C:\unseen.txt");
            var vanished = new TestNode(@"C:\vanished.txt");
            var protectedAdd = new TestNode(@"C:\protected.txt");
            index[unseen.FullName] = unseen;
            index[vanished.FullName] = vanished;
            index[protectedAdd.FullName] = protectedAdd;
            Assert.True(index.TryRemove(stale.FullName, out _));
            var watermark = index.MutationVersion; //All of the above predates the scan

            var onDisk = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase)
            {
                [unseen.FullName] = true,      //exists but the scan missed it => kept
                [vanished.FullName] = false,   //really gone => the scan wins
                [protectedAdd.FullName] = null, //cannot tell => the live pipeline wins
                [stale.FullName] = false        //the scan still lists it => stays removed
            };
            index.ReplaceDrive(@"C:\", DriveNodeIndex.PrepareDrive(new INode[]
                { new TestNode(root.FullName), new TestNode(stale.FullName) }, cancellationToken: TestContext.Current.CancellationToken), watermark,
                path => onDisk.TryGetValue(path, out var exists) ? exists : false);

            Assert.True(index.TryGetValue(unseen.FullName, out var keptUnseen));
            Assert.Same(unseen, keptUnseen);
            Assert.False(index.TryGetValue(vanished.FullName, out _));
            Assert.True(index.TryGetValue(protectedAdd.FullName, out var keptProtected));
            Assert.Same(protectedAdd, keptProtected);
            Assert.False(index.TryGetValue(stale.FullName, out _));

            //Without a disk oracle the scan is authoritative for everything before the watermark
            index.ReplaceDrive(@"C:\", DriveNodeIndex.PrepareDrive(new INode[]
                { new TestNode(root.FullName) }, cancellationToken: TestContext.Current.CancellationToken), index.MutationVersion + 1);
            Assert.False(index.TryGetValue(unseen.FullName, out _));
        }
    }
}
