using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace HexEditor;

internal sealed partial class EditorWindow : Window
{
    const string Caption = "Hex Editor & Comparer";
    const int PreviewLimit = 4096;
    static readonly NumberFormatInfo CountFormat = new() { NumberGroupSeparator = " " };
    static string FormatCount(long count) => count.ToString("N0", CountFormat);
    readonly TextBox[] fields = new TextBox[ByteFormat.Numbers.Length];
    Document? document, comparison;
    Version? saved;
    bool showOriginal, saving, closing, prompting;
    CancellationTokenSource? comparing, searching, writing;
    Hits? hitsA, hitsB;
    long hitA, hitB;
    byte[]? pattern;
    Version? Reference => comparison?.Current ?? (showOriginal ? document?.Original : null);
    bool Dirty => document?.Current != saved;
    ByteFormat Format => (ByteFormat)Encoding.SelectedItem!;

    public EditorWindow(string[] paths)
    {
        InitializeComponent();
        View.Attach(Scroll);
        View.SelectionChanged += Inspect;
        View.Error += Report;
        SearchType.ItemsSource = ByteFormat.All;
        SearchType.SelectedIndex = 0;
        Encoding.ItemsSource = ByteFormat.Text;
        Encoding.SelectedIndex = 0;
        BuildInspector();
        Encoding.SelectionChanged += (_, _) => Inspect();
        Endian.SelectionChanged += (_, _) => Inspect();
        OpenFile.Click += async (_, _) => await Pick(false);
        Browse.Click += async (_, _) => await Pick(false);
        Compare.Click += async (_, _) => await Pick(true);
        CloseCompare.Click += (_, _) =>
        {
            comparison?.Dispose();
            comparison = null;
            showOriginal = false;
            Refresh(View.Second ? 0 : View.Start);
        };
        Save.Click += async (_, _) => await SaveFile();
        Undo.Click += (_, _) => History(false);
        Redo.Click += (_, _) => History(true);
        Help.Click += async (_, _) => await ShowHelp();
        Find.Click += (_, _) => FindBytes();
        Prev.Click += (_, _) => Navigate(-1);
        Next.Click += (_, _) => Navigate(1);
        PreviousDiff.Click += (_, _) => Difference(-1);
        NextDiff.Click += (_, _) => Difference(1);
        Go.Click += (_, _) => GoTo();
        Replace.Click += (_, _) => Apply(Format, Edit, View.Count);
        Insert.Click += (_, _) => Apply(Format, Edit, 0);
        Delete.Click += (_, _) => Modify(View.Count, []);
        Enter(Address, GoTo);
        Enter(Query, FindBytes);
        Enter(HitA, () => Jump(false, HitA.Text));
        Enter(HitB, () => Jump(true, HitB.Text));
        Enter(Edit, () => Apply(Format, Edit, View.Count));
        AddHandler(KeyDownEvent, Shortcut, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = saving ? DragDropEffects.None : DragDropEffects.Copy;
            e.Handled = true;
        });
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            var files = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray() ?? [];
            e.Handled = true;
            await Open(files, document != null && files.Length == 1);
        });
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            comparing?.Cancel();
            searching?.Cancel();
            document?.Dispose();
            comparison?.Dispose();
        };
        Refresh(0);
        Opened += async (_, _) =>
        {
            if (paths.Length > 0) await Open(paths, false);
        };
    }

    void Report(string message)
    {
        Status.Text = message;
        ToolTip.SetTip(Status, message);
    }

    static bool FileError(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    async Task Pick(bool second)
    {
        if (saving || prompting) return;
        try
        {
            var items = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = !second,
                Title = second ? "Compare with…" : "Open one or two files"
            });
            if (items.Count > 0) await Open(items.Select(f => f.TryGetLocalPath() ?? throw new IOException("Choose local files.")).ToArray(), second);
        }
        catch (Exception e) when (FileError(e)) { Report(e.Message); }
    }

    internal async Task Open(string[] paths, bool second)
    {
        if (saving || prompting) return;
        if (paths.Length is < 1 or > 2 || (second && (document == null || paths.Length != 1)))
        {
            Report("Choose one file to edit or two to compare.");
            return;
        }
        if (!second && Dirty && !await Discard()) return;
        Document? first = null;
        try
        {
            if (!second) first = new Document(paths[0]);
            var other = second || paths.Length == 2 ? new Document(paths[^1]) : null;
            if (first != null)
            {
                document?.Dispose();
                document = first;
                first = null;
                saved = document.Current;
                pattern = null;
                Query.Text = "";
                Scroll.Value = 0;
            }
            comparison?.Dispose();
            comparison = other;
            showOriginal = false;
            Refresh(second && !View.Second ? View.Start : 0);
        }
        catch (Exception e) when (FileError(e)) { Report(e.Message); }
        finally { first?.Dispose(); }
    }

    void Refresh(long offset, long count = 1)
    {
        comparing?.Cancel();
        comparing = null;
        var a = document?.Current;
        var b = Reference;
        View.SetData(a, b);
        Welcome.IsVisible = a == null;
        Inspector.IsVisible = Compare.IsEnabled = Save.IsEnabled = Go.IsEnabled = Find.IsEnabled = a != null;
        Undo.IsEnabled = document?.CanUndo == true;
        Redo.IsEnabled = document?.CanRedo == true;
        RightHeader.IsVisible = CloseCompare.IsVisible = b != null;
        Headers.ColumnDefinitions[1].Width = b == null ? new GridLength(0) : GridLength.Star;
        Legend.IsVisible = b != null;
        NextDiff.IsEnabled = PreviousDiff.IsEnabled = false;
        UpdateTitle();
        View.SelectBytes(false, offset, count);
        Report("");
        if (a != null && b != null) CompareFiles(a, b);
        Search();
        View.Focus();
    }

    void UpdateTitle()
    {
        string left = Path.GetFileName(document?.Path) ?? "";
        string right = Path.GetFileName(comparison?.Path) ?? "Original";
        Title = document == null ? Caption : (Dirty ? "* " : "") + left + (Reference == null ? "" : " ↔ " + right) + " — " + Caption;
        LeftName.Text = document == null ? "No file open" : left + (Dirty ? " *" : "");
        LeftSize.Text = document == null ? "" : $"{FormatCount(document.Current.Length)} bytes";
        RightName.Text = right;
        RightSize.Text = Reference == null ? "" : $"{FormatCount(Reference.Length)} bytes";
        ToolTip.SetTip(LeftName, document?.Path);
        ToolTip.SetTip(RightName, comparison?.Path ?? document?.Path);
    }

    async void CompareFiles(Version a, Version b)
    {
        using var job = new CancellationTokenSource();
        comparing = job;
        Report("Comparing…");
        try
        {
            bool original = showOriginal;
            var map = await Task.Run(() => Alignment.Compare(a, b, job.Token, original));
            if (job.IsCancellationRequested) return;
            View.SetAlignment(map);
            PreviousDiff.IsEnabled = NextDiff.IsEnabled = map.Changes.Count > 0;
            Report(map.Changes.Count == 0 ? "Files are identical" :
                $"Changed regions   {FormatCount(map.Changes.Count)}" + (map.Approximate ? "   •   Some ranges compared by position" : ""));
        }
        catch (Exception e) when (FileError(e) || e is OperationCanceledException or ObjectDisposedException)
        {
            if (!job.IsCancellationRequested) Report(e.Message);
        }
        finally { if (comparing == job) comparing = null; }
    }

    async Task SaveFile()
    {
        if (document == null || saving || prompting) return;
        saving = true;
        using var job = new CancellationTokenSource();
        writing = job;
        try
        {
            var target = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save edited file as…", ShowOverwritePrompt = true,
                SuggestedFileName = Path.GetFileNameWithoutExtension(document.Path) + ".modified" + Path.GetExtension(document.Path)
            });
            if (target == null) return;
            var path = target.TryGetLocalPath() ?? throw new IOException("Choose a local file.");
            Workspace.IsEnabled = false;
            Report("Saving…   Esc to cancel");
            await Task.Run(() => document.SaveAs(path, job.Token));
            saved = document.Current;
            UpdateTitle();
            Report("Saved " + path);
        }
        catch (OperationCanceledException) { Report("Save cancelled"); }
        catch (Exception e) when (FileError(e)) { Report(e.Message); }
        finally
        {
            saving = false;
            writing = null;
            Workspace.IsEnabled = true;
            View.Focus();
        }
    }

    async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (closing) return;
        if (saving || prompting) { e.Cancel = true; return; }
        if (!Dirty) return;
        e.Cancel = true;
        if (await Discard())
        {
            closing = true;
            Close();
        }
    }

    async Task<bool> Discard()
    {
        prompting = true;
        try
        {
            var cancel = new Button { Content = "Keep editing", IsCancel = true };
            var discard = new Button { Content = "Discard changes" };
            var dialog = new Window
            {
                Title = Caption, CanResize = false, SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Margin = new Thickness(22), Spacing = 18,
                    Children =
                    {
                        new TextBlock { Text = "Discard unsaved changes to this file?" },
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { cancel, discard } }
                    }
                }
            };
            cancel.Click += (_, _) => dialog.Close(false);
            discard.Click += (_, _) => dialog.Close(true);
            return await dialog.ShowDialog<bool>(this);
        }
        finally { prompting = false; }
    }

    void BuildInspector()
    {
        for (int i = 0; i < fields.Length; i++)
        {
            var type = ByteFormat.Numbers[i];
            var cell = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            var label = new TextBlock { Text = type.Name, Width = 54, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
            var field = fields[i] = new TextBox { MinWidth = 0 };
            ToolTip.SetTip(field, "Enter to overwrite • Escape to revert");
            Enter(field, () => Apply(type with { BigEndian = Endian.SelectedIndex == 1 }, field, type.Size));
            Grid.SetColumn(field, 1);
            cell.Children.Add(label);
            cell.Children.Add(field);
            Grid.SetRow(cell, i % 2);
            Grid.SetColumn(cell, i / 2);
            Numbers.Children.Add(cell);
        }
    }

    void Enter(TextBox input, Action action)
    {
        input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; action(); }
            if (e.Key == Key.Escape) { e.Handled = true; Inspect(); View.Focus(); }
        }, RoutingStrategies.Tunnel);
    }

    void Inspect()
    {
        var data = View.Active;
        BytePosition.Text = data == null ? "" : $"0x{View.Start:X8}    ·    {FormatCount(View.Count)} B";
        if (data == null) return;
        try
        {
            var bytes = data.Bytes(View.Start, 8);
            for (int i = 0; i < fields.Length; i++)
            {
                var type = ByteFormat.Numbers[i] with { BigEndian = Endian.SelectedIndex == 1 };
                fields[i].IsEnabled = bytes.Length >= type.Size;
                fields[i].IsReadOnly = View.Second;
                fields[i].Text = bytes.Length < type.Size ? "" : type.Decode(bytes);
                fields[i].CaretIndex = 0;
            }
            Edit.IsReadOnly = View.Second;
            Replace.IsEnabled = Insert.IsEnabled = !View.Second;
            Delete.IsEnabled = !View.Second && View.Count > 0;
            Edit.PlaceholderText = View.Count > PreviewLimit ? "Large selection • type replacement" : "Enter bytes";
            Edit.Text = View.Count > PreviewLimit ? "" : Format.Decode(data.Bytes(View.Start, (int)View.Count));
            Edit.CaretIndex = 0;
        }
        catch (IOException e) { Report(e.Message); }
    }

    void Apply(ByteFormat type, TextBox input, long count)
    {
        if (View.Second || !input.IsEnabled) return;
        try
        {
            var bytes = type.Encode(input.Text ?? "");
            if (bytes.Length == 0) { Report("Enter a value or use Delete to remove bytes."); return; }
            Modify(count, bytes);
        }
        catch (Exception e) when (e is FormatException or OverflowException) { Report($"Invalid {type} value"); }
    }

    void Modify(long count, byte[] bytes)
    {
        if (saving || document == null || View.Second || (count == 0 && bytes.Length == 0)) return;
        try
        {
            document.CheckSource();
            document.Replace(View.Start, count, bytes);
            if (comparison == null) showOriginal = true;
            Refresh(View.Start, Math.Max(1, bytes.Length));
        }
        catch (IOException e) { Report(e.Message); }
    }

    void History(bool redo)
    {
        if (document == null || saving) return;
        if (redo ? !document.CanRedo : !document.CanUndo) return;
        if (redo) document.Redo(); else document.Undo();
        Refresh(View.Start);
    }

    async Task Copy()
    {
        if (View.Active == null || View.Count == 0 || Clipboard == null) return;
        if (View.Count > 1024 * 1024) { Report("Select at most 1 MiB to copy."); return; }
        try
        {
            var bytes = View.Active.Bytes(View.Start, (int)View.Count);
            await Clipboard.SetTextAsync(ByteFormat.Text[View.IsAscii ? 1 : 0].Decode(bytes));
            Report($"Copied {FormatCount(bytes.Length)} bytes");
        }
        catch (Exception e) { Report(e.Message); }
    }

    void GoTo()
    {
        if (View.Active == null) return;
        string text = Address.Text?.Trim() ?? "";
        bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!long.TryParse(hex ? text[2..] : text, hex ? NumberStyles.HexNumber : NumberStyles.None,
            CultureInfo.InvariantCulture, out var offset) || offset < 0 || offset >= View.Active.Length)
        {
            Report("Enter an offset within the active file, in decimal or 0x…");
            return;
        }
        View.SelectBytes(View.Second, offset);
        View.Focus();
    }

    void Difference(int step)
    {
        var map = View.Map;
        if (map.Changes.Count == 0) return;
        long cell = map.Cell(View.Start, View.Second);
        try
        {
            var (target, number) = map.Changes.Jump(cell, step);
            bool second = map.Offset(target, false) < 0;
            View.SelectBytes(second, map.Offset(target, second));
            View.Focus();
            Report(map.Changes.Count == 1 ? "Only one changed region" : $"Change   {FormatCount(number)} / {FormatCount(map.Changes.Count)}");
        }
        catch (IOException e) { Report(e.Message); }
    }

    void FindBytes()
    {
        try
        {
            var bytes = ((ByteFormat)SearchType.SelectedItem!).Encode(Query.Text ?? "");
            pattern = bytes.Length == 0 ? null : bytes;
            Search(true);
        }
        catch (Exception e) when (e is FormatException or OverflowException) { Report($"Invalid {SearchType.SelectedItem} query"); }
    }

    async void Search(bool jump = false)
    {
        searching?.Cancel();
        searching = null;
        hitA = hitB = 0;
        hitsA = hitsB = null;
        View.SetHits(null, null);
        UpdateHits();
        if (document == null || pattern == null)
        {
            if (jump) Report("Search cleared");
            return;
        }
        var a = document.Current;
        var b = Reference;
        var needle = pattern;
        using var job = new CancellationTokenSource();
        searching = job;
        Report("Searching…");
        try
        {
            var result = await Task.Run(() => (new Hits(a, needle, job.Token), b == null ? null : new Hits(b, needle, job.Token)));
            if (job.IsCancellationRequested) return;
            (hitsA, hitsB) = result;
            View.SetHits(hitsA, hitsB);
            UpdateHits();
            Report($"Matches   {hitsA.Count:N0}" + (hitsB == null ? "" : $"   /   {hitsB.Count:N0}"));
            if (jump && Next.IsEnabled) Navigate(1);
        }
        catch (Exception e) when (FileError(e) || e is OperationCanceledException or ObjectDisposedException)
        {
            if (!job.IsCancellationRequested) Report(e.Message);
        }
        finally { if (searching == job) searching = null; }
    }

    void UpdateHits()
    {
        HitA.IsVisible = TotalA.IsVisible = hitsA != null;
        HitB.IsVisible = TotalB.IsVisible = hitsB != null;
        HitA.Text = hitA.ToString();
        HitB.Text = hitB.ToString();
        TotalA.Text = $"/ {hitsA?.Count:N0}";
        TotalB.Text = $"/ {hitsB?.Count:N0}";
        Next.IsEnabled = Prev.IsEnabled = hitsA?.Count > 0 || hitsB?.Count > 0;
    }

    void Navigate(int step, bool rightOnly = false)
    {
        if (!Next.IsEnabled) return;
        static long Cycle(long i, long total) => i < 0 ? total : i > total ? 0 : i;
        if (rightOnly || hitsA?.Count == 0)
        {
            if (hitsB?.Count is not > 0) return;
            hitB = Cycle(hitB + step, hitsB.Count);
            ShowHit(true);
        }
        else
        {
            hitA = Cycle(hitA + step, hitsA?.Count ?? 0);
            hitB = Math.Min(hitA, hitsB?.Count ?? 0);
            ShowHit(false);
        }
    }

    void Jump(bool second, string? text)
    {
        var hits = second ? hitsB : hitsA;
        if (hits == null || !long.TryParse(text, out long index) || index < 0 || index > hits.Count)
        {
            Report("Hit number outside search results");
            return;
        }
        if (second) hitB = index;
        else
        {
            hitA = index;
            hitB = Math.Min(hitA, hitsB?.Count ?? 0);
        }
        ShowHit(second);
    }

    void ShowHit(bool second)
    {
        var hits = second ? hitsB : hitsA;
        if (hits == null) return;
        try
        {
            UpdateHits();
            long index = second ? hitB : hitA;
            View.SelectBytes(second, hits.Offset(index), index == 0 ? 1 : hits.Width);
            View.Focus();
        }
        catch (IOException e) { Report(e.Message); }
    }

    async void Shortcut(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (saving) writing?.Cancel();
            else if (searching != null || comparing != null)
            {
                comparing?.Cancel();
                searching?.Cancel();
                Report("Cancelled");
            }
            return;
        }
        if (saving || prompting) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        int step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1;
        switch (e.Key)
        {
            case Key.F1: e.Handled = true; await ShowHelp(); break;
            case Key.F3: Navigate(step); break;
            case Key.F7: Difference(step); break;
            case Key.O when ctrl: e.Handled = true; await Pick(false); break;
            case Key.S when ctrl: e.Handled = true; await SaveFile(); break;
            case Key.F when ctrl: Query.Focus(); Query.SelectAll(); break;
            case Key.G when ctrl: Address.Focus(); Address.SelectAll(); break;
            case Key.Z when ctrl && View.IsFocused: History(step < 0); break;
            case Key.Y when ctrl && View.IsFocused: History(true); break;
            case Key.C when ctrl && View.IsFocused: e.Handled = true; await Copy(); break;
            case Key.Delete when View.IsFocused: Modify(View.Count, []); break;
            case Key.Up or Key.Down when ctrl && View.IsFocused: Navigate(e.Key == Key.Up ? -1 : 1, View.Second); break;
            default: return;
        }
        e.Handled = true;
    }

    async Task ShowHelp()
    {
        var dialog = new Window
        {
            Title = Caption, Width = 530, Height = 450, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer
            {
                Content = new TextBlock
                {
                    Margin = new Thickness(22), TextWrapping = TextWrapping.Wrap, LineHeight = 22,
                    Text = """
                        Ctrl+O opens one or two files. Drop a second file to compare.
                        Ctrl+S writes the edited version to a file you choose.

                        Drag in hex or ASCII to select. Shift+arrows extends the selection. Ctrl+C copies hex or UTF-8 according to the column you clicked. Ctrl+G jumps to a decimal or 0x offset.

                        Type a replacement and press Enter. Insert adds bytes before the selection. Delete removes it. Numeric fields overwrite a fixed number of bytes. Escape cancels a field edit. Use Ctrl+Z and Ctrl+Y in the grid to undo and redo.

                        Ctrl+F finds text, hex or numbers. F3 and Shift+F3 cycle through matches. Enter a hit number in either header. Hit 0 goes to the start. Ctrl+Up/Down in the right pane cycles only its hits. An empty query clears the search.

                        F7 and Shift+F7 cycle through the starts of changed regions. Dots mark gaps. Escape stops a search or comparison.

                        The editor uses matching blocks to align the files after insertions and deletions. In ranges with too many differences to align, it compares bytes by position.
                        """
                }
            }
        };
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        await dialog.ShowDialog(this);
    }
}
