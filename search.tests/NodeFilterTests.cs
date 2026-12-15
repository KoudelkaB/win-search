using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using search.Models;
using Xunit;

namespace search.Tests
{
    public class NodeFilterTests : IDisposable
    {
        const string WindowsOnly = "the samples are a Windows drive (Q:\\) parsed from a synthetic MFT";

        readonly List<INode> nodes;

        public NodeFilterTests()
        {
            var mft = new FakeMft(1024).AddEmpty(5).AddRoot();
            mft.AddRecord(directory: true, attributes: new[] { FakeMft.FileName(FakeMft.RootEntry, "Docs") }) // 6
               .AddRecord(attributes: new[] { FakeMft.FileName(6, "a.txt") })                                 // 7
               .AddRecord(directory: true, attributes: new[] { FakeMft.FileName(6, "Sub") })                  // 8
               .AddRecord(attributes: new[] { FakeMft.FileName(8, "b.txt") })                                 // 9
               .AddRecord(attributes: new[] { FakeMft.FileName(FakeMft.RootEntry, "c.txt") });                // 10
            nodes = mft.Parse();

            // Stand-in for the SearchModel files index
            var index = new NonBlocking.ConcurrentDictionary<object, INode>(NodePath.KeyComparer);
            foreach (var n in nodes) index[n] = n;
            NodeFilter.Resolve = path =>
                index.TryGetValue(path, out var n) ? n
                : path.Length > 0 && path[^1] != '\\' && index.TryGetValue(path + '\\', out n) ? n
                : null;
        }

        public void Dispose() => NodeFilter.Resolve = SearchModel.FindByPath;

        string[] Matching(string filter)
            => nodes.Where(new NodeFilter(filter).Matches).Select(n => n.Name)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

        [Theory]
        [InlineData("C:\\")]
        [InlineData("C:\\\\")]
        [InlineData("C:\\Work")]
        public void DirectoryFilterTextRoundTrips(string filter)
            => Assert.Equal(filter, new NodeFilter(filter).ToString());

        [Fact]
        public void NameFilterMatchesLeafNames()
        {
            Assert.Equal(new[] { "a.txt", "b.txt", "c.txt" }, Matching(".txt:"));
            Assert.Equal(new[] { "a.txt" }, Matching("a.txt"));
        }

        [Theory]
        [InlineData(":pŘí .txt:|.pdf:", true)]
        [InlineData(":příloha:|.doc:", false)]
        [InlineData(":work/ :src://", true)]
        [InlineData(":src/ :work://", false)]
        [InlineData(":src:/", false)]
        [InlineData(":src/work:/", true)]
        [InlineData(":src/wo/ .TXT:", true)]
        [InlineData(":src/wo:/", false)]
        [InlineData(":data/src/", false)]
        [InlineData(":data/src://", true)]
        [InlineData("data/src// :src/work://", true)]
        [InlineData(":ata/src://", false)]
        [InlineData(":src/work/příloha.txt://", true)]
        [InlineData(":other/dir:|:work:/", true)]
        public void WalkedFilesMatchNamesAndPathBoundaries(string filter, bool matches)
        {
            var root = OperatingSystem.IsWindows() ? @"Q:\" : "/";
            var path = Path.Combine(root, "Data", "Src", "Work", "Příloha.txt");
            var node = new FileNode(path, new NodeMetadataSnapshot(false, 0, default));
            var pattern = new NodeFilter(filter.Replace('/', Path.DirectorySeparatorChar));
            Assert.Equal(matches, pattern.Matches(node));

            var parent = FileNode.Create(root, new NodeMetadataSnapshot(true, 0, default));
            foreach (var name in new[] { "Data", "Src", "Work", "Příloha.txt" })
            {
                var child = FileNode.Create(name, new NodeMetadataSnapshot(name != node.Name, 0, default));
                child.LinkTo(parent);
                parent = child;
            }
            Assert.Equal(matches, pattern.Matches(parent));
            Assert.Equal(node.FullName, parent.FullName);
            Assert.Equal(node.ParentName, parent.ParentName);
            Assert.Equal(0, NodePath.Compare(node, parent));
            Assert.Equal(0, NodePath.ByFolderThenName.Compare(node, parent));
            Assert.True(new NodeFilter(node.Folder).Matches(parent));
        }

        [Fact]
        public void RecursiveRootFiltersExcludeTheRootItself()
        {
            var root = OperatingSystem.IsWindows() ? @"Z:\" : "/";
            var directory = new NodeMetadataSnapshot(true, 0, default);
            var direct = new NodeFilter(root);
            var recursive = new NodeFilter(root + Path.DirectorySeparatorChar);
            var child = new FileNode(Path.Combine(root, "folder"), directory);
            var nested = new FileNode(Path.Combine(root, "folder", "nested"), directory);
            Assert.False(recursive.Matches(new FileNode(root, directory)));
            Assert.True(direct.Matches(child));
            Assert.True(recursive.Matches(child));
            Assert.False(direct.Matches(nested));
            Assert.True(recursive.Matches(nested));
        }

        [Fact]
        public void ParentsFilterMatchesAnyPathComponentWithoutBuildingPaths()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            // "docs\\" = the term must appear anywhere in the full path
            Assert.Equal(new[] { "a.txt", "b.txt", "Docs", "Sub" }, Matching(@"docs\\"));
            Assert.Equal(new[] { "b.txt", "Sub" }, Matching(@"sub\\"));
            Assert.Empty(Matching(@"nowhere\\"));
        }

