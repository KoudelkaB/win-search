# File Search Manager

[Product website](https://koudelkab.github.io/win-search/) · [Latest release](https://github.com/KoudelkaB/win-search/releases/latest) · [Help](docs/HELP.md)

File Search Manager is a fast Windows desktop search and file-management application. It indexes local drives, filters millions of file-system entries as you type, searches file contents, and performs common file operations directly from the result list.

The WPF desktop app can read the NTFS Master File Table through an optional Windows service or an elevated helper. When neither is available, it falls back to a normal directory walk.

## Features

- Fast NTFS indexing with live file-system updates and safe fallback scanning.
- Filtering by name, immediate parent folder, full path, or exact directory.
- UTF-8, UTF-16, case-insensitive, and hexadecimal content search.
- Sortable Name, Size, Count, Changed, Folder, and content-result columns. Count is
  `1` for a file and the number of all descendant files and folders for a directory.
- Extended mouse selection plus keyboard-driven selection commands.
- Drag files and directories to other applications from the Name or Folder column.
- Drop files onto selected directories to copy, move, create symbolic links, or create hard links.
- Drop files onto executables and scripts to pass them as arguments.
- Pin named filters for one-click switching between reusable result sets.
- Keep folders, archives, and executables in a persistent target basket and apply one source selection to several targets.
- Export and import pinned filters and the complete target basket as one JSON settings file.
- Standard `Ctrl+C`, `Ctrl+X`, and `Ctrl+V` shell-compatible clipboard operations.
- Collision handling with overwrite, skip, rename, and apply-to-all choices.
- Transfer progress and cancellation, plus restore-friendly best-effort deletion through the Recycle Bin.
- Dynamic **Open with** menu for installed compatible applications, including JetBrains IDEs, Visual Studio, VS Code, Notepad++, PSPad, browsers, PDF/image/media viewers, diff/merge tools, 7-Zip, WinRAR, PeaZip, and Bandizip. Keyboard hints hide missing applications and empty categories.
- ZIP and 7z creation, archive extraction, and browsing of supported archive contents.
- Persistent filter/search history and window layout under `%LOCALAPPDATA%\win-search`.

## Install

The preferred installation method is Windows Package Manager:

```powershell
winget install --id BohdanKoudelka.FileSearchManager --exact
```

Alternatively, download the latest installer from [GitHub Releases](https://github.com/KoudelkaB/win-search/releases).

The installer is named `FileSearchManager-Setup-<version>.exe`. It installs `File Search Manager.exe` under `Program Files`, creates Start Menu shortcuts, and installs the read-only `WinSearchService` for prompt-free NTFS indexing. The service is selected by default and can be unchecked during setup; without it the app asks for administrator rights at every start, or falls back to a slower folder walk.

The **Modify** button in Windows Apps & features launches the cached installer and offers **Modify settings**: it keeps the installed files and only re-applies the options, so the service can be added or removed afterwards without reinstalling. Running the installer of the version that is already installed offers the same choice. Any other version is an upgrade, whose task page changes the service just as well.

### Linux

Every release also carries Linux packages, the counterpart of the Windows installer:

- `FileSearchManager-<version>-x86_64.rpm` for Fedora, RHEL and openSUSE, `FileSearchManager-<version>-amd64.deb` for Debian, Ubuntu and Mint. Open the downloaded file in the software center, or run `sudo dnf install ./FileSearchManager-<version>-x86_64.rpm` or `sudo apt install ./FileSearchManager-<version>-amd64.deb`. It installs the app (`file-search-manager`, with a menu entry) and turns the optional file system service on: live changes on every disk, and every file for administrators. **⚙ Settings** turns the service off and on again; installing a newer package updates both. Remove it like any other package.
- `FileSearchManager-<version>-linux-x64.tar.gz` - a portable build for other distributions: unpack it anywhere and run `file-search-manager/FileSearchManager`. **⚙ Settings** installs the service from it (a root-owned copy of the app in `/opt/file-search-manager`), updates and removes it; `sudo ./install-service.sh` in that folder does the same.

## Quick Start

1. Start **File Search Manager**.
2. With the service installed there is no prompt at startup. Without it, approve the optional elevation prompt for immediate MFT access, or decline it for the folder-walk fallback. Either way the elevated helper is offered on the first action that needs administrator rights (the `A` key, admin-only files); the 🛡 toggle next to 🌐 asks for it at launch instead.
3. Type in **Filter** to narrow the result list.
4. Type in **Search** and press `Enter` to search contents within the filtered files.
5. Select results with the mouse or keyboard.
6. Use the right-click menu, drag-and-drop, standard clipboard shortcuts, or commands shown in the **Hints** panel.

Press `F1` anywhere to open the complete keyboard help. Press `F12` to refresh the NTFS index; both shortcuts are always shown in **Hints**, including while the result grid has focus.

Open the built-in offline **Calculator** with `Alt+K` or the **Calculator** button on the bottom bar. Its window fits the current mode automatically. It supports exact fractions, scientific functions and programmer operations, with history and memory (requires the Microsoft Edge WebView2 Runtime).

Select one or two files and press `H` for **Hex Editor & Comparer**. The first file is editable, the second is read-only. You can also launch `HexEditor` directly with zero, one or two file paths. Closing File Search Manager closes the Calculator. Hex Editor and Log Explorer run independently.

The [native editor](hexeditor/) uses Avalonia and .NET 11. Run it from source with `dotnet run --project hexeditor -- file.bin other.bin` or publish it separately with `dotnet publish hexeditor -c Release -r linux-x64 --self-contained` (use `win-x64` for Windows). It uses the same runtime and Avalonia files as File Search Manager when packaged together.

Use **Ctrl+G** for an offset, **Ctrl+F** to search and **F3** to cycle through hits. **F7** jumps between changed regions. The first edit opens a comparison with the original if no other file is open. **Ctrl+S** saves to a path you choose. Press **F1** for controls and shortcuts.

The comparer uses matching blocks to realign large files after insertions and deletions. Dots mark gaps. The status bar indicates when the editor compares difficult ranges by position. Alignment resumes at the next matching block.

Deletion first attempts each selected folder as one fast operation. If a locked or inaccessible item prevents that, File Search Manager continues with the largest removable subtrees and leaves only the blocked items and their required parent folders. Recycle Bin items retain their attributes and original locations; use **Restore** to put a partially recycled tree back. `Shift+Delete` uses the same best-effort behavior permanently and clears the `ReadOnly` attribute when necessary.

The user interface follows the Windows display language and can be switched with the language picker. English is used as a fallback; Czech, German, French, Spanish, Italian, Polish, Brazilian Portuguese, Japanese, Korean, and Simplified Chinese are also included.

See [docs/HELP.md](docs/HELP.md) for filter syntax and detailed controls.

## Build

Prerequisites:

- Windows
- .NET 11 SDK
- Inno Setup 6 for installer builds

Build:

```powershell
dotnet build search/search.sln
```

Publish the self-contained applications and build the installer in one clean step:

```powershell
.\tools\Build-Installer.ps1
```

The script clears stale generated publish inputs, rebuilds the app and service, verifies that
their versions match, and then invokes Inno Setup. The main publish output is
`File Search Manager.exe`; the installer is written under `installer/Output`.

Release versions come from `v*` git tags. The release workflow publishes the Windows installer, the Linux .rpm, .deb and tar.gz, and their SHA-256 checksums. Started by hand (**Run workflow**), it builds the same packages for any branch without a release.

On Linux, `dotnet build search/search.csproj -c Release` builds the app; `sudo installer/linux/install-service.sh` installs the file system service from that build.

## winget Publishing

The winget package identifier is:

```text
BohdanKoudelka.FileSearchManager
```

Generate manifests with:

```powershell
.\tools\New-WingetManifest.ps1 `
  -Version 0.1.0 `
  -InstallerUrl https://github.com/KoudelkaB/win-search/releases/download/v0.1.0/FileSearchManager-Setup-0.1.0.exe `
  -InstallerPath .\installer\Output\FileSearchManager-Setup-0.1.0.exe
```

See [docs/WINGET.md](docs/WINGET.md) for the complete release checklist.

## Compatibility Notes

The repository name, internal `search` namespace, optional service name `WinSearchService`, installer AppId, and `%LOCALAPPDATA%\win-search` data directory remain unchanged so existing installations and settings continue to upgrade cleanly.

## License

File Search Manager is licensed under the [MIT License](LICENSE). Third-party dependency notices are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
