using System;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using System.IO;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.ComponentModel;
using System.Threading;

namespace search.Models
{
    public static class Extensions
    {
        /// <summary>
        /// Returns true if both collections refer to the same objects
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="a"></param>
        /// <param name="b"></param>
        /// <returns></returns>
        public static bool IsIdentical<T>(this IReadOnlyList<T> a, IReadOnlyList<T> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!object.ReferenceEquals(a[i], b[i])) return false;
            return true;
        }

        /// <summary>
        /// </summary>
        /// <param name="s"></param>
        /// <returns></returns>
        public static string ParentFolder(this string s) => s.AsSpan().TrimEnd("/\\").LastIndexOfAny("/\\") switch { -1 => "", var i => s[0..i] };

        /// <summary>
        /// Return parent folder of  item
        /// The function differs from Path.GetDirectoryName by not switching / => \
        /// </summary>
        /// <param name="s"></param>
        /// <returns></returns>
        public static ReadOnlyMemory<char> ParentFolder(this ReadOnlyMemory<char> s) =>
            s.TrimEnd("/\\").Span.LastIndexOfAny("/\\") switch { -1 => ReadOnlyMemory<char>.Empty, var i => s.Slice(0, i) };

        /// <summary>
        /// Do action for each element
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="e"></param>
        /// <param name="a"></param>
        public static void ForEach<T>(this IEnumerable<T> e, Action<T> a)
        {
            foreach (var x in e) a(x);
        }

        public static void AddNew<T>(this ICollection<T> l, T value, IEqualityComparer<T> c)
        {
            if (l.All(x => !c.Equals(x, value))) l.Add(value);
        }