        [Fact]
        public void AnchoredParentsPatternBindsToASingleComponent()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            // ".txt:" anchored at the end => some path component ends with ".txt"
            Assert.Equal(new[] { "a.txt", "b.txt", "c.txt" }, Matching(@".txt:\\"));

            // ":docs:" fully anchored => some path component named exactly "docs"
            // (regression: used to be matched against the whole path and matched nothing)
            Assert.Equal(new[] { "a.txt", "b.txt", "Docs", "Sub" }, Matching(@":docs:\\"));
            Assert.Equal(new[] { "b.txt", "Sub" }, Matching(@":sub:\\"));
            Assert.Empty(Matching(@":doc:\\")); // exact component name only
        }

        [Fact]
        public void AnchoredParentsPatternWorksOnPathBackedNodes()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            var entry = new FileNode(@"Q:\Docs\arch.zip\inner.txt");
            Assert.True(new NodeFilter(@":docs:\\").Matches(entry));
            Assert.True(new NodeFilter(@":arch.zip:\\").Matches(entry));
            Assert.False(new NodeFilter(@":doc:\\").Matches(entry));
        }

        [Fact]
        public void DirFilterMatchesDirectChildrenOnly()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            Assert.Equal(new[] { "a.txt", "Sub" }, Matching(@"Q:\Docs"));
            Assert.Equal(new[] { "b.txt" }, Matching(@"Q:\Docs\Sub"));
        }

        [Fact]
        public void RecursiveDirFilterMatchesTheWholeSubtree()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            Assert.Equal(new[] { "a.txt", "b.txt", "Sub" }, Matching(@"Q:\Docs\\"));
        }

        [Fact]
        public void DirTermMeansTheSameWithANameTerm()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            // A name term does not widen a single-backslash folder to its subtree
            Assert.Equal(new[] { "a.txt" }, Matching(@"Q:\Docs .txt:"));
            Assert.Empty(Matching(@"Q:\Docs b.txt"));
            Assert.Equal(new[] { "a.txt", "b.txt" }, Matching(@"Q:\Docs\\ .txt:"));
            Assert.Equal(new[] { "b.txt" }, Matching(@"Q:\Docs\\ b.txt"));
        }

        [Fact]
        public void AnchoredFullPathTermMatchesAPathPrefix()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            // ":Q:\Do\\" = a full path starting with "Q:\Do" - Docs itself and everything below it
            Assert.Equal(new[] { "a.txt", "b.txt", "Docs", "Sub" }, Matching(@":Q:\Do\\"));
        }

        [Fact]
        public void AnchoredPathTermWithSingleBackslashEndsInTheParentName()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            // ":Q:\Do\" = directly inside a folder under Q:\ whose name starts with "Do" -
            // Docs\a.txt and Docs\Sub, but not Docs\Sub\b.txt
            Assert.Equal(new[] { "a.txt", "Sub" }, Matching(@":Q:\Do\"));
            Assert.Equal(new[] { "a.txt", "Sub" }, Matching(@":Q:\Docs:\"));
            Assert.Empty(Matching(@":Q:\Do:\"));
            Assert.Equal(new[] { "a.txt" }, Matching(@":Q:\Do\ .txt:"));
            // Unanchored: the match still has to end in the parent's name
            Assert.Equal(new[] { "b.txt" }, Matching(@"ocs\Su\"));
        }

        [Fact]
        public void PathTermAnchorsBindToComponentBoundaries()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            // ':' is a component boundary anywhere in the path, not only the path start
            Assert.Equal(new[] { "b.txt", "Sub" }, Matching(@":Docs\Sub\\"));
            Assert.Equal(new[] { "b.txt" }, Matching(@":Docs\Su\"));
            Assert.Empty(Matching(@":ocs\Sub\\"));
            Assert.Equal(new[] { "b.txt", "Sub" }, Matching(@"ocs\Sub\\"));
            Assert.Equal(new[] { "b.txt", "Sub" }, Matching(@"Docs\Sub:\\"));
            Assert.Empty(Matching(@"Docs\Su:\\"));
        }

        [Fact]
        public void UnknownDirMatchesNothingForIndexedNodes()
        {
            Assert.Empty(Matching(@"Q:\Missing"));
            Assert.Empty(Matching(@"Q:\Missing\\"));
        }

        [Fact]
        public void PathBackedNodesKeepTextualDirSemantics()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            // A zip entry is not in the index - it must still match its textual location
            var entry = new FileNode(@"Q:\Docs\arch.zip\inner.txt");
            Assert.True(new NodeFilter(@"Q:\Docs\\").Matches(entry));
            Assert.True(new NodeFilter(@"Q:\Docs\arch.zip").Matches(entry));
            Assert.False(new NodeFilter(@"Q:\Docs").Matches(entry)); // not a direct child
            Assert.False(new NodeFilter(@"Q:\Other\\").Matches(entry));
        }

        [Fact]
        public void RootDirFilterMatchesRootChildren()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
            Assert.Equal(new[] { "c.txt", "Docs" }, Matching(@"Q:\"));
        }
    }
}
