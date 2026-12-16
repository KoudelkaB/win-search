#if WINDOWS_HOST
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using search.Core;
using search.Models;
using search.Service;
using Xunit;

namespace search.Tests
{
    public class NtfsMetadataTests
    {
        [Fact]
        public void ServiceMftListenerUsesSynchronousTransport()
        {
            using var listener = PipeServer.CreateListener($"WinSearchMft-Test-{Guid.NewGuid():N}");

            Assert.Equal(PipeOptions.None, PipeServer.TransportOptions);
            Assert.False(listener.IsAsync);
        }

        [Fact]
        public async Task SynchronousServiceListenerStopsWhileWaitingForAClient()
        {
            using var cancellation = new CancellationTokenSource();
            using var listener = PipeServer.CreateListener(
                $"WinSearchMft-Test-{Guid.NewGuid():N}");
            var wait = Task.Run(() =>
            {
                try { PipeServer.WaitForConnection(listener, cancellation.Token); }
                catch (ObjectDisposedException) when (cancellation.IsCancellationRequested) { }
            }, cancellationToken: TestContext.Current.CancellationToken);

            cancellation.Cancel();

            await wait.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken: TestContext.Current.CancellationToken);
        }

        [Fact]
        public void ServiceMetadataFramingRoundTripsHitsAndMisses()
        {
            var expected = new NtfsFileMetadata(0x21, 123456789,
                DateTime.UtcNow.ToFileTimeUtc());
            using var stream = new MemoryStream();
            ServicePipe.WriteMetadata(stream, null);
            ServicePipe.WriteMetadata(stream, expected);

            stream.Position = 0;
            Assert.Null(ServicePipe.ReadMetadata(stream));
            Assert.Equal(expected, ServicePipe.ReadMetadata(stream));
            Assert.Equal(stream.Length, stream.Position);
        }

        [Fact]
        public void SnapshotsApplyAllAttributesAndPreserveFileReferences()
        {
            var changed = new DateTime(2026, 7, 23, 12, 0, 0);
            var snapshot = new NodeMetadataSnapshot(
                FileAttributes.ReadOnly | FileAttributes.Hidden, 42, changed);
            var node = new FrnFileNode(@"C:\protected.txt", snapshot,
                0x0007_00000000002A);

            Assert.True(node.Attributes.HasFlag(FileAttributes.ReadOnly));
            Assert.True(node.Attributes.HasFlag(FileAttributes.Hidden));
            Assert.Equal((ulong)42, node.Size);
            Assert.Equal(changed, node.LastChangeTime);
            Assert.Equal(0x0007_00000000002AUL, node.Frn);
        }

        [Fact]
        public void OrdinaryPathNodesDoNotPayForRareNtfsIdentities()
        {
            // x64: object header, path and parent references, size, timestamp, hash and attributes.
            const int fileBytes = 56;
            const int directoryBytes = fileBytes + sizeof(int) + sizeof(uint); // prefix length and count
            Assert.Equal(fileBytes, RuntimeObjectSize(typeof(FileNode)));
            Assert.Equal(fileBytes + sizeof(ulong), RuntimeObjectSize(typeof(FrnFileNode)));
            Assert.Equal(directoryBytes, RuntimeObjectSize(typeof(DirectoryFileNode)));
            Assert.Equal(directoryBytes + sizeof(ulong), RuntimeObjectSize(typeof(FrnDirectoryFileNode)));
            Assert.Equal(24, Unsafe.SizeOf<NodeMetadataSnapshot>());
        }

        [Fact]
        public void RawFilesystemEventsDoNotCarryDeferredSnapshotStorage()
        {
            var raw = new FsEvent(WatcherChangeTypes.Changed, @"C:\raw.test",
                frn: 0x0007_00000000002A, ntfsAttributes: 0x20);
            var node = (INode)new FileNode(raw.FullPath,
                new NodeMetadataSnapshot(false, 1, DateTime.MinValue));
            var metadata = FsEvent.MetadataResult(raw.FullPath, node,
                new NodeMetadataSnapshot(false, 2, DateTime.MinValue), 1);

            Assert.Equal(56, RuntimeObjectSize(raw.GetType()));
            Assert.Equal(96, RuntimeObjectSize(metadata.GetType()));
        }