        [DllImport("Kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool CreateHardLink(
        string lpFileName,
        string lpExistingFileName,
        IntPtr lpSecurityAttributes
        );

        /// <summary>
        /// Create hard link (or junction for directories) for file at dest
        /// </summary>
        /// <param name="file"></param>
        /// <param name="dest"></param>
        /// <param name="overwrite">Replace what stands at dest - only once the link exists</param>
        /// <returns></returns>
        public static List<string> Hardlink(this string file, string dest, bool overwrite = false)
        {
            var errors = new List<string>();
            var replaced = false;
            try
            {
                if (overwrite) replaced = dest.CreateReplacing(file, at => CreateHardLink(file, at));
                else CreateHardLink(file, dest);
            }
            catch (Exception e)
            {
                errors.Add(e.Message);
            }
            EchoCreated(dest, replaced);
            return errors;
        }

        /// <summary>
        /// The hard link (a junction for a directory) of file at path; throws when it was not created
        /// </summary>
        static void CreateHardLink(string file, string path)
        {
            if (!OperatingSystem.IsWindows())
            {
                // Directories cannot be hard linked on Unix - the closest equivalent of a
                // junction is a symbolic link to the absolute target
                if (System.IO.Directory.Exists(file))
                    System.IO.Directory.CreateSymbolicLink(path, Path.GetFullPath(file));
                else if (UnixLink(file, path) != 0)
                    throw new IOException($"Cannot create hard link '{path}': {Marshal.GetLastPInvokeErrorMessage()}");
            }
            else if (System.IO.Directory.Exists(file))
            {
                // Hardlink to directory i.e. NTFS Junction
                var e = Process.Start(new ProcessStartInfo("cmd.exe", $" /C mklink /J \"{path}\" \"{file}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                }).StandardError.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(e)) throw new IOException(e.Trim());
            }
            // Hardlink to file
            else if (!CreateHardLink(path, file, IntPtr.Zero))
            {
                var e = Marshal.GetLastWin32Error();
                if (e == 0 && File.Exists(path)) throw new Exception($"Destination file '{path}' allready exists.");
                throw new System.ComponentModel.Win32Exception(e);
            }
        }

        /// <summary>
        /// Create soft link
        /// </summary>
        /// <param name="file"></param>
        /// <param name="dest"></param>
        /// <param name="overwrite">Replace what stands at dest - only once the link exists</param>
        /// <returns></returns>
        public static List<string> Softlink(this string file, string dest, bool overwrite = false)
        {
            var errors = new List<string>();
            var replaced = false;
            try
            {
                void Create(string at)
                {
                    if (System.IO.Directory.Exists(file))
                        System.IO.Directory.CreateSymbolicLink(at, file);
                    else
                        File.CreateSymbolicLink(at, file);
                }
                if (overwrite) replaced = dest.CreateReplacing(file, Create);
                else Create(dest);
            }
            catch (Exception e)
            {
                errors.Add(e.Message);
            }
            EchoCreated(dest, replaced);
            return errors;
        }

        /// <summary>
        /// Create an item - a link - at dest in place of what stands there. It is created under
        /// a temporary name beside dest first, so a failed creation (a hard link to another
        /// file system, a symbolic link without the privilege) keeps the original destination;
        /// a replaced directory is set aside until the new item has its name. Never replaces
        /// the source itself or a folder containing it (see DeletePathIfExistsKeeping).
        /// </summary>
        /// <param name="create">Creates the item at the path it is given</param>
        /// <returns>Something was replaced</returns>
        internal static bool CreateReplacing(this string dest, string source, Action<string> create)
        {
            if (PathsReferToSameLocation(source, dest) || IsInside(source, dest))
                throw new IOException($"'{dest}' cannot be replaced: it is or contains the source '{source}'.");
            var target = Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!PathExists(target))
            {
                create(dest);
                return false;
            }
            // Beside the destination: one file system for the renames, and a relative link
            // target means the same there
            var staged = Path.Combine(Path.GetDirectoryName(target), $".win-search-link-{Guid.NewGuid():N}");
            create(staged);
            try
            {
                // A file over a file in one rename - the destination is never missing
                if (!System.IO.Directory.Exists(target) && !System.IO.Directory.Exists(staged))
                    File.Move(staged, target, overwrite: true);
                else
                {
                    var aside = target + ".~" + Guid.NewGuid().ToString("N")[..8];
                    MovePath(target, aside);
                    try { MovePath(staged, target); }
                    catch
                    {
                        MovePath(aside, target);
                        throw;
                    }
                    // The replacement succeeded - a leftover that cannot be removed must not report it failed
                    try { aside.DeletePathIfExists(); }
                    catch (Exception e) { $"Could not remove replaced item '{aside}': {e.Message}".Debug(); }
                }
            }
            catch
            {
                try { staged.DeletePathIfExists(); }
                catch (Exception e) { $"Could not remove staged link '{staged}': {e.Message}".Debug(); }
                throw;
            }
            return true;
        }

        /// <summary>A file, a directory or a link - a dangling one included</summary>
        static bool PathExists(string path)
            => File.Exists(path) || System.IO.Directory.Exists(path) || new FileInfo(path).LinkTarget != null;

        /// <summary>Rename a file, a directory or a link itself (never what it points to)</summary>
        static void MovePath(string from, string to)
        {
            if (System.IO.Directory.Exists(from)) System.IO.Directory.Move(from, to);
            else File.Move(from, to);
        }

        /// <summary>
        /// Copy or move file 
        /// Resutns message instead on exception
        /// elevated x unelevated source x dest copiing implemented
        /// return message instead on exception
        /// </summary>
        /// <param name="file"></param>
        /// <param name="dest">Destination file or directory name (if the source is directory)</param>
        /// <param name="overwrite"></param>
        /// <param name="move"></param>
        /// <returns>error message or null if OK</returns>
        public static List<string> UniversalCopyOrMove(
            this string file,
            string dest,
            bool overwrite,
            bool move = false,
            CancellationToken cancellationToken = default)
        {
            using var nativeCancellation = cancellationToken.CanBeCanceled
                ? new NativeCopyCancellation(cancellationToken)
                : null;
            return UniversalCopyOrMove(
                file,
                dest,
                overwrite,
                move,
                cancellationToken,
                nativeCancellation,
                batchEcho: false);
        }

        static List<string> UniversalCopyOrMove(
            string file,
            string dest,
            bool overwrite,
            bool move,
            CancellationToken cancellationToken,
            NativeCopyCancellation nativeCancellation,
            bool batchEcho)
        {
            var errors = new List<string>();
            cancellationToken.ThrowIfCancellationRequested();
            if (!move && PathsReferToSameLocation(file, dest))
            {
                // Create a copy if the same
                dest = Path.Combine(Path.GetDirectoryName(dest), Path.GetFileNameWithoutExtension(dest) + "-Copy" + Path.GetExtension(dest));
            }

            // Precreate the destination directory if it does not exist yet
            try
            {
                var parent = Path.GetDirectoryName(Path.GetFullPath(dest));
                if (!string.IsNullOrEmpty(parent)) System.IO.Directory.CreateDirectory(parent);
            }
            catch (Exception e)
            {
                // TODO:: If the destination directory does not exist on elevated => do it on unelevated
                // CopyToUnelevated... or do it completely on unelevated
                errors.Add(e.Message);
                return errors;
            }

            // Check if the source exists
            FileAttributes a = FileAttributes.Normal;
            try
            {
                a = File.GetAttributes(file);
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException || e is UnauthorizedAccessException)
            {
                // The source is not visible to this unelevated process (ACL-protected shows
                // as access denied) => pull it through the elevated broker
                if (!OperatingSystem.IsWindows())
                {
                    //No elevated helper outside Windows - report what the file system said
                    errors.Add(e.Message);
                    return errors;
                }
                try
                {
                    // Bring the helper up on demand when startup skipped it (service was serving
                    // the index); a no-op once the offer has already been answered this session.
                    if (!Broker.Available) Broker.EnsureStarted(Broker.ElevationWait);
                    if (!Broker.Available)
                        throw new UnauthorizedAccessException($"Access denied to '{file}' - the elevated helper is not running (it was declined).");
                    Broker.CopyFromElevated(file, dest, overwrite, move);
                    EchoTransferred(file, dest, move, batchEcho);
                }
                catch (Exception ex)
                {
                    $"CopyFromElevated threw {ex}".Debug();
                    errors.Add(ex.Message);

                }
                return errors;
            }
            catch (Exception e)
            {
                errors.Add(Naming(e.Message, file));
                return errors;
            }
            var replacing = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // If the source is directory
                if (a.HasFlag(FileAttributes.Directory))
                {
                    if (move)
                    {
                        // Only a real link (junction, symlink) - other reparse points such as
                        // cloud placeholders are ordinary folders to move
                        var isLink = a.HasFlag(FileAttributes.ReparsePoint)
                            && new DirectoryInfo(file).LinkTarget != null;
                        if (!OnSameVolume(file, dest))
                            errors.AddRange(MoveDirectoryAcrossVolumes(
                                file, dest, overwrite, isLink, cancellationToken, nativeCancellation));
                        else
                        {
                            try { MoveDirectory(file, dest, overwrite); }
                            // The volume check can be wrong both ways: one volume under two
                            // roots (D:\ and C:\Mount) is refused by Directory.Move's root check,
                            // and a failed volume query assumed "same" - copy and delete then
                            catch (IOException e) when (e.HResult == ErrorNotSameDevice || !SameRoot(file, dest)
                                || !OperatingSystem.IsWindows() && !OnSameVolume(file, dest))
                            {
                                errors.AddRange(MoveDirectoryAcrossVolumes(
                                    file, dest, overwrite, isLink, cancellationToken, nativeCancellation));
                            }
                        }
                    }
                    else if (a.HasFlag(FileAttributes.ReparsePoint))
                        errors.AddRange(CopyDirectoryLink(
                            new DirectoryInfo(file), dest, overwrite));
                    else errors.AddRange(new DirectoryInfo(file).CopyFolder(
                        new DirectoryInfo(dest),
                        overwrite,
                        cancellationToken,
                        nativeCancellation));
                }
                else
                {
                    replacing = overwrite && File.Exists(dest);
                    if (move) File.Move(file, dest, overwrite);
                    else if (a.HasFlag(FileAttributes.ReparsePoint)
                        && new FileInfo(file).LinkTarget is { } linkTarget)
                        CopyFileLink(linkTarget, dest, overwrite);
                    else
                        CopyFileCancellable(file, dest, overwrite, nativeCancellation);
                }
                EchoTransferred(file, dest, move, batchEcho, replacing);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException) when (move && OperatingSystem.IsWindows() && Broker.EnsureStarted(Broker.ElevationWait))
            {
                // The source was readable (otherwise the GET_FILE path above would have taken
                // over) but the rename itself is denied - typically anything under Program
                // Files or Windows. Retrying elevated is the only way that succeeds, and a
                // real move keeps the file reference number the live index tracks.
                try
                {
                    Broker.MoveElevated(file, dest, overwrite);
                    EchoTransferred(file, dest, move, batchEcho);
                }
                catch (Exception e)
                {
                    $"elevated move failed {e}".Debug();
                    errors.Add(Naming(e.Message, file, dest));
                }
            }
            catch (Exception e)
            {
                $"Copy failed {e}".Debug();
                errors.Add(Naming(e.Message, file, dest));
            }
            return errors;
        }

        /// <summary>
        /// The error with the file it is about: a sharing violation says only "The process
        /// cannot access the file because it is being used by another process", not which one
        /// </summary>
        internal static string Naming(string error, string file)
            => error.Contains(file, StringComparison.OrdinalIgnoreCase) ? error : $"{file}: {error}";

        /// <summary>
        /// The error of a transfer with both its ends unless it names one: a sharing violation
        /// can be the destination as well - a workbook open in Excel that a move was to
        /// replace read as if the moved file were the one in use
        /// </summary>
        internal static string Naming(string error, string file, string dest)
            => error.Contains(file, StringComparison.OrdinalIgnoreCase) || error.Contains(dest, StringComparison.OrdinalIgnoreCase)
                ? error
                : $"{file} → {dest}: {error}";

        static List<string> CopyDirectoryLink(
            DirectoryInfo source,
            string destination,
            bool overwrite)
        {
            var errors = new List<string>();
            try
            {
                var rawTarget = source.LinkTarget;
                if (string.IsNullOrEmpty(rawTarget))
                    throw new IOException($"Cannot read the target of directory link '{source.FullName}'.");
                void Create(string at)
                {
                    try
                    {
                        System.IO.Directory.CreateSymbolicLink(at, rawTarget);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Creating a symbolic link may require Developer Mode or elevation.
                        // A junction needs neither, and preserves directory-link behavior.
                        var resolved = source.ResolveLinkTarget(returnFinalTarget: false)
                            ?? throw new IOException(
                                $"Cannot resolve the target of directory link '{source.FullName}'.");
                        CreateHardLink(resolved.FullName, at);
                    }
                }
                if (overwrite) destination.CreateReplacing(source.FullName, Create);
                else Create(destination);
            }
            catch (Exception e)
            {
                errors.Add(e.Message);
            }
            return errors;
        }

        static void CopyFileLink(string linkTarget, string destination, bool overwrite)
        {
            // CreateSymbolicLink supports unelevated Developer Mode, unlike CopyFileEx's
            // COPY_FILE_COPY_SYMLINK. Stage beside the destination so relative targets
            // stay relative and a creation failure cannot destroy an existing file.
            var staged = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination)),
                $".win-search-link-{Guid.NewGuid():N}");
            File.CreateSymbolicLink(staged, linkTarget);
            try { File.Move(staged, destination, overwrite); }
            finally { File.Delete(staged); }
        }

        static void CopyFileCancellable(
            string source,
            string destination,
            bool overwrite,
            NativeCopyCancellation cancellation)
        {
            var destinationInfo = new FileInfo(destination);
            var destinationAttributes = destinationInfo.Attributes;
            if (destinationAttributes != (FileAttributes)(-1)
                && destinationAttributes.HasFlag(FileAttributes.ReparsePoint)
                && destinationInfo.LinkTarget != null)
            {
                if (!overwrite) throw new IOException($"Destination '{destination}' already exists.");
                // CopyFileEx follows a destination symlink when the source is a regular
                // file, even with COPY_FILE_COPY_SYMLINK. Replace the entry by rename.
                var staged = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination)),
                    $".win-search-copy-{Guid.NewGuid():N}");
                try
                {
                    CopyFileCancellable(source, staged, false, cancellation);
                    cancellation?.Token.ThrowIfCancellationRequested();
                    File.Move(staged, destination, true);
                }
                finally { File.Delete(staged); }
                return;
            }
            if (!OperatingSystem.IsWindows())
            {
                CopyFileChunked(source, destination, overwrite, cancellation?.Token ?? CancellationToken.None);
                return;
            }
            var flags = overwrite ? CopyFileFlags.None : CopyFileFlags.FailIfExists;
            if (CopyFileEx(
                source,
                destination,
                IntPtr.Zero,
                IntPtr.Zero,
                cancellation?.Pointer ?? IntPtr.Zero,
                flags))
                return;

            var error = Marshal.GetLastWin32Error();
            if (cancellation?.Token.IsCancellationRequested == true || error == ErrorRequestAborted)
                throw new OperationCanceledException(cancellation?.Token ?? CancellationToken.None);
            throw new IOException(
                $"Cannot copy '{source}' to '{destination}': {new Win32Exception(error).Message}",
                new Win32Exception(error));
        }

        /// <summary>
        /// Cancellable copy outside Windows (File.Copy cannot be interrupted). Written to a
        /// staged name beside the destination and renamed over it at the end, so a cancelled
        /// or failed copy never leaves a truncated file under the real name. Keeps the
        /// modification time and the Unix permission bits like cp -p would.
        /// </summary>
        static void CopyFileChunked(string source, string destination, bool overwrite,
            CancellationToken cancellationToken)
        {
            if (!overwrite && (File.Exists(destination) || System.IO.Directory.Exists(destination)))
                throw new IOException($"Destination '{destination}' already exists.");
            var staged = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination)),
                $".fsm-copy-{Guid.NewGuid():N}");
            try
            {
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    1 << 20, FileOptions.SequentialScan))
                using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                {
                    if (input.CanSeek) output.SetLength(input.Length);
                    var buffer = new byte[1 << 20];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, read);
                    }
                    output.SetLength(output.Position);
                }
                try
                {
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staged, File.GetUnixFileMode(source));
                    File.SetLastWriteTimeUtc(staged, File.GetLastWriteTimeUtc(source));
                }
                catch { } //Metadata is best effort - the content is what was asked for
                File.Move(staged, destination, overwrite);
            }
            finally
            {
                try { if (File.Exists(staged)) File.Delete(staged); } catch { }
            }
        }

        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
        static extern int UnixLink(string oldPath, string newPath);

        sealed class NativeCopyCancellation : IDisposable
        {
            readonly CancellationTokenRegistration registration;

            public NativeCopyCancellation(CancellationToken token)
            {
                Token = token;
                Pointer = Marshal.AllocHGlobal(sizeof(int));
                Marshal.WriteInt32(Pointer, 0);
                registration = token.Register(
                    static state => Marshal.WriteInt32((IntPtr)state, 1),
                    Pointer);
            }

            public CancellationToken Token { get; }
            public IntPtr Pointer { get; }

            public void Dispose()
            {
                registration.Dispose();
                Marshal.FreeHGlobal(Pointer);
            }
        }

        const int ErrorRequestAborted = 1235;

        [Flags]
        enum CopyFileFlags : uint
        {
            None = 0,
            FailIfExists = 0x00000001
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CopyFileEx(
            string existingFileName,
            string newFileName,
            IntPtr progressRoutine,
            IntPtr data,
            IntPtr cancel,
            CopyFileFlags copyFlags);

        /// <summary>
        /// Report the app's own successful delete to the index so the row leaves the grid
        /// instantly - the watcher/journal event confirming it later is idempotent. Guarded
        /// by a stat: a delete the user canceled in an error dialog must not echo.
        /// </summary>
        public static void EchoDeleted(INode n)
        {
            if (n is ZipNode) return; //Archive entries are not file-system items
            var path = n.FullName;
            if (!File.Exists(path) && !System.IO.Directory.Exists(path))
            {
                //On a fully mapped NTFS volume, USN supplies an ordered delete for every
                //descendant. Mark this app echo as exact: the just-finished top-level
                //folder disappears from the grid immediately, while its already queued
                //journal records remove children without a full-index RemoveTrees pass.
                //If the journal is unavailable (or its baseline is not ready), retain the
                //conservative FileSystemWatcher behavior for correctness.
                var descendantsReported = n.IsDirectory
                    && FSChangeProcessor.ReportsCompleteDirectoryDeletes(path);
                _ = FSChangeProcessor.Echo(new FsEvent(WatcherChangeTypes.Deleted, path,
                    descendantDeletesReported: descendantsReported));
            }
        }

        /// <summary>
        /// Report the app's own successful copy/move (rename included) to the index - see
        /// <see cref="EchoDeleted"/>. A move echoes as a rename, so a moved directory's
        /// descendants are re-indexed under the new path at once.
        /// </summary>
        internal static void EchoTransferred(
            string source,
            string dest,
            bool move,
            bool batched = false,
            bool replaced = false)
        {
            foreach (var change in TransferredEvents(source, dest, move, replaced))
                _ = batched
                    ? FSChangeProcessor.PostBatched(change)
                    : FSChangeProcessor.Echo(change);
        }

        /// <summary>
        /// What a finished transfer reports: a move renames, a copy creates. A copy over an
        /// existing file (replaced) also reports it changed - a create of an indexed path keeps
        /// the indexed node with its old size and time, and Linux has no watcher to tell.
        /// </summary>
        internal static FsEvent[] TransferredEvents(string source, string dest, bool move, bool replaced)
        {
            if (move)
                return File.Exists(source) || System.IO.Directory.Exists(source)
                    ? Array.Empty<FsEvent>()
                    : new[] { new FsEvent(WatcherChangeTypes.Renamed, dest, source) };
            if (File.Exists(dest)) return replaced
                ? new[] { new FsEvent(WatcherChangeTypes.Created, dest), new FsEvent(WatcherChangeTypes.Changed, dest) }
                : new[] { new FsEvent(WatcherChangeTypes.Created, dest) };
            return System.IO.Directory.Exists(dest)
                ? new[] { new FsEvent(WatcherChangeTypes.Created, dest) }
                : Array.Empty<FsEvent>();
        }

        /// <summary>
        /// Report an item the app itself just created - a new folder, a link, an extracted
        /// archive - see <see cref="EchoDeleted"/>. Linux watches nothing, so without it the
        /// item stays unindexed until the next scan.
        /// </summary>
        /// <param name="replaced">
        /// An item stood at the path and was deleted to make room (overwrite) - reported
        /// deleted first, since a create of an indexed path keeps the indexed node
        /// </param>
        internal static void EchoCreated(string path, bool replaced = false)
        {
            if (replaced) _ = FSChangeProcessor.Echo(new FsEvent(WatcherChangeTypes.Deleted, path));
            if (!File.Exists(path) && !System.IO.Directory.Exists(path)) return; //Not created
            _ = FSChangeProcessor.Echo(new FsEvent(WatcherChangeTypes.Created, path));
        }

        /// <summary>
        /// Report everything the app just created below a directory (an extracted archive)
        /// through the batched lane - see <see cref="EchoCreated"/>
        /// </summary>
        internal static void EchoContent(string directory)
        {
            foreach (var entry in CreatedContent(directory))
                _ = FSChangeProcessor.PostBatched(new FsEvent(WatcherChangeTypes.Created, entry));
        }

        /// <summary>
        /// Everything below the directory, parents before their children - a child indexed
        /// first would add its size to no folder. Walked like a drive: neither into links
        /// (the recursive managed enumeration follows them, into cycles) nor into another
        /// mounted file system.
        /// </summary>
        internal static string[] CreatedContent(string directory)
        {
            if (!System.IO.Directory.Exists(directory)) return Array.Empty<string>();
            var root = new DirectoryInfo(directory);
            var content = DirectoryWalker.Walk(root, TimeSpan.FromSeconds(15), CancellationToken.None,
                    LinuxDirectoryReader.IsSupported)
                .Select(n => n.FullName)
                .Where(path => !string.Equals(PathText.TrimEndSeparators(path),
                    PathText.TrimEndSeparators(root.FullName), PathText.Comparison))
                .ToArray();
            //A parent is a prefix of its children, so it sorts before them
            Array.Sort(content, StringComparer.Ordinal);
            return content;
        }

        /// <summary>
        /// Report the app's own metadata change (a set timestamp) - the row shows the new
        /// value at once instead of after the next scan on Linux
        /// </summary>
        internal static void EchoChanged(string path)
            => _ = FSChangeProcessor.Echo(new FsEvent(WatcherChangeTypes.Changed, path));

        const int ErrorNotSameDevice = unchecked((int)0x80070011); // ERROR_NOT_SAME_DEVICE

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumePathName(string lpszFileName, StringBuilder lpszVolumePathName, int cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumeNameForVolumeMountPoint(string lpszVolumeMountPoint, StringBuilder lpszVolumeName, int cchBufferLength);

        /// <summary>
        /// True when both paths lie on the same volume. Comparing path roots is not enough: a
        /// volume mounted in a folder (C:\Mount) shares the C:\ root with the volume it is
        /// mounted on. The volume GUID also matches one volume reached through two mount points.
        /// </summary>
        internal static bool OnSameVolume(string first, string second)
        {
            try
            {
                return string.Equals(VolumeOf(first), VolumeOf(second), PathText.Comparison);
            }
            catch { return true; } // Directory.Move then reports ERROR_NOT_SAME_DEVICE if it is not
        }

        static bool SameRoot(string first, string second) => string.Equals(
            Path.GetPathRoot(Path.GetFullPath(first)),
            Path.GetPathRoot(Path.GetFullPath(second)),
            StringComparison.OrdinalIgnoreCase);

        static string VolumeOf(string path)
        {
            // The destination does not exist yet - its nearest existing ancestor has the volume
            var existing = Path.GetFullPath(path);
            while (!System.IO.Directory.Exists(existing) && !File.Exists(existing)
                && Path.GetDirectoryName(existing) is { } parent)
                existing = parent;
            if (!OperatingSystem.IsWindows()) return FsRoots.MountPointOf(existing);
            var mountPoint = new StringBuilder(1024);
            if (!GetVolumePathName(existing, mountPoint, mountPoint.Capacity))
                return Path.GetPathRoot(existing);
            var volume = new StringBuilder(64);
            return GetVolumeNameForVolumeMountPoint(mountPoint.ToString(), volume, volume.Capacity)
                ? volume.ToString()
                : mountPoint.ToString(); // Network shares and subst drives have no volume GUID
        }

        /// <summary>
        /// Directory.Move cannot cross volumes, so copy and delete - with the semantics of a
        /// move: an existing destination is replaced (overwrite) or refused, never merged, and a
        /// directory link stays a link instead of becoming a copy of its target. The copy is
        /// built beside the destination and swapped in by a same-volume move, so a failed or
        /// cancelled copy leaves the destination untouched; the source goes only after that.
        /// </summary>
        static List<string> MoveDirectoryAcrossVolumes(
            string source,
            string dest,
            bool overwrite,
            bool isLink,
            CancellationToken cancellationToken,
            NativeCopyCancellation nativeCancellation)
        {
            if (!overwrite && (System.IO.Directory.Exists(dest) || File.Exists(dest)))
                throw new IOException($"Cannot move '{source}': '{dest}' already exists.");
            var staged = dest.TrimEnd(Path.DirectorySeparatorChar) + ".~" + Guid.NewGuid().ToString("N")[..8];
            List<string> errors;
            try
            {
                errors = isLink
                    ? CopyDirectoryLink(new DirectoryInfo(source), staged, overwrite: false)
                    : new DirectoryInfo(source).CopyFolder(
                        new DirectoryInfo(staged), false, cancellationToken, nativeCancellation);
            }
            catch
            {
                DeleteDirectoryOrLink(staged, isLink);
                throw;
            }
            if (errors.Count > 0)
            {
                // The source is still complete - drop the partial copy
                DeleteDirectoryOrLink(staged, isLink);
                return errors;
            }
            MoveDirectory(staged, dest, overwrite);
            // A link is removed as the link itself - never recursively through its target
            if (isLink) System.IO.Directory.Delete(source);
            else System.IO.Directory.Delete(source, true);
            return errors;
        }

        /// <summary>The cross-volume move on its own - it works within one volume too (tests)</summary>
        internal static List<string> MoveDirectoryAcrossVolumes(string source, string dest, bool overwrite)
            => MoveDirectoryAcrossVolumes(source, dest, overwrite,
                new DirectoryInfo(source).LinkTarget != null, CancellationToken.None, null);

        static void DeleteDirectoryOrLink(string path, bool isLink)
        {
            try
            {
                if (!System.IO.Directory.Exists(path)) return;
                if (isLink) System.IO.Directory.Delete(path);
                else System.IO.Directory.Delete(path, true);
            }
            catch (Exception e) { $"Could not remove staged copy '{path}': {e.Message}".Debug(); }
        }

        /// <summary>
        /// Directory.Move has no overwrite overload. The replaced directory is only set aside
        /// until the move succeeds, so a failed move (locked file, access denied) keeps it.
        /// </summary>
        internal static void MoveDirectory(string source, string dest, bool overwrite)
        {
            if (!overwrite || PathsReferToSameLocation(source, dest))
            {
                System.IO.Directory.Move(source, dest);
                return;
            }
            if (File.Exists(dest)) File.Delete(dest);
            if (!System.IO.Directory.Exists(dest))
            {
                System.IO.Directory.Move(source, dest);
                return;
            }
            var aside = dest.TrimEnd(Path.DirectorySeparatorChar) + ".~" + Guid.NewGuid().ToString("N")[..8];
            System.IO.Directory.Move(dest, aside);
            try { System.IO.Directory.Move(source, dest); }
            catch
            {
                System.IO.Directory.Move(aside, dest);
                throw;
            }
            // The move itself succeeded - a leftover that cannot be removed must not report it failed
            try { System.IO.Directory.Delete(aside, true); }
            catch (Exception e) { $"Could not remove replaced directory '{aside}': {e.Message}".Debug(); }
        }

        /// <summary>
        /// Delete an existing destination that is about to be replaced - unless it is the source
        /// itself or a folder containing it (a link pasted next to its own target, a nested folder
        /// flattened into its parent). Deleting it would destroy the very data being transferred.
        /// </summary>
        /// <returns>Something was deleted</returns>
        internal static bool DeletePathIfExistsKeeping(this string dest, string source)
        {
            if (PathsReferToSameLocation(source, dest) || IsInside(source, dest))
                throw new IOException($"'{dest}' cannot be replaced: it is or contains the source '{source}'.");
            return dest.DeletePathIfExists();
        }

        static bool IsInside(string path, string folder)
        {
            try
            {
                var parent = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return Path.GetFullPath(path).StartsWith(parent + Path.DirectorySeparatorChar, PathText.Comparison);
            }
            catch { return false; }
        }

        /// <summary>
        /// Windows paths are case-insensitive. Comparing the input strings directly makes a
        /// case-only spelling of the same path reach File.Copy/File.Move, which then reports
        /// that source and destination are the same file.
        /// </summary>
        internal static bool PathsReferToSameLocation(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
            try
            {
                static string Normalize(string path) => Path.GetFullPath(path)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(Normalize(first), Normalize(second), PathText.Comparison);
            }
            catch
            {
                return string.Equals(first, second, PathText.Comparison);
            }
        }

        /// <summary>
        /// Copy all from source directory into destination firectory
        /// return message instead on exception
        /// </summary>
        /// <param name="source"></param>
        /// <param name="target"></param>
        /// <param name="overwrite"></param>
        /// <returns>error messages or null</returns>
        static List<string> CopyFolder(
            this DirectoryInfo source,
            DirectoryInfo target,
            bool overwrite,
            CancellationToken cancellationToken,
            NativeCopyCancellation nativeCancellation)
        {
            var errors = new List<string>();
            cancellationToken.ThrowIfCancellationRequested();
            if (!target.Exists)
                target.Create();
            //Each folder is reported before its content (the files report themselves through
            //UniversalCopyOrMove) - Linux has no watcher to notice the folders, and a file
            //indexed before its folder adds its size to no folder
            EchoTransferred(source.FullName, target.FullName, move: false, batched: true);
            foreach (DirectoryInfo dir in source.GetDirectories())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    var link = Path.Combine(target.FullName, dir.Name);
                    errors.AddRange(CopyDirectoryLink(dir, link, overwrite));
                    EchoTransferred(dir.FullName, link, move: false, batched: true);
                }
                else
                    errors.AddRange(CopyFolder(
                        dir,
                        target.CreateSubdirectory(dir.Name),
                        overwrite,
                        cancellationToken,
                        nativeCancellation));
            }

            foreach (FileInfo file in source.GetFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                errors.AddRange(UniversalCopyOrMove(
                    file.FullName,
                    Path.Combine(target.FullName, file.Name),
                    overwrite,
                    move: false,
                    cancellationToken: cancellationToken,
                    nativeCancellation: nativeCancellation,
                    batchEcho: true));
            }

            return errors;
        }

        /// <summary>
        /// If the path is file return parent folder instead
        /// </summary>
        /// <param name="path"></param>
        /// <returns></returns>
        public static string Directory(this string path) => File.Exists(path) ? Path.GetDirectoryName(path) : path;

    }

    /// <summary>
    /// To be obsolete in .NET Core 3.0 => https://github.com/dotnet/corefx/issues/31526 and https://github.com/dotnet/corefx/issues/31942
    /// </summary>
    class MemoryCharComparer : EqualityComparer<ReadOnlyMemory<char>>
    {
        StringComparison sc;
        MemoryCharComparer(StringComparison comparsion) => sc = comparsion;

        public static MemoryCharComparer CaseSensitive { get; } = new MemoryCharComparer(StringComparison.Ordinal);
        public static MemoryCharComparer IgnoreCase { get; } = new MemoryCharComparer(StringComparison.OrdinalIgnoreCase);

        public override bool Equals(ReadOnlyMemory<char> a, ReadOnlyMemory<char> b) => a.Span.Equals(b.Span, sc);

        public override int GetHashCode(ReadOnlyMemory<char> m) => string.GetHashCode(m.Span, sc);
    }
}
