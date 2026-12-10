using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using search.Models;
using Xunit;

namespace search.Tests
{
    public class TransferProgressTests
    {
        [Theory]
        [InlineData(0UL, 1L)]
        [InlineData(579UL, 579L)]
        [InlineData(ulong.MaxValue, long.MaxValue)]
        public void CachedNtfsSizeBecomesBoundedProgressWork(ulong size, long expected)
            => Assert.Equal(expected, MainWindow.SizeAsWork(size));

        /// <summary>
        /// The clipboard hands a folder over as "/huge/DEV/". Looked up with the slash, the
        /// indexed folder was not found and a 76 GB copy started with the estimate 1 B.
        /// </summary>
        [Fact]
        public void FolderNamedWithTrailingSeparatorIsEstimatedFromItsIndexedSize()
        {
            var root = Path.Combine(Path.GetTempPath(), $"win-search-slash-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var archive = Path.Combine(root, "logs.zip");
            try
            {
                using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
                {
                    zip.CreateEntry("Logs/");
                    using (var w = new StreamWriter(zip.CreateEntry("Logs/app.txt").Open())) w.Write("hello");
                }
                Assert.True(SearchModel.AddArchive(new FileNode(archive)));
                var folder = Path.Combine(archive, "Logs");

                foreach (var named in new[] { folder + Path.DirectorySeparatorChar, folder + Path.AltDirectorySeparatorChar })
                {
                    var indexed = SearchModel.FindByPath(named);
                    Assert.Same(SearchModel.FindByPath(folder), indexed);
                    Assert.Equal(5L, MainWindow.CachedTransferWork(named, indexed));
                }
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void ClipboardFolderPathLosesItsTrailingSeparator()
        {
            var sep = Path.DirectorySeparatorChar;
            var folder = Path.Combine(Path.GetTempPath(), "DEV");
            Assert.Equal(folder, FileClipboard.LocalPath(folder + sep));
            Assert.Equal(folder, FileClipboard.LocalPath(folder + sep + sep));
            Assert.Equal(folder, FileClipboard.LocalPath(folder));
            var bareRoot = Path.GetPathRoot(folder);
            Assert.Equal(bareRoot, FileClipboard.LocalPath(bareRoot));
            Assert.Null(FileClipboard.LocalPath(null));
        }

        [Theory]
        [InlineData(FileTransferAction.Copy, "en", "Copy")]
        [InlineData(FileTransferAction.Move, "en", "Move")]
        [InlineData(FileTransferAction.SymbolicLink, "en", "Symbolic link")]
        [InlineData(FileTransferAction.HardLink, "en", "Hard link / directory junction")]
        [InlineData(FileTransferAction.SymbolicLink, "cs", "Symbolický odkaz")]
        public void StatusTextsNameTheActionAsTheActionDialogDoes(
            FileTransferAction action, string cultureName, string expected)
            => Assert.Equal(expected, MainWindow.ActionName(action, CultureInfo.GetCultureInfo(cultureName)));

        [Theory]
        [InlineData(100UL, 100UL, 0L)]
        [InlineData(90UL, 100UL, 0L)]
        [InlineData(579UL, 123UL, 456L)]
        public void WatcherSizeGrowthNeverReportsNegativeProgress(
            ulong current,
            ulong initial,
            long expected)
            => Assert.Equal(expected, MainWindow.PositiveSizeGrowth(current, initial));

        [Theory]
        [InlineData(100UL, 100UL, 0L)]
        [InlineData(100UL, 110UL, 0L)]
        [InlineData(579UL, 123UL, 456L)]
        public void WatcherSizeDecreaseNeverReportsNegativeProgress(
            ulong initial,
            ulong current,
            long expected)
            => Assert.Equal(expected, MainWindow.PositiveSizeDecrease(initial, current));

        [Theory]
        [InlineData(65, "1:05")]
        [InlineData(3661, "1:01:01")]
        [InlineData(90061, "1.01:01:01")]
        public void ElapsedTimeUsesACompactReadableFormat(int seconds, string expected)
            => Assert.Equal(expected, TransferProgressWindow.FormatDuration(
                TimeSpan.FromSeconds(seconds)));

        [Theory]
        [InlineData(0L, "0 B")]
        [InlineData(1536L, "1.5 KB")]
        [InlineData(1073741824L, "1 GB")]
        public void ByteCountsUseCompactBinaryUnits(long bytes, string expected)
            => Assert.Equal(expected, TransferProgressWindow.FormatBytes(bytes));

        [Fact]
        public void ByteCountsDoNotDependOnTheMachineDecimalSeparator()
        {
            var originalCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("cs-CZ");

                Assert.Equal("1.5 KB", TransferProgressWindow.FormatBytes(1536));
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
        }

        [Theory]
        [InlineData(100L, 100L, 99L)]
        [InlineData(120L, 100L, 99L)]
        [InlineData(1L, 1L, 0L)]
        [InlineData(42L, 100L, 42L)]
        public void PassiveObservationCannotClaimCompletion(
            long observed,
            long total,
            long expected)
            => Assert.Equal(expected,
                TransferProgressWindow.CapIncompleteProgress(observed, total));

        [Fact]
        public void SingleItemDescriptionUsesItsFullPath()
        {
            const string path = @"C:\source\project";

            Assert.Equal($"\"{path}\"", FileOperationText.DescribeItems(new[] { path }));
        }

        [Theory]
        [InlineData("en", "2 items")]
        [InlineData("cs", "položky (2)")]
        public void MultipleItemDescriptionKeepsTheCount(string cultureName, string expected)
            => Assert.Equal(
                expected,
                FileOperationText.DescribeItems(new[] { @"C:\one", @"C:\two" },
                    CultureInfo.GetCultureInfo(cultureName)));

        [Fact]
        public void NativeCancellableCopyPreservesFileContents()
        {
            var root = CreateRoot();
            try
            {
                var source = Path.Combine(root, "source.bin");
                var destination = Path.Combine(root, "destination.bin");
                var content = new byte[2 * 1024 * 1024 + 137];
                new Random(42).NextBytes(content);
                File.WriteAllBytes(source, content);
                using var cancellation = new CancellationTokenSource();

                var errors = source.UniversalCopyOrMove(
                    destination,
                    overwrite: false,
                    cancellationToken: cancellation.Token);

                Assert.Empty(errors);
                Assert.Equal(content, File.ReadAllBytes(destination));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void CancelledCopyStopsBeforeCreatingTheDestination()
        {
            var root = CreateRoot();
            try
            {
                var source = Path.Combine(root, "source.bin");
                var destination = Path.Combine(root, "destination.bin");
                File.WriteAllBytes(source, new byte[1024]);
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();

                Assert.Throws<OperationCanceledException>(() =>
                    source.UniversalCopyOrMove(
                        destination,
                        overwrite: false,
                        cancellationToken: cancellation.Token));
                Assert.False(File.Exists(destination));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [AvaloniaFact]
        public void CompletedVisibleProgressWindowCloses()
        {
            var window = new TransferProgressWindow("Test operation");
            window.Begin(100);
            window.Show();
            Assert.True(window.IsVisible);

            window.Complete();

            Assert.False(window.IsVisible);
        }

        [AvaloniaFact]
        public void CollisionDialogDoesNotUseProgressWindowBeforeItIsShown()
        {
            var main = new Window();
            var progress = new TransferProgressWindow("Test operation");
            main.Show();

            //A dialog needs a visible owner - the hidden progress window cannot be one
            var owner = MainWindow.CollisionDialogOwner(progress, main);
            Assert.Same(main, owner);
            var collision = new Window();
            collision.Show(owner);
            collision.Close();

            progress.Show(main);
            Assert.Same(progress, MainWindow.CollisionDialogOwner(progress, main));
            progress.Complete();
            main.Close();
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void FileCopyPreservesRelativeSymlinkIncludingMissingTarget(bool cancellable, bool dangling)
        {
            var root = CreateRoot();
            try
            {
                var target = Path.Combine(root, "payload.txt");
                if (!dangling) File.WriteAllText(target, "payload");
                var source = Path.Combine(root, "source.txt");
                var destination = Path.Combine(root, "copied.txt");
                File.CreateSymbolicLink(source, "payload.txt");
                using var cancellation = new CancellationTokenSource();
                var errors = source.UniversalCopyOrMove(destination, false,
                    cancellationToken: cancellable ? cancellation.Token : CancellationToken.None);
                Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
                Assert.Equal("payload.txt", new FileInfo(destination).LinkTarget);
                Assert.True(File.GetAttributes(destination).HasFlag(FileAttributes.ReparsePoint));
                if (!dangling) Assert.Equal("payload", File.ReadAllText(target));
                else Assert.False(File.Exists(target));
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void FileCopyOverwritesDestinationLinkWithoutChangingItsTarget(bool cancellable, bool sourceIsLink)
        {
            var root = CreateRoot();
            try
            {
                var oldTarget = Path.Combine(root, "old.txt");
                File.WriteAllText(oldTarget, "keep me");
                var target = Path.Combine(root, "new.txt");
                File.WriteAllText(target, "new content");
                var source = Path.Combine(root, "source.txt");
                if (sourceIsLink) File.CreateSymbolicLink(source, target);
                else File.WriteAllText(source, "new content");
                var destination = Path.Combine(root, "destination.txt");
                File.CreateSymbolicLink(destination, oldTarget);
                using var cancellation = new CancellationTokenSource();
                var token = cancellable ? cancellation.Token : CancellationToken.None;
                Assert.NotEmpty(source.UniversalCopyOrMove(destination, false, cancellationToken: token));
                Assert.Equal(oldTarget, new FileInfo(destination).LinkTarget);
                Assert.Empty(source.UniversalCopyOrMove(destination, true, cancellationToken: token));
                Assert.Equal("keep me", File.ReadAllText(oldTarget));
                Assert.Equal(sourceIsLink ? target : null, new FileInfo(destination).LinkTarget);
                Assert.Equal("new content", File.ReadAllText(destination));
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CopyNeverFollowsDanglingDestinationLink(bool overwrite)
        {
            var root = CreateRoot();
            try
            {
                var source = Path.Combine(root, "source.txt");
                File.WriteAllText(source, "payload");
                var absent = Path.Combine(root, "absent.txt");
                var destination = Path.Combine(root, "link.txt");
                File.CreateSymbolicLink(destination, absent);
                var errors = source.UniversalCopyOrMove(destination, overwrite, cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal(overwrite, errors.Count == 0);
                Assert.False(File.Exists(absent));
                Assert.Equal(overwrite ? null : absent, new FileInfo(destination).LinkTarget);
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void DirectoryCopyPreservesNestedFileSymlink()
        {
            var root = CreateRoot();
            try
            {
                var source = Directory.CreateDirectory(Path.Combine(root, "source"));
                File.WriteAllText(Path.Combine(source.FullName, "payload.txt"), "payload");
                File.CreateSymbolicLink(Path.Combine(source.FullName, "link.txt"), "payload.txt");
                var destination = Path.Combine(root, "copy");
                Assert.Empty(source.FullName.UniversalCopyOrMove(destination, false, cancellationToken: TestContext.Current.CancellationToken));
                Assert.Equal("payload.txt", new FileInfo(Path.Combine(destination, "link.txt")).LinkTarget);
                Assert.Equal("payload", File.ReadAllText(Path.Combine(destination, "link.txt")));
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void DirectoryCopyPreservesJunctionInsteadOfTraversingItsTarget()
        {
            var root = CreateRoot();
            var sourceLink = Path.Combine(root, "source", "linked");
            var copiedLink = Path.Combine(root, "copy", "linked");
            try
            {
                var target = Directory.CreateDirectory(Path.Combine(root, "target"));
                File.WriteAllText(Path.Combine(target.FullName, "payload.txt"), "payload");
                var source = Directory.CreateDirectory(Path.Combine(root, "source"));
                Assert.Empty(target.FullName.Hardlink(sourceLink));

                var errors = source.FullName.UniversalCopyOrMove(
                    Path.Combine(root, "copy"),
                    overwrite: false,
                    cancellationToken: new CancellationTokenSource().Token);

                Assert.Empty(errors);
                Assert.True(File.GetAttributes(copiedLink).HasFlag(FileAttributes.ReparsePoint));
                Assert.Equal(
                    target.FullName,
                    new DirectoryInfo(copiedLink).ResolveLinkTarget(returnFinalTarget: false)?.FullName,
                    ignoreCase: true);
            }
            finally
            {
                if (Directory.Exists(copiedLink))
                    Directory.Delete(copiedLink);
                if (Directory.Exists(sourceLink))
                    Directory.Delete(sourceLink);
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void CrossVolumeMoveReplacesTheDestinationInsteadOfMerging()
        {
            var root = CreateRoot();
            try
            {
                var source = Directory.CreateDirectory(Path.Combine(root, "source"));
                File.WriteAllText(Path.Combine(source.FullName, "new.txt"), "new");
                var destination = Directory.CreateDirectory(Path.Combine(root, "destination"));
                File.WriteAllText(Path.Combine(destination.FullName, "old.txt"), "old");

                Assert.Empty(Models.Extensions.MoveDirectoryAcrossVolumes(
                    source.FullName, destination.FullName, overwrite: true));

                Assert.False(Directory.Exists(source.FullName));
                Assert.Equal(new[] { "new.txt" },
                    Directory.GetFiles(destination.FullName).Select(Path.GetFileName).ToArray());
                Assert.Single(Directory.GetDirectories(root)); // No staged copy left behind
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void CrossVolumeMoveWithoutOverwriteRefusesAnExistingDestination()
        {
            var root = CreateRoot();
            try
            {
                var source = Directory.CreateDirectory(Path.Combine(root, "source"));
                File.WriteAllText(Path.Combine(source.FullName, "new.txt"), "new");
                var destination = Directory.CreateDirectory(Path.Combine(root, "destination"));
                File.WriteAllText(Path.Combine(destination.FullName, "old.txt"), "old");

                Assert.Throws<IOException>(() => Models.Extensions.MoveDirectoryAcrossVolumes(
                    source.FullName, destination.FullName, overwrite: false));

                Assert.True(File.Exists(Path.Combine(source.FullName, "new.txt")));
                Assert.Equal(new[] { "old.txt" },
                    Directory.GetFiles(destination.FullName).Select(Path.GetFileName).ToArray());
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void CrossVolumeMoveKeepsADirectoryLinkALink()
        {
            var root = CreateRoot();
            var sourceLink = Path.Combine(root, "link");
            var movedLink = Path.Combine(root, "moved");
            try
            {
                var target = Directory.CreateDirectory(Path.Combine(root, "target"));
                File.WriteAllText(Path.Combine(target.FullName, "payload.txt"), "payload");
                Assert.Empty(target.FullName.Hardlink(sourceLink)); // A junction

                Assert.Empty(Models.Extensions.MoveDirectoryAcrossVolumes(sourceLink, movedLink, overwrite: false));

                Assert.False(Directory.Exists(sourceLink));
                Assert.True(File.GetAttributes(movedLink).HasFlag(FileAttributes.ReparsePoint));
                Assert.Equal(target.FullName,
                    new DirectoryInfo(movedLink).ResolveLinkTarget(returnFinalTarget: false)?.FullName,
                    ignoreCase: true);
                Assert.True(File.Exists(Path.Combine(target.FullName, "payload.txt"))); // Target untouched
            }
            finally
            {
                foreach (var link in new[] { movedLink, sourceLink })
                    if (Directory.Exists(link)) Directory.Delete(link);
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void VolumeCheckTreatsANotYetCreatedDestinationAsItsAncestorsVolume()
        {
            var root = CreateRoot();
            try
            {
                Assert.True(Models.Extensions.OnSameVolume(root, Path.Combine(root, "not", "created")));
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void DirectoryCopyStillCopiesNestedFilesWithBatchedChildNotifications()
        {
            var root = CreateRoot();
            try
            {
                var source = Directory.CreateDirectory(Path.Combine(root, "source"));
                var nested = source.CreateSubdirectory(Path.Combine("one", "two"));
                File.WriteAllText(Path.Combine(source.FullName, "root.txt"), "root");
                File.WriteAllText(Path.Combine(nested.FullName, "nested.txt"), "nested");
                var destination = Path.Combine(root, "copy");

                var errors = source.FullName.UniversalCopyOrMove(
                    destination,
                    overwrite: false,
                    cancellationToken: CancellationToken.None);

                Assert.Empty(errors);
                Assert.Equal("root", File.ReadAllText(
                    Path.Combine(destination, "root.txt")));
                Assert.Equal("nested", File.ReadAllText(
                    Path.Combine(destination, "one", "two", "nested.txt")));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void DeletingJunctionRemovesOnlyTheJunction()
        {
            var root = CreateRoot();
            var junction = Path.Combine(root, "junction");
            try
            {
                var target = Directory.CreateDirectory(Path.Combine(root, "target"));
                var payload = Path.Combine(target.FullName, "payload.txt");
                File.WriteAllText(payload, "payload");
                Assert.Empty(target.FullName.Hardlink(junction));

                new FileNode(junction).Delete();

                Assert.False(Directory.Exists(junction));
                Assert.True(Directory.Exists(target.FullName));
                Assert.Equal("payload", File.ReadAllText(payload));
            }
            finally
            {
                if (Directory.Exists(junction))
                    Directory.Delete(junction);
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void DeletingOneHardLinkPreservesTheOtherLinkAndData()
        {
            var root = CreateRoot();
            try
            {
                var original = Path.Combine(root, "original.txt");
                var link = Path.Combine(root, "link.txt");
                File.WriteAllText(original, "shared payload");
                Assert.Empty(original.Hardlink(link));

                new FileNode(link).Delete();

                Assert.False(File.Exists(link));
                Assert.True(File.Exists(original));
                Assert.Equal("shared payload", File.ReadAllText(original));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void LinkOverwriteNeverDeletesItsOwnSource()
        {
            var root = CreateRoot();
            try
            {
                var source = Path.Combine(root, "source.txt");
                File.WriteAllText(source, "payload");

                Assert.NotEmpty(source.Softlink(source, overwrite: true));
                Assert.NotEmpty(source.Hardlink(source, overwrite: true));

                Assert.Equal("payload", File.ReadAllText(source));
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void AFailedLinkKeepsTheDestinationItWouldHaveReplaced()
        {
            var root = CreateRoot();
            try
            {
                // A hard link to another file system fails the same way: after the destination
                // used to be deleted
                var missing = Path.Combine(root, "missing.txt");
                var destination = Path.Combine(root, "destination.txt");
                File.WriteAllText(destination, "kept");

                Assert.NotEmpty(missing.Hardlink(destination, overwrite: true));

                Assert.Equal("kept", File.ReadAllText(destination));
                Assert.Equal(new[] { destination }, Directory.GetFileSystemEntries(root));

                var folder = Directory.CreateDirectory(Path.Combine(root, "folder")).FullName;
                File.WriteAllText(Path.Combine(folder, "inside.txt"), "kept");
                Assert.Throws<IOException>(() => folder.CreateReplacing(missing, _ => throw new IOException("no link")));
                Assert.Equal("kept", File.ReadAllText(Path.Combine(folder, "inside.txt")));
                Assert.Equal(new[] { destination, folder }, Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal));
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void ALinkReplacesAFileOrAFolderOnceItExists()
        {
            var root = CreateRoot();
            try
            {
                var source = Path.Combine(root, "source.txt");
                File.WriteAllText(source, "new");
                var file = Path.Combine(root, "file.txt");
                File.WriteAllText(file, "old");
                var folder = Directory.CreateDirectory(Path.Combine(root, "folder")).FullName;
                File.WriteAllText(Path.Combine(folder, "old.txt"), "old");

                Assert.Empty(source.Hardlink(file, overwrite: true));
                Assert.Empty(source.Hardlink(folder, overwrite: true));

                Assert.Equal("new", File.ReadAllText(file));
                Assert.Equal("new", File.ReadAllText(folder));
                //Nothing staged or set aside is left
                Assert.Equal(new[] { file, folder, source }, Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal));
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void ACopyOverAnIndexedFileReportsItsNewSizeAndTime()
        {
            var root = CreateRoot();
            try
            {
                var copied = Path.Combine(root, "copied.txt");
                File.WriteAllText(copied, "123456789012");
                var moved = Path.Combine(root, "gone.txt");

                //A create of an indexed path keeps the indexed node: a replaced file also changed
                Assert.Equal(new[] { WatcherChangeTypes.Created },
                    Models.Extensions.TransferredEvents(moved, copied, move: false, replaced: false).Select(e => e.ChangeType));
                Assert.Equal(new[] { WatcherChangeTypes.Created, WatcherChangeTypes.Changed },
                    Models.Extensions.TransferredEvents(moved, copied, move: false, replaced: true).Select(e => e.ChangeType));
                Assert.All(Models.Extensions.TransferredEvents(moved, copied, move: false, replaced: true), e => Assert.Equal(copied, e.FullPath));
                //A move renames the indexed node; a copy that left nothing reports nothing
                var rename = Assert.Single(Models.Extensions.TransferredEvents(moved, copied, move: true, replaced: true));
                Assert.Equal((WatcherChangeTypes.Renamed, copied, moved), (rename.ChangeType, rename.FullPath, rename.OldFullPath));
                Assert.Empty(Models.Extensions.TransferredEvents(copied, moved, move: false, replaced: true));
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void DirectoryMoveOverwriteKeepsAParentThatContainsTheSource()
        {
            var root = CreateRoot();
            try
            {
                // Flattening proj\proj into its parent must not delete the parent first
                var outer = Directory.CreateDirectory(Path.Combine(root, "proj"));
                var inner = Directory.CreateDirectory(Path.Combine(outer.FullName, "proj"));
                File.WriteAllText(Path.Combine(inner.FullName, "payload.txt"), "payload");

                Assert.NotEmpty(inner.FullName.UniversalCopyOrMove(outer.FullName, overwrite: true, move: true, cancellationToken: TestContext.Current.CancellationToken));

                Assert.Equal("payload", File.ReadAllText(Path.Combine(inner.FullName, "payload.txt")));
                Assert.Single(Directory.GetDirectories(root));
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void DirectoryMoveOverwriteReplacesTheDestination()
        {
            var root = CreateRoot();
            try
            {
                var source = Directory.CreateDirectory(Path.Combine(root, "source"));
                File.WriteAllText(Path.Combine(source.FullName, "new.txt"), "new");
                var destination = Directory.CreateDirectory(Path.Combine(root, "destination"));
                File.WriteAllText(Path.Combine(destination.FullName, "old.txt"), "old");

                Assert.Empty(source.FullName.UniversalCopyOrMove(destination.FullName, overwrite: true, move: true, cancellationToken: TestContext.Current.CancellationToken));

                Assert.False(Directory.Exists(source.FullName));
                Assert.Equal(new[] { "new.txt" },
                    Directory.GetFiles(destination.FullName).Select(Path.GetFileName).ToArray());
                Assert.Single(Directory.GetDirectories(root));
            }
            finally { Directory.Delete(root, recursive: true); }
        }

        static string CreateRoot()
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                "win-search-transfer-progress-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return root;
        }
    }
}
