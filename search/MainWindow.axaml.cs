using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using search.Models;
using IOPath = System.IO.Path;

namespace search
{
    /// <summary>
    /// The main window: filter, content search, the result grid with its keyboard command
    /// sequences, the target basket and the status bar.
    /// </summary>
    public partial class MainWindow : Window
    {
        public static readonly DirectProperty<MainWindow, string> FilterTextProperty =
            AvaloniaProperty.RegisterDirect<MainWindow, string>(nameof(FilterText), o => o.FilterText);

        string filterText = "";
        /// <summary>The filter box text as a bindable property (pinned filter highlight)</summary>
        public string FilterText
        {
            get => filterText;
            private set => SetAndRaise(FilterTextProperty, ref filterText, value ?? "");
        }

        int selectedCount;
        public int SelectedCount
        {
            get => selectedCount;
            private set
            {
                selectedCount = value;
                selectedCountRun.Text = value.ToString("N0", CultureInfo.CurrentCulture);
            }
        }

        string selectedCycleInfo = "";
        public string SelectedCycleInfo
        {
            get => selectedCycleInfo;
            private set
            {
                selectedCycleInfo = value ?? "";
                selectedCycleRun.Text = selectedCycleInfo;
            }
        }

        /// <summary>
        /// Modifier keys as of the last key event in this window - code that is not handling an
        /// input event of its own (the history list, a header click) asks this instead
        /// </summary>
        static KeyModifiers currentModifiers;
        internal static KeyModifiers CurrentModifiers => currentModifiers;

        readonly Filters filters = new Filters();
        readonly SearchTerms searchTerms = new SearchTerms();
        public ObservableCollection<PinnedFilter> PinnedFilters { get; } = new();
        public ObservableCollection<BasketTarget> BasketTargets { get; } = new();
        readonly SearchModel model;
        WindowLayout pendingLayout;
        Point? dragStart;
        PointerPressedEventArgs dragPress;
        INode dragSourceNode;
        string dragSourceColumn;
        bool preserveSelectionOnMouseUp;
        bool dragStarted;
        Border dropHoverBorder;
        IBrush dropHoverOriginalBackground;
        PinnedFilter editingPinnedFilter;
        string editingPinnedOriginalName;
        bool finishingPinnedEdit;
        /// <summary>The element of this window that last got the keyboard</summary>
        Control lastFocused;
        /// <summary>The windows of the app open since this one was made</summary>
        readonly HashSet<Window> openWindows = new();
        /// <summary>
        /// The grid's keyboard row is not one the user is going on from: the keyboard came to
        /// the results with nothing selected, or another list replaced the rows - not moved or
        /// selected since
        /// </summary>
        bool keyboardRowUntouched = true;
        INode inlineRenameNode;
        TextBox inlineRenameEditor;
        TextBlock inlineRenameDisplay;
        bool finishingInlineRename;
        bool elevationForegroundRestored;
        bool restoringSelection;
        INode activeSelectedNode;
        INode lastSelectionJumpTarget;
        INode[] selectedCycleOrder;
        int selectedCycleIndex = -1;
        INode[] newFolderTargets;
        bool newFolderOverwrite;
        string contextTargetColumn;
        bool fileOperationInProgress;

        /// <summary>A transfer or a delete is running; a second one is refused meanwhile</summary>
        internal bool FileOperationInProgress => fileOperationInProgress;
        bool closingSaved;
        readonly HashSet<DataGridRow> realizedRows = new();
        static readonly HashSet<string> ExecutableExtensions = new(
            new[] { ".exe", ".com", ".bat", ".cmd", ".msi", ".ps1", ".vbs", ".vbe",
                    ".js", ".jse", ".wsf", ".wsh", ".msc", ".lnk" }
                .Concat((Environment.GetEnvironmentVariable("PATHEXT") ?? "")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries)),
            StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> ArchiveExtensions = new(
            new[] { ".zip", ".7z", ".rar", ".tar", ".gz", ".gzip", ".tgz",
                    ".bz2", ".bzip2", ".tbz", ".tbz2", ".xz", ".txz", ".lz", ".lzip" },
            StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> TextExtensions = new(
            new[] { ".txt", ".log", ".csv", ".ini", ".cfg", ".conf", ".json", ".xml",
                    ".yaml", ".yml", ".md", ".cs", ".xaml", ".csproj", ".sln", ".ps1",
                    ".bat", ".cmd", ".html", ".htm", ".sql", ".prn" },
            StringComparer.OrdinalIgnoreCase);
        /// <summary>A quick operation finishes without a progress window (the UI tests show it at once)</summary>
        internal static TimeSpan ProgressDialogDelay = TimeSpan.FromSeconds(1);
        static readonly IBrush DirectoryBrush = Brushes.Blue;
        static readonly IBrush FoundBrush = Brushes.Green;
        static readonly IBrush MissingBrush = Brushes.Red;
        static readonly IBrush PlainBrush = Brushes.Black;

        /// <summary>For the XAML loader and the designer only</summary>
        public MainWindow() : this(startFileSystem: true) { }

        internal MainWindow(bool startFileSystem)
        {
            InitializeComponent();
            basketItems.ItemsSource = BasketTargets;
            pinnedItems.ItemsSource = PinnedFilters;
            BasketTargets.CollectionChanged += (_, __) => UpdateBasketCounts();
            UpdateBasketCounts();
            if (OperatingSystem.IsWindows())
            {
                Broker.StartupElevationAccepted += Broker_StartupElevationAccepted;
                elevateAtStart.IsChecked = ElevationSettingsStore.StartHelperAtLaunch();
            }
            else elevateAtStart.IsVisible = false; //No UAC helper outside Windows
            settingsButton.IsVisible = OperatingSystem.IsLinux(); //Only the Linux service is set there so far
            ApplyWorkspaceSettings(WorkspaceSettingsStore.Load());
            ApplyWindowLayout();
            Closing += (_, __) => SaveOnClose();

            //Let the window finish its first layout/render before watchers start replaying
            //events and the C: MFT begins allocating. The health log showed the initial render
            //handler, not grid application, owning the startup red interval.
            model = new SearchModel(startFileSystem: false);
            DataContext = model;
            if (startFileSystem) Opened += StartFileSystemAfterFirstRender;
            //Loading changes on the thread that scans the drive. Only the captured model may be
            //read there - UI objects belong to the UI thread.
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SearchModel.Loading) && !model.Loading)
                    Dispatcher.UIThread.Post(() =>
                    {
                        filesViewCmd.OnChange();
                        globalCmd.OnChange();
                    });
            };
            model.DriveLoaded += () => Dispatcher.UIThread.Post(ResultsLoaded, DispatcherPriority.Loaded);
            // The runtime check reads the installed WebView2 version - kept off the first render
            Opened += (_, __) => Dispatcher.UIThread.Post(() =>
            {
                showInFilesButton.IsVisible = Apps.LogExplorerAvailable;
                calculatorButton.IsVisible = WebAppWindow.IsBrowserAvailable;
                PrewarmWebAppsAfterLoad();
            }, DispatcherPriority.ApplicationIdle);
            Opened += Window_Opened;
            ConfigureTextBoxes();
            ConfigureGrid();
            ShowSortIndicator(SearchModel.DefaultSort);
            ConfigureDragAndDrop();
            ConfigureCommands();
            ConfigureSelectionPreservation();
            ConfigureFocusHints();

            AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
            AddHandler(KeyUpEvent, Window_KeyUp, RoutingStrategies.Tunnel);
        }

        void SaveOnClose()
        {
            if (closingSaved) return;
            closingSaved = true;
            if (OperatingSystem.IsWindows()) Broker.StartupElevationAccepted -= Broker_StartupElevationAccepted;
            WindowLayoutStore.Save(this, CaptureColumnWidths());
            SaveWorkspaceSettings();
            filters.Dispose();
            searchTerms.Dispose();
            model?.Dispose();
        }

        void UpdateBasketCounts()
        {
            var count = BasketTargets.Count;
            pasteToBasketText.Text = $"{L.Caption("send clipboard to all targets")} ({count})…";
            pasteToBasketButton.IsEnabled = count > 0;
            BasketUseText.Text = $"{L.Text("SendAll")} ({count})";
        }

        void ConfigureTextBoxes()
        {
            filterTextBox.SelectFirstSuggestion = true; // The filter applies as typed, Enter picks the top one
            filterTextBox.SuggestionList = () => CurrentModifiers == KeyModifiers.Control ? filters.LastUsed : filters.MostUsed;
            filterTextBox.TextSelected += t => filters.Add2History(filterTextBox.Text);
            filterTextBox.DeleteItem = item => filters.Delete(item);
            filterTextBox.TextChanged += async (_, _) => await ApplyFilterText(filterTextBox.IsTyping);
            filterTextBox.TextConfirmed += filterTyping.Confirm;
            filterTextBox.AddHandler(KeyDownEvent, filterTextBox_PreviewKeyDown, RoutingStrategies.Tunnel);

            // Configure findTextBox with search terms autocomplete
            findTextBox.SuggestionList = () => CurrentModifiers == KeyModifiers.Control ? searchTerms.LastUsed : searchTerms.MostUsed;
            findTextBox.TextSelected += t => searchTerms.Add2History(findTextBox.Text);
            findTextBox.DeleteItem = item => searchTerms.Delete(item);
            // Mouse paste and history selection can change the query without a key.
            // A delayed TextChanged for the text just accepted with Enter is harmless.
            findTextBox.TextChanged += (_, _) =>
            {
                if (Model.LastFind is { } query && query.Text != findTextBox.Text) Model.ClearFind();
            };
            caseInsensitive.IsCheckedChanged += (_, _) =>
            {
                if (Model.LastFind is { Encoding: not "HEX" }) Model.ClearFind();
            };
            findTextBox.AddHandler(KeyDownEvent, findTextBox_PreviewKeyDown, RoutingStrategies.Tunnel);

            encodingComboBox.SelectionChanged += EncodingComboBox_SelectionChanged;
            inlineActionTextBox.AddHandler(KeyDownEvent, InlineActionTextBox_KeyDown, RoutingStrategies.Tunnel);

            filterTextBoxCmd.Text = L.Text("FilterFieldHints");
            findCmd.Text = L.Text("SearchFieldHints");

            //Pinned filter name editors are created by the item template
            pinnedItems.AddHandler(KeyDownEvent, PinnedFilterName_KeyDown, RoutingStrategies.Tunnel);
            pinnedItems.AddHandler(LostFocusEvent, PinnedFilterName_LostFocus, RoutingStrategies.Bubble);
            pinnedItems.AddHandler(TextBox.TextChangedEvent, PinnedFilterName_TextChanged, RoutingStrategies.Bubble);
        }

        /// <summary>
        /// Hints for the focused field and the result list - computed on every focus move,
        /// Avalonia has no style triggers to bind several conditions.
        /// Each hint has its own width. A mouse press moves the focus (and ends a key sequence)
        /// before the button is released, so a panel resized by it would shift the filter and
        /// search rows: the pressed button (Pin) slides from under the pointer and its click
        /// is lost. The panel keeps its width while a mouse button is held.
        /// </summary>
        void ConfigureFocusHints()
        {
            AddHandler(GotFocusEvent, (_, __) => UpdateHints(), RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(LostFocusEvent, (_, __) => Dispatcher.UIThread.Post(UpdateHints), RoutingStrategies.Bubble, handledEventsToo: true);
            globalCmd.ReceivingChanged += UpdateHints;
            AddHandler(PointerPressedEvent, (_, __) => help.Width = help.Bounds.Width, RoutingStrategies.Tunnel, handledEventsToo: true);
            // Posted: the click is handled on the release
            AddHandler(PointerReleasedEvent, (_, __) => Dispatcher.UIThread.Post(ReleaseHintsWidth), RoutingStrategies.Tunnel, handledEventsToo: true);
            // A release this window did not get (a drop into another app)
            AddHandler(PointerMovedEvent, (_, e) =>
            {
                if (double.IsNaN(help.Width)) return;
                var buttons = e.GetCurrentPoint(this).Properties;
                if (!buttons.IsLeftButtonPressed && !buttons.IsRightButtonPressed && !buttons.IsMiddleButtonPressed
                    && !buttons.IsXButton1Pressed && !buttons.IsXButton2Pressed)
                    ReleaseHintsWidth();
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            encodingComboBox.DropDownClosed += (_, __) => ReleaseHintsWidth();
            UpdateHints();
        }

        void ReleaseHintsWidth()
        {
            // An open drop-down does not follow its moved box
            if (encodingComboBox.IsDropDownOpen) return;
            help.Width = double.NaN;
        }

        void UpdateHints()
        {
            var gridFocused = filesView.IsKeyboardFocusWithin;
            var chord = globalCmd.IsReceivingCommandKeys;
            filterTextBoxCmd.IsVisible = filterTextBox.IsKeyboardFocusWithin && !chord;
            findCmd.IsVisible = findTextBox.IsKeyboardFocusWithin && !chord;
            filesViewCmd.IsVisible = gridFocused;
            // The focused result list shows its own commander incl. the ALT tree
            globalCmd.IsVisible = !gridFocused;
        }

        void ConfigureCommands()
        {
            // Add commander
            CommandTree Enter(string hint) => (Key.None, L.Format("EnterValueKeepingKey", L.Text(hint)));
            //L as in the result list itself: A, L opens Log explorer as an administrator, so it
            //reads the files only administrators may
            var openIn = new CommandTree[] {
                (Key.T, "Log explorer", n => n.AtLeast(1) && Apps.TextViever != null),
                (Key.L, "Log explorer", n => n.AtLeast(1) && Apps.LogExplorerAvailable),
                (Key.B, "File browser", n => n.AtLeast(1) && Apps.Explorer != null),
                (Key.W, "Web browser", n => n.AtLeast(1) && Apps.WebBrowser != null),
                OperatingSystem.IsWindows()
                    ? (Key.S, "Shell", (Key.P, "Power Shell"))
                    : (Key.S, "Shell"),
                (Key.G, "Ghostscript", n => n.AtLeast(1) && Apps.GhostScript != null, Enter("DPI")),
                (Key.P, "GhostPCL", n => n.AtLeast(1) && Apps.GhostPcl != null, Enter("DPI")),
                (Key.X, "GhostXPS", n => n.AtLeast(1) && Apps.GhostXps != null, Enter("DPI")),
                (Key.R, "PRN Viewer", n => n.AtLeast(1) && Apps.TextViever != null, Enter("DPI"))
            }.Concat(FileApplications.Commands()).ToArray();

            var timeSource = new CommandTree[] { (Key.V, "from clipboard"), (Key.C, "current") };
            var f2 = new CommandTree[] {
                    (Key.V, "Path/name from clipboard"),
                    (Key.N, "Change name",Enter("new name")),
                    (Key.E, "Change extension", new CommandTree[] { Enter("Extension"), (Key.Delete,"Delete extension") }),
                    (Key.C, "Change creation time", timeSource),
                    (Key.W, "Change last write time", timeSource),
                    (Key.A, "Change last access time", timeSource),
                    (Key.OemPeriod, "Add extension",Enter("Extension")),
                    (Key.Delete, L.Caption("delete from name"),Enter("string to delete")),
                    (Key.F, "Add as prefix",Enter("prefix")),
                    (Key.L, "Add as posfix",Enter("postfix")),
                    (Key.Insert, L.Caption("insert string"),Enter("insertion index")),
                    (Key.R, "Replace substring",Enter("string to replace"))
            };

            var overwrite = (Key.O, "Overwrite");
            //Keyboard names the action explicitly (L/H or the copy/move default) => transfer
            //directly; only the mouse paths (toolbar button, drop) ask with the action dialog
            CommandTree.Command pasteToAllTargets = async (n, a) => await PasteToBasket(
                a.Contains(Key.L) ? FileTransferAction.SymbolicLink :
                a.Contains(Key.H) ? FileTransferAction.HardLink : null,
                a.Contains(Key.O) ? FileCollisionAction.Overwrite : null,
                chooseAction: false);
            var pasteToAllKeys = new CommandTree[] { overwrite, (Key.L, "as link", overwrite), (Key.H, "as hard link", overwrite) };
            //One ALT command set - the result-list commander and the window-wide commander
            //(hints panel) share it, so the same sequences behave the same everywhere
            var altCommands = new CommandTree[] {
                (Key.K, "Calculator", n => WebAppWindow.IsBrowserAvailable, (n,a) => OpenCalculator()),
                (Key.N, L.Caption("add selected as targets"), n => n.AtLeast(1), (n,a) => AddBasketTargets(n.Select(NameTargetPath))),
                (Key.F, L.Caption("add parent Folders as targets"), n => n.AtLeast(1), (n,a) => AddBasketTargets(n.Select(x => IOPath.GetDirectoryName(x.FullName)))),
                (Key.V, L.Caption("send clipboard to all targets"), pasteToAllTargets, pasteToAllKeys),
                (Key.C, "Clear targets", (n,a) => ClearTargets_Click(this, new RoutedEventArgs())),
                (Key.P, "Pin current filter", (n,a) => PinFilter_Click(this, new RoutedEventArgs())),
                (Key.I, "Import pinned filters and targets", (n,a) => ImportWorkspace_Click(this, new RoutedEventArgs())),
                (Key.E, "Export pinned filters and targets", (n,a) => ExportWorkspace_Click(this, new RoutedEventArgs()))
            };
            //V pastes at once. The shared caption "Paste…" belongs to the context menu entry,
            //which opens the action dialog like Ctrl+V - without the ellipsis here.
            CommandTree pasteDirectly = (Key.V, "Paste", async (n,a)=>await Paste(n,a), new CommandTree[] { overwrite, (Key.L, "as link", overwrite), (Key.H, "as hard link", overwrite) });
            pasteDirectly.Help = pasteDirectly.Help.TrimEnd('…', '.');
            filesViewCmd.Commands.Add(new CommandTree[] {
                //F1/F12 execute in Window_KeyDown before the grid sees them. Keeping them
                //in this tree makes the working window-wide shortcuts visible in grid hints.
                (Key.F1, "HintF1"),
                (Key.F12, F12Hint),
                FileApplications.DiffCommand(async (n,a) => await OpenDiff(n)),
                (Key.H, "Hex editor / compare", n => (n.IsCount(1) || n.IsCount(2)) && n.All(x => !x.IsDirectory),
                    async (n,a) => await Open(Apps.HexEditor, n.ToArray())),
                (Key.L, "Log explorer", n => n.AtLeast(1) && Apps.LogExplorerAvailable,
                    async (n,a) => await Open(Apps.LogExplorer, Model.ToTextNodes(n.ToArray()).ToArray())),
                (Key.G, "Show in files", n => Model.HasFound && Apps.LogExplorerAvailable, async (n,a) => await ShowInFiles()),
                //Enter filters into folders and archives; a selection without any is opened instead
                (Key.Enter, $"{L.Text("Filter folders")} / {L.Text("Open")}", async (n,a)=> await FilterFolders(n.ToArray())),
                (Key.Delete, "Recycle", async (n,a)=>await Delete(n)),
                (Key.C, "Copy", async (n,a) => await Copy(n,a), new CommandTree[] {
                    (Key.Add, "Append to clipboard", async (n,a) => await CopyAppend(n,a), new CommandTree[] { (Key.V, "file version"), (Key.T, "creation time"), (Key.W, "last write time"), (Key.A, "last access time") }),
                    (Key.V, "file version"),
                    (Key.T, "creation time"),
                    (Key.W, "last write time"),
                    (Key.A, "last access time")
                }),
                (Key.O, "Open in", async (n,a)=> await OpenIn(n,a), openIn),
                (Key.A, "Open in (as admin)", async (n,a)=> await OpenIn(n,a,true), openIn),
                (Key.F2, "Rename / Change", async (n,a) => await Rename(n,a), new CommandTree[] {(Key.O, "Overwrite", f2)}.Concat(f2).ToArray()),
                (Key.F3, "View node", n => n.AtLeast(1), async (n,a)=>{ if (n.Any()) await Open(Apps.ViewerFor(n.First().GetFileOrTempPath()), Model.ToTextNodes(n.ToArray()).ToArray()); }),
                (Key.F4, "Edit", n => n.AtLeast(1), async (n,a)=> await Open(Apps.TextEditor, n.ToArray())),
                (Key.N, "Copy name", async (n,a)=> await SetClipboardText(string.Join(Environment.NewLine, n.Select(n => n.Name)))),
                (Key.P, "Copy path", async (n,a)=> await SetClipboardText(string.Join(Environment.NewLine, n.Select(n => n.FullName)))),
                (Key.F, "Copy folder name", async (n,a)=> await SetClipboardText(string.Join(Environment.NewLine, n.Select(n => Model.GetParent(n)?.FullName ?? IOPath.GetDirectoryName(n.FullName))))),
                (Key.M, "Make directory in selected", (n,a)=>NewFolders(n,a),Enter("folder name")),
                pasteDirectly,
                (Key.X, "Cut", async (n,a)=> await Copy(n,a,true)),
                (Key.S, "Select", new CommandTree[] {
                    (Key.A, "All", (n,a) => GridSelection.ToggleSelectAll(filesView, Model.Items.Count)),
                    (Key.D, "Directories", (n,a) => SelectNodes(Items.Where(n => n.IsDirectory))),
                    (Key.F, "Files",  (n,a) => SelectNodes(Items.Where(n => !n.IsDirectory))),
                    (Key.I, "Invert selection", (n,a) => InvertSelection()),
                    (Key.G, "Found files (green rows)", (n,a) => SelectFound()),
                    (Key.R, "Red rows", (n,a) => SelectNodes(Items.Where(n => Model.FoundIn(n) == false))),
                    (Key.B, "Black rows", (n,a) => SelectNodes(Items.Where(n => Model.FoundIn(n) == null))),
                }),
                (Key.T, L.Caption("add selected as targets"), (n,a) => AddBasketTargets(n.Select(NameTargetPath)), new CommandTree[] {
                    (Key.F, L.Caption("add parent Folders as targets"), n => n.AtLeast(1), (n,a) => AddBasketTargets(n.Select(x => IOPath.GetDirectoryName(x.FullName)))),
                    (Key.V, L.Caption("send clipboard to all targets"), pasteToAllTargets, pasteToAllKeys),
                    (Key.C, "Clear targets", (n,a) => ClearTargets_Click(this, new RoutedEventArgs()))
                }),
                (Key.LeftAlt, "ALT", altCommands),
                (Key.LeftCtrl,"CTRL", new CommandTree[] {
                    (Key.A, "Select/Unselect all", (n,a) => GridSelection.ToggleSelectAll(filesView, Model.Items.Count)),
                    (Key.C, "Copy", async (n,a) => await Copy(n,a)),
                    (Key.D, "Filter Directores of selected", async (n,a) => await FilterFolders(n.Select(x => Model.GetParent(x)).Where(x => x != null).ToArray())),
                    (Key.F, "Filter selected Folders", async (n,a) => await FilterFolders(n.Where(n => n.IsDirectory).ToArray())),
                    (Key.J, "Show next selected item", n => n.AtLeast(1), (n,a) => JumpToSelected(reverse: false)),
                    (Key.LeftShift, "SHIFT", new CommandTree[] {
                        (Key.J, "Show previous selected item", n => n.AtLeast(1), (n,a) => JumpToSelected(reverse: true))
                    }),
                    (Key.N, "Create new folders in selected", (n,a) => NewFolders(n,a),Enter("folder name")),
                    (Key.V, "Paste (choose action)", async (n,a) => await PasteWithDialog(n)),
                    (Key.X, "Cut", async (n,a) => await Copy(n,a,true))
                }),
                (Key.LeftShift,"SHIFT", new CommandTree[] {
                    (Key.Delete, "Permanently delete - do not confirm", async (n,a)=>await Delete(n,false,true)),
                }),
                (Key.RightShift, "Focus filter", (n,a)=>filterTextBox.Focus()),
                (Key.U, "Unzip archive", async (n,a)=>await Unzip(n,a), new CommandTree[] {(Key.NumPad7, "Call 7z.exe", n => Apps.SevenZip != null)}),
                (Key.Z, "Zip selected", async (n,a)=>await Zip(n,a), new CommandTree[] {(Key.NumPad7, "Call 7z.exe", n => Apps.SevenZip != null)})
            });

            // Save filter to history on any command
            filesViewCmd.OnCommand += () => filters.Used(filterTextBox.Text);
            filesViewCmd.nodes = SelectedNodes;
            //Another collection (a new filter): the grid starts over on its first row, unselected.
            //The keyboard coming to the results (Right Shift from the filter) with nothing
            //selected starts there too. The same list refreshed (a live change) keeps the row.
            filesView.PropertyChanged += (o, e) =>
            {
                if (e.Property == DataGrid.ItemsSourceProperty
                    || e.Property == IsKeyboardFocusWithinProperty && filesView.IsKeyboardFocusWithin
                        && filesView.SelectedItems.Count == 0)
                    keyboardRowUntouched = true;
            };
            filesView.SelectionChanged += (o, e) =>
            {
                SelectedCount = filesView.SelectedItems.Count;
                if (SelectedCount > 0) keyboardRowUntouched = false;
                if (!restoringSelection)
                {
                    pickedSelection = null;
                    SelectionChanged(e);
                }
                filesViewCmd.OnChange();
                globalCmd.OnChange();
            };

            //The window-wide commander: the same ALT tree (and behavior) as the result list,
            //fed from Window_KeyDown/KeyUp whenever the list itself does not have the focus.
            //F12/Escape execute in Window_KeyDown - listed here so the hints show them
            globalCmd.Commands.Add(new CommandTree[] {
                (Key.F1, "HintF1"),
                (Key.F12, F12Hint),
                (Key.Escape, "HintEscape"),
                (Key.LeftAlt, "ALT", altCommands)
            });
            globalCmd.OnCommand += () => filters.Used(filterTextBox.Text);
            globalCmd.nodes = SelectedNodes;
            globalCmd.OnChange();

            // A key released elsewhere never reaches the commander. Left in keysDown it would
            // later complete a stale sequence - a stuck Shift plus Delete becomes Shift+Delete
            // (permanent delete) on the next Shift tap. Forget held keys once focus is gone.
            filesView.LostFocus += (o, e) => Dispatcher.UIThread.Post(() =>
            {
                // Also raised when focus just moves between cells
                if (!filesView.IsKeyboardFocusWithin) filesViewCmd.Cancel();
            });
            Deactivated += (o, e) =>
            {
                filesViewCmd.Cancel();
                globalCmd.Cancel();
            };
            // Drives nobody watches (Linux) catch up on what changed while the user was away
            Activated += (o, e) => Model.RefreshUnwatchedDrives();

            // Back from another window (the help, a dialog) the keys go where they went before.
            // On X11 the window is activated with no element focused: typed text went nowhere
            // until a click.
            // Followed all the time: when the window loses the keyboard (a deactivation, a
            // window shown and closed in a moment without one) the element may have lost it already.
            AddHandler(GotFocusEvent, (o, e) =>
            {
                if (e.Source is Control focused && focused != this) lastFocused = focused;
            }, RoutingStrategies.Bubble, handledEventsToo: true);
            Activated += (o, e) => Dispatcher.UIThread.Post(() => RestoreFocusAfterActivation(null), DispatcherPriority.Background);
            // A window of ours closed (the help, a dialog). Shown and closed in a moment, it never
            // made the window manager deactivate this one: no Activated follows, while the focus
            // it took went away with it.
            // Every window of the app is known: one without an owner (a calculator) keeps the
            // keyboard too.
            var windowOpened = WindowOpenedEvent.AddClassHandler<Window>((window, _) => openWindows.Add(window));
            var windowClosed = WindowClosedEvent.AddClassHandler<Window>((window, _) =>
            {
                openWindows.Remove(window);
                if (window.Owner == this)
                    Dispatcher.UIThread.Post(() => RestoreFocusAfterActivation(window), DispatcherPriority.Background);
            });
            Closed += (o, e) =>
            {
                windowOpened.Dispose();
                windowClosed.Dispose();
            };
        }

        /// <summary>
        /// F12 reloads every drive - from the NTFS master file table on Windows, by walking
        /// the folders on Linux, where "Refresh from NTFS" would only confuse
        /// </summary>
        static string F12Hint => OperatingSystem.IsWindows() ? "HintF12" : "HintF12Rescan";

        /// <summary>
        /// Nothing of this window focused: the element of before gets the keyboard back, the
        /// filter when that one is gone. The focus can still sit in the closing help, about to
        /// be dropped with it. Focus the platform restored in this window is left alone, and so
        /// is the keyboard of another window of the app still open, owned or not (a copy's
        /// progress closing under the help or a calculator). <paramref name="closed"/>: the
        /// window that just closed.
        /// </summary>
        void RestoreFocusAfterActivation(Window closed)
        {
            if (HasFocusHere() || openWindows.Any(w => w != this && w != closed && w.IsVisible && w.IsActive)) return;
            var target = lastFocused;
            if (target is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, Focusable: true }
                && TopLevel.GetTopLevel(target) == this && target.Focus()) return;
            //Its own Focus: the box is a user control, its inner text box takes the keys
            filterTextBox.Focus();
        }

        /// <summary>An element of this window has the keyboard (the window itself does not count)</summary>
        bool HasFocusHere() => FocusManager?.GetFocusedElement() is Control focused && focused != this
            && TopLevel.GetTopLevel(focused) == this;

        IEnumerable<INode> SelectedNodes()
            => filesView.SelectedItems?.OfType<INode>().ToArray() ?? Enumerable.Empty<INode>();

        void SelectNodes(IEnumerable<INode> nodes)
            => GridSelection.Select(filesView, Model.Items, nodes);

        void ConfigureSelectionPreservation()
        {
            // Preserve selection on Items update
            INode[] selected = null;
            INode focused = null;
            INode anchor = null;
            INode picked = null;
            var selectedStart = -1;
            var restoreKeyboardFocus = false;
            Model.BeforeItemsExchange = () =>
            {
                SuspendInlineRename();
                restoringSelection = true;
                picked = pickedSelection;
                pickedSelection = null;
                selected = filesView.SelectedItems.OfType<INode>().ToArray();
                selectedStart = FirstSelectedItemIndex(selected);
                var items = Model.Items;
                INode RowAt(int index) => index >= 0 && index < items.Count ? items[index] : null;
                anchor = RowAt(GridSelection.AnchorRowIndex(filesView));
                restoreKeyboardFocus = filesView.IsKeyboardFocusWithin;
                //When extending a range, the current row can differ from the last added item.
                var keyboardRow = restoreKeyboardFocus && anchor != null
                    ? RowAt(GridSelection.CurrentRowIndex(filesView)) : null;
                focused = restoreKeyboardFocus
                    ? keyboardRow ?? activeSelectedNode ?? filesView.SelectedItem as INode : null;
            };
            Model.AfterItemsExchange = () =>
            {
                var survivors = Array.Empty<INode>();
                try
                {
                    survivors = SelectionSurvivors(selected);
                    if (survivors.Length > 0) SelectNodes(survivors);
                    //The app's pick stays its pick while it survives (a refined filter)
                    if (picked != null && survivors.Length == 1 && ReferenceEquals(survivors[0], picked))
                        pickedSelection = picked;

                    if (restoreKeyboardFocus)
                    {
                        var focusedSurvivor = focused != null && Model.Items.Contains(focused)
                            ? focused
                            : null;

                        if (focusedSurvivor != null)
                        {
                            activeSelectedNode = focusedSurvivor;
                            //Collection publication must never move the viewport. Restore the
                            //keyboard row only.
                            FocusFileRow(focusedSurvivor, scroll: false);
                        }
                        //All selected rows disappeared (typically a completed delete). Keep the
                        //keyboard caret at the block's old first index, which now contains the
                        //next row; at the end of the list fall back to the preceding row.
                        else if (survivors.Length == 0 && selected?.Length > 0)
                        {
                            var continuation = SelectionContinuationIndex(selectedStart, Model.Items.Count);
                            if (continuation >= 0)
                            {
                                var focusTarget = Model.Items[continuation];
                                filesView.SelectedItem = focusTarget;
                                activeSelectedNode = focusTarget;
                                pickedSelection = focusTarget;
                                if (focusTarget != null) FocusFileRow(focusTarget);
                            }
                        }
                    }

                    //Restoring the selected rows clears the grid's anchor. Find the original
                    //item at its new row index so Shift can keep extending from it.
                    if (anchor != null)
                    {
                        var index = Model.Items.IndexOf(anchor);
                        GridSelection.SetAnchorRow(filesView, index >= 0 ? index : GridSelection.CurrentRowIndex(filesView));
                    }
                }
                finally
                {
                    selected = null;
                    focused = null;
                    anchor = null;
                    picked = null;
                    selectedStart = -1;
                    restoreKeyboardFocus = false;
                    restoringSelection = false;
                    SelectedCount = filesView.SelectedItems.Count;
                    ReconcileSelectionCycleAfterPublication(survivors);
                    ResumeInlineRename();
                }
            };
            Model.UIRefreshRequested += () => Dispatcher.UIThread.Invoke(() =>
            {
                foreach (var row in realizedRows.ToArray()) RefreshRow(row, inlineRenameNode);
            });
            //Repaint just the changed rows, and only when they are actually realized on screen.
            //A full refresh regenerates every visible row (blink) and resets the keyboard
            //navigation state, breaking SHIFT+Up/Down selection on unrelated file system changes.
            Model.RowsRefreshRequested += nodes => Dispatcher.UIThread.Invoke(() =>
            {
                if (realizedRows.Count == 0) return;
                var changed = new HashSet<object>(nodes, ReferenceEqualityComparer.Instance);
                //INode raises no change notifications => make each row re-read its values.
                //Off-screen rows need nothing: virtualization binds them when realized.
                foreach (var row in realizedRows.ToArray())
                    if (row.DataContext != null && changed.Contains(row.DataContext))
                        RefreshRow(row, inlineRenameNode);
            });
        }

        /// <summary>
        /// Start the web view runtime once the first index load is done - it never competes
        /// with the MFT read, and the first Log explorer window skips the cold start
        /// </summary>
        async void PrewarmWebAppsAfterLoad()
        {
            var waited = Stopwatch.StartNew();
            // Loading turns on only after the first render - give it a moment before trusting "false"
            while (waited.Elapsed < TimeSpan.FromSeconds(60) && (waited.Elapsed < TimeSpan.FromSeconds(3) || Model?.Loading == true))
                await Task.Delay(500);
            if (IsVisible) WebAppWindow.Prewarm(this);
        }

        void StartFileSystemAfterFirstRender(object sender, EventArgs e)
        {
            Opened -= StartFileSystemAfterFirstRender;
            Dispatcher.UIThread.Post(() => Model?.StartFileSystemProcessing(),
                DispatcherPriority.ApplicationIdle);
        }

        internal static int SelectionContinuationIndex(int firstSelectedIndex, int remainingCount)
            => firstSelectedIndex < 0 || remainingCount <= 0
                ? -1
                : Math.Min(firstSelectedIndex, remainingCount - 1);

        /// <summary>The data item of the row containing the element (null outside a row)</summary>
        internal static object FocusedItemFromElement(Visual itemsControl, object focusedElement)
        {
            if (focusedElement is not Visual element || itemsControl == null)
                return null;
            return element.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext;
        }

        int FirstSelectedItemIndex(INode[] selected)
        {
            if (selected == null || selected.Length == 0) return -1;
            var items = Model.Items;
            if (selected.Length <= 4)
                return selected.Select(items.IndexOf)
                    .Where(index => index >= 0)
                    .DefaultIfEmpty(-1)
                    .Min();

            var selectedSet = new HashSet<object>(selected, ReferenceEqualityComparer.Instance);
            for (var index = 0; index < items.Count; index++)
                if (selectedSet.Contains(items[index])) return index;
            return -1;
        }

        INode[] SelectionSurvivors(INode[] selected)
        {
            if (selected == null || selected.Length == 0) return Array.Empty<INode>();
            var items = Model.Items;
            if (selected.Length <= 4)
                return selected.Where(items.Contains).ToArray();

            //For a large multi-selection avoid Selected × Items IndexOf/Contains work.
            //The published grid is capped at 100k, so this stays linear and the temporary
            //set is proportional to the selection rather than to the multi-million index.
            var selectedSet = new HashSet<object>(selected, ReferenceEqualityComparer.Instance);
            return items.Where(selectedSet.Contains).ToArray();
        }

        internal static int SelectionCycleTargetIndex(
            int selectedCount, int activeIndex, int lastJumpIndex, bool reverse)
        {
            if (selectedCount <= 0) return -1;
            if (lastJumpIndex >= 0 && lastJumpIndex < selectedCount)
                return (lastJumpIndex + (reverse ? -1 : 1) + selectedCount) % selectedCount;
            if (activeIndex >= 0 && activeIndex < selectedCount) return activeIndex;
            return reverse ? selectedCount - 1 : 0;
        }

        internal static int SelectionCycleItemIndex<T>(
            IReadOnlyList<T> items, T target, int cachedIndex) where T : class
        {
            if (target == null || items == null) return -1;
            if (cachedIndex >= 0 && cachedIndex < items.Count &&
                ReferenceEquals(items[cachedIndex], target))
            {
                return cachedIndex;
            }
            for (var index = 0; index < items.Count; index++)
                if (ReferenceEquals(items[index], target)) return index;
            return -1;
        }

        void SelectionChanged(SelectionChangedEventArgs e)
        {
            if (filesView.SelectedItems.Count == 0)
            {
                activeSelectedNode = null;
            }
            else
            {
                var added = e.AddedItems.OfType<INode>().LastOrDefault();
                if (added != null)
                    activeSelectedNode = added;
                else if (activeSelectedNode != null && !filesView.SelectedItems.Contains(activeSelectedNode))
                    activeSelectedNode = null;
            }
            ResetSelectionCycle();
        }

        void ResetSelectionCycle()
        {
            lastSelectionJumpTarget = null;
            InvalidateSelectionCycleOrder();
        }

        void InvalidateSelectionCycleOrder()
        {
            selectedCycleOrder = null;
            selectedCycleIndex = -1;
            SelectedCycleInfo = "";
        }

        void ReconcileSelectionCycleAfterPublication(INode[] survivors)
        {
            if (lastSelectionJumpTarget == null)
            {
                InvalidateSelectionCycleOrder();
                return;
            }

            //SelectionSurvivors already returns visual order for larger selections. For the
            //common small selection, sorting at most four references avoids allocating/scanning
            //a 100k-row cycle array merely to retain the cursor across a live update.
            selectedCycleOrder = survivors.Length <= 4
                ? survivors.OrderBy(Model.Items.IndexOf).ToArray()
                : survivors;
            selectedCycleIndex = SelectionCycleItemIndex(
                selectedCycleOrder, lastSelectionJumpTarget, cachedIndex: -1);
            if (selectedCycleIndex < 0)
            {
                ResetSelectionCycle();
                return;
            }
            SelectedCycleInfo =
                $" · {selectedCycleIndex + 1:N0}/{selectedCycleOrder.Length:N0}";
        }

        void SelectedItems_Click(object sender, RoutedEventArgs e)
            => JumpToSelected(CurrentModifiers.HasFlag(KeyModifiers.Shift));

        void JumpToSelected(bool reverse)
        {
            if (filesView.SelectedItems.Count == 0)
            {
                ResetSelectionCycle();
                return;
            }

            if (selectedCycleOrder == null)
            {
                var selected = new HashSet<object>(
                    filesView.SelectedItems.Cast<object>(), ReferenceEqualityComparer.Instance);
                selectedCycleOrder = Model.Items
                    .Where(selected.Contains)
                    .ToArray();
            }
            if (selectedCycleOrder.Length == 0)
            {
                ResetSelectionCycle();
                return;
            }

            var lastIndex = SelectionCycleItemIndex(
                selectedCycleOrder, lastSelectionJumpTarget, selectedCycleIndex);
            var activeIndex = lastIndex >= 0 || activeSelectedNode == null
                ? -1
                : Array.FindIndex(selectedCycleOrder, node => ReferenceEquals(node, activeSelectedNode));
            var targetIndex = SelectionCycleTargetIndex(
                selectedCycleOrder.Length, activeIndex, lastIndex, reverse);
            if (targetIndex < 0) return;

            var target = selectedCycleOrder[targetIndex];
            selectedCycleIndex = targetIndex;
            lastSelectionJumpTarget = target;
            activeSelectedNode = target;
            SelectedCycleInfo = $" · {targetIndex + 1:N0}/{selectedCycleOrder.Length:N0}";
            FocusFileRow(target);
        }

        /// <summary>
        /// Move the current keyboard row without changing the selection or its anchor.
        /// Scroll the node into view when requested.
        /// </summary>
        void FocusFileRow(INode node, bool scroll = true)
        {
            var index = Model.Items.IndexOf(node);
            if (index < 0) return;
            if (scroll) filesView.ScrollIntoView(node, null);
            if (!GridSelection.SetCurrentRow(filesView, index) && scroll)
                filesView.ScrollIntoView(node, null);
            if (!filesView.IsKeyboardFocusWithin && IsActive) filesView.Focus();
        }

        WorkspaceSettings CaptureWorkspaceSettings() => new()
        {
            PinnedFilters = PinnedFilters.Select(x => new PinnedFilter
            {
                Name = x.Name,
                Filter = x.Filter
            }).ToList(),
            BasketTargets = BasketTargets.Select(x => new BasketTarget
            {
                Path = x.Path,
                Kind = x.Kind
            }).ToList()
        };

        void ApplyWorkspaceSettings(WorkspaceSettings settings)
        {
            PinnedFilters.Clear();
            foreach (var filter in settings.PinnedFilters)
                PinnedFilters.Add(filter);
            BasketTargets.Clear();
            foreach (var target in settings.BasketTargets)
            {
                //Linux tells a program by its content too, which a saved target may predate (a
                //photo with the execute permission was taken for one). Windows goes by the
                //extension, which does not change - and an unreachable share must not hold the start
                if (!OperatingSystem.IsWindows() && target.Kind == BasketTargetKind.Executable &&
                    File.Exists(target.Path) && !IsExecutable(target.Path))
                    target.Kind = BasketTargetKind.File;
                BasketTargets.Add(target);
            }
        }

        void SaveWorkspaceSettings()
        {
            try { WorkspaceSettingsStore.Save(CaptureWorkspaceSettings()); }
            catch (Exception ex) { Model.Status = L.Format("WorkspaceSaveFailed", ex.Message); }
        }

        async void Drives_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new DrivesWindow();
            //Refresh only roots whose effective selection changed. Refreshing every drive
            //made a quick S: toggle start two unrelated 25-second C: MFT scans.
            if (!await dialog.ShowDialog<bool>(this)) return;
            foreach (var root in dialog.ChangedRoots)
                FSChangeProcessor.RefreshDrive(root, DriveScanReason.DriveSelection);
        }

        async void Settings_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SettingsWindow();
            await dialog.ShowDialog<bool>(this);
            if (dialog.ShowAllFilesChanged)
            {
                //Every file or only the user's own: a new service connection in the other
                //mode, then every drive scanned and watched again
                Models.LinuxService.LinuxServiceClient.Reset();
                FSChangeProcessor.RefreshFromNFT();
            }
            //A new service: watch the drives through it (the rescan that comes with it covers
            //what changed meanwhile). A removed one needs nothing - losing it rescans its drives.
            else if (dialog.ServiceChanged) Model.RefreshUnwatchedDrives();
        }
    }
}
