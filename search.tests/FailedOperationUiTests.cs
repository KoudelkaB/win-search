using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Xunit;

namespace search.Tests
{
    /// <summary>
    /// A paste or a drop the file system refuses: a dialog says what failed, and the files are
    /// where and as they were - nothing half-copied in the target, nothing lost from the source.
    /// A move denied on Windows offers the elevated helper first: the scene records that
    /// start instead of a UAC prompt, and the move then fails as declined.
    /// </summary>
    public class FailedOperationUiTests
    {
        [AvaloniaTheory]
        [InlineData(Key.C, FileTransferAction.Copy)]
        [InlineData(Key.X, FileTransferAction.Move)]
        public async Task APasteIntoAFolderThatTakesNoFilesReportsItAndKeepsTheSource(Key key, FileTransferAction action)
        {
            using var scene = await UiScene.Open();
            using var _ = Unwritable(scene.Folder);
            scene.ClickRow(scene.FileNode);
            scene.Ctrl(key);
            await scene.Until(() => FileClipboard.LastSetFiles.Count == 1);

            scene.ClickRow(scene.FolderNode);
            scene.Ctrl(Key.V);
            await scene.Confirm(action);

            await AssertReported(scene, "a.txt");
            Assert.Equal("content", File.ReadAllText(scene.File));
            Assert.False(File.Exists(Path.Combine(scene.Folder, "a.txt")));
        }

        /// <summary>Windows: a file another program holds open without sharing cannot be moved</summary>
        [AvaloniaFact]
        public async Task MovingAFileHeldOpenByAnotherProgramReportsItAndKeepsTheFile()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux locks are advisory: an open file moves");
            using var scene = await UiScene.Open();
            scene.ClickRow(scene.FileNode);
            scene.Ctrl(Key.X);
            await scene.Until(() => FileClipboard.LastSetFiles.Count == 1);

            using (new FileStream(scene.File, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                scene.ClickRow(scene.FolderNode);
                scene.Ctrl(Key.V);
                await scene.Confirm(FileTransferAction.Move);
                await AssertReported(scene, "a.txt");
            }

            Assert.Equal("content", File.ReadAllText(scene.File));
            Assert.False(File.Exists(Path.Combine(scene.Folder, "a.txt")));
        }

        /// <summary>
        /// Windows: a drop confirmed with Overwrite onto a file another program keeps open - a
        /// workbook in Excel - cannot replace it. The old file stays, and a dialog says so: the
        /// status line alone went unnoticed and the file looked replaced.
        /// </summary>
        [AvaloniaTheory]
        [InlineData(FileTransferAction.Move, RawInputModifiers.None)]
        [InlineData(FileTransferAction.Copy, RawInputModifiers.Control)]
        public async Task OverwritingAFileOpenInAnotherProgramIsReportedInADialog(FileTransferAction action,
            RawInputModifiers held)
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux locks are advisory: an open file is replaced");
            using var scene = await UiScene.Open();
            var existing = Path.Combine(scene.Folder, "a.txt");
            File.WriteAllText(existing, "old");

            using (HeldOpen(existing))
            {
                scene.DropAt(scene.Center(scene.CellBorder(scene.FolderNode, "Name")), await scene.Files(scene.File), held);
                await scene.Confirm(action);
                scene.Click(await scene.Dialog<FileCollisionDialog>(), "Overwrite");
                await AssertReported(scene, existing);
            }

            Assert.Equal("old", File.ReadAllText(existing));
            Assert.Equal("content", File.ReadAllText(scene.File));
        }

        /// <summary>Every file a transfer could not replace is in one dialog, after the transfer</summary>
        [AvaloniaFact]
        public async Task SeveralFailuresAreReportedInOneDialog()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux locks are advisory: an open file is replaced");
            using var scene = await UiScene.Open();
            var first = Path.Combine(scene.Folder, "a.txt");
            var second = Path.Combine(scene.Folder, "b.txt");
            File.WriteAllText(first, "old");
            File.WriteAllText(second, "old");

            using (HeldOpen(first))
            using (HeldOpen(second))
            {
                scene.DropAt(scene.Center(scene.CellBorder(scene.FolderNode, "Name")),
                    await scene.Files(scene.File, scene.Other));
                await scene.Confirm(FileTransferAction.Move);
                var question = await scene.Dialog<FileCollisionDialog>();
                scene.Click(question, "ApplyToAll");
                scene.Click(question, "Overwrite");
                //Reported checks that no second dialog follows
                var report = await AssertReported(scene, first, second);
                Assert.Contains("(2)", report);
            }

            Assert.Equal("old", File.ReadAllText(first));
            Assert.Equal("old", File.ReadAllText(second));
        }

        [Fact]
        public void TheDialogListsTheFirstErrorsAndCountsThemAll()
        {
            var errors = Enumerable.Range(1, MainWindow.ReportedErrors + 2).Select(i => $"file{i}: locked").ToArray();

            var report = MainWindow.ErrorReport(errors);

            Assert.Contains($"({errors.Length})", report);
            Assert.Contains($"file{MainWindow.ReportedErrors}: locked", report);
            Assert.DoesNotContain($"file{MainWindow.ReportedErrors + 1}", report);
            Assert.EndsWith("…", report);
        }

        /// <summary>
        /// One error dialog names the files; once it is closed nothing else is open and the
        /// status keeps the errors too
        /// </summary>
        /// <returns>The text of the dialog</returns>
        static async Task<string> AssertReported(UiScene scene, params string[] names)
        {
            var dialog = await scene.Dialog<MessageDialog>();
            var report = UiScene.Message(dialog);
            foreach (var name in names) Assert.Contains(name, report);
            scene.Click(dialog, "OK");
            await scene.Idle();
            //"Copy: Completed with errors (1): …" - the operation, then the errors
            var template = L.Text("CompletedWithErrors");
            var lead = template[..template.IndexOf('{')];
            Assert.True(scene.Status.Contains(lead, StringComparison.Ordinal) && names.All(scene.Status.Contains),
                $"Status: {scene.Status}");
            return report;
        }

        /// <summary>Open the way Excel keeps a workbook: others may read it, but not write, rename or delete it</summary>
        static FileStream HeldOpen(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        /// <summary>
        /// The folder takes no new entries until disposed: a deny rule for this user on Windows,
        /// no write permission on Linux (skipped as root, which writes anyway)
        /// </summary>
        static IDisposable Unwritable(string folder)
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new DirectoryInfo(folder);
                var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
                    FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.WriteData | FileSystemRights.AppendData,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
                var security = info.GetAccessControl();
                security.AddAccessRule(rule);
                info.SetAccessControl(security);
                return new Undo(() =>
                {
                    var current = info.GetAccessControl();
                    current.RemoveAccessRuleSpecific(rule);
                    info.SetAccessControl(current);
                });
            }
            Assert.SkipWhen(Environment.UserName == "root", "root writes into any folder");
            var mode = File.GetUnixFileMode(folder);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return new Undo(() => File.SetUnixFileMode(folder, mode));
        }

        sealed class Undo(Action undo) : IDisposable
        {
            public void Dispose() => undo();
        }
    }
}