        [Fact]
        public void FileIdReaderReturnsCurrentMetadataAndRejectsAReusedSequence()
        {
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(path, new byte[137]);
                var root = Path.GetPathRoot(path);
                if (!string.Equals(new DriveInfo(root).DriveFormat, "NTFS",
                    StringComparison.OrdinalIgnoreCase))
                    return;

                using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                Assert.True(GetFileInformationByHandle(file, out var info));
                var frn = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;

                using var reader = NtfsFileMetadataReader.TryOpen(root);
                Assert.NotNull(reader);
                Assert.True(reader.TryRead(frn, out var metadata));
                Assert.Equal((ulong)137, metadata.Size);
                Assert.Equal(0u, metadata.Attributes & 0x10); //Not a directory

                //Same MFT entry with another sequence is a different identity.
                var reused = frn ^ (1UL << 48);
                Assert.False(reader.TryRead(reused, out _));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void LiveMetadataOfAFileStillHeldByItsWriterIsTheCurrentOne()
        {
            var directory = Path.Combine(Path.GetTempPath(),
                $"search-open-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            try
            {
                var root = Path.GetPathRoot(directory);
                if (!string.Equals(new DriveInfo(root).DriveFormat, "NTFS",
                    StringComparison.OrdinalIgnoreCase))
                    return;

                //One file per route: any read of a file lets NTFS publish its pending
                //values, which would hide the divergence from the route tested after it.
                var byReference = Path.Combine(directory, "reference.log");
                var byPath = Path.Combine(directory, "path.log");
                File.WriteAllBytes(byReference, new byte[10]);
                File.WriteAllBytes(byPath, new byte[10]);
                var beforeTheWrite = DateTime.Now.AddDays(-3);
                File.SetLastWriteTime(byReference, beforeTheWrite); //Its close publishes it
                File.SetLastWriteTime(byPath, beforeTheWrite);

                using var referenceWriter = new FileStream(byReference, FileMode.Open,
                    FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var pathWriter = new FileStream(byPath, FileMode.Open,
                    FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                Assert.True(GetFileInformationByHandle(referenceWriter.SafeFileHandle,
                    out var info));
                var frn = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                using var reader = NtfsFileMetadataReader.TryOpen(root);
                Assert.NotNull(reader);

                //"Watch where an application writes": the writer is still holding the file,
                //so the directory entry - and with it Explorer, a directory walk and the
                //$MFT scan - still shows the state before this write. What the app displays
                //must be the state after it, otherwise the file the user is watching does
                //not move in the grid until its writer exits.
                var written = DateTime.Now;
                referenceWriter.Write(new byte[4096]);
                referenceWriter.Flush();
                Assert.Equal(beforeTheWrite, new DirectoryInfo(directory)
                    .GetFileSystemInfos("reference.log")[0].LastWriteTime,
                    TimeSpan.FromSeconds(1)); //The published entry, still the old one
                Assert.True(reader.TryRead(frn, out var metadata));
                Assert.Equal(written,
                    DateTime.FromFileTime(metadata.LastWriteFileTimeUtc),
                    TimeSpan.FromSeconds(5));
                Assert.Equal((ulong)4096, metadata.Size);

                //Same answer where no file reference is available (a FileSystemWatcher
                //drive, no helper): one file must not have two change times.
                written = DateTime.Now;
                pathWriter.Write(new byte[4096]);
                pathWriter.Flush();
                Assert.Equal(beforeTheWrite, new DirectoryInfo(directory)
                    .GetFileSystemInfos("path.log")[0].LastWriteTime,
                    TimeSpan.FromSeconds(1));
                Assert.True(INode.TryReadMetadata(byPath, out var snapshot));
                Assert.Equal(written, snapshot.LastChangeTime, TimeSpan.FromSeconds(5));
                Assert.Equal((ulong)4096, snapshot.Size);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public uint CreationTimeLow;
            public uint CreationTimeHigh;
            public uint LastAccessTimeLow;
            public uint LastAccessTimeHigh;
            public uint LastWriteTimeLow;
            public uint LastWriteTimeHigh;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION information);

        static long RuntimeObjectSize(Type type)
        {
            _ = RuntimeHelpers.GetUninitializedObject(type);
            const int count = 10_000;
            var instances = new object[count];
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < count; i++)
                instances[i] = RuntimeHelpers.GetUninitializedObject(type);
            var size = (GC.GetAllocatedBytesForCurrentThread() - before) / count;
            GC.KeepAlive(instances);
            return size;
        }
    }
}

#endif
