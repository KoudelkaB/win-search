using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using search.Models;
using Xunit;

namespace search.Tests
{
    /// <summary>The search box: text looked for inside the files of the results</summary>
    public class ContentSearchUiTests
    {
        [AvaloniaFact]
        public async Task EnterSearchesTheFilesAndHandsTheKeyboardToTheResults()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;
            var show = scene.Find<Button>("showInFilesButton");
            Assert.False(show.IsEnabled);

            await Search(scene, "content");

            Assert.True(scene.Grid.IsKeyboardFocusWithin);
            Assert.True(model.FoundIn(scene.FileNode));
            Assert.False(model.FoundIn(scene.OtherNode));
            Assert.Null(model.FoundIn(scene.FolderNode));
            scene.Settle();
            Assert.True(show.IsEnabled);
        }

        [AvaloniaFact]
        public async Task SelectSequencesPickTheRowsByTheirSearchResult()
        {
            using var scene = await UiScene.Open();
            await Search(scene, "content");

            scene.Keys(Key.S, Key.G);
            Assert.Same(scene.FileNode, Assert.Single(scene.Selected));

            scene.Keys(Key.S, Key.R);
            Assert.Same(scene.OtherNode, Assert.Single(scene.Selected));

            scene.Keys(Key.S, Key.B);
            Assert.Same(scene.FolderNode, Assert.Single(scene.Selected));
        }

        [AvaloniaFact]
        public async Task TheMenuOffersTheFoundFilesOnlyAfterASearch()
        {
            using var scene = await UiScene.Open();
            await Search(scene, "content");

            scene.ClickRow(scene.OtherNode, button: MouseButton.Right);
            scene.Choose(scene.Grid.ContextMenu, L.Text("SelectFound"));

            Assert.Same(scene.FileNode, Assert.Single(scene.Selected));
        }

        [AvaloniaFact]
        public async Task CaseMattersUnlessTheBoxIsChecked()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;

            await Search(scene, "CONTENT", found: false);
            Assert.False(model.FoundIn(scene.FileNode));

            scene.Click(scene.Find<CheckBox>("caseInsensitive"));
            Assert.True(scene.Find<CheckBox>("caseInsensitive").IsChecked);
            Assert.Null(model.FoundIn(scene.FileNode));
            await Search(scene, "CONTENT");
            Assert.True(model.FoundIn(scene.FileNode));
        }

        [AvaloniaFact]
        public async Task TypingOnInTheSearchBoxDropsTheOldResult()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;
            await Search(scene, "content");

            scene.Click(scene.Find<AutoCompleteTextBox>("findTextBox"));
            scene.Keys(Key.Back);

            await scene.Until(() => !model.HasFound && model.FoundIn(scene.FileNode) == null);
            scene.Settle();
            Assert.False(scene.Find<Button>("showInFilesButton").IsEnabled);
        }

        [AvaloniaFact]
        public async Task EnterOnAFilterSuggestionSearchesTheNewResults()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;
            var filter = scene.Find<AutoCompleteTextBox>("filterTextBox");
            var missing = "absent-" + System.Guid.NewGuid().ToString("N");
            filter.SuggestionList = () => new[] { missing };
            scene.Find<AutoCompleteTextBox>("findTextBox").Text = "content";
            scene.Click(filter);
            scene.Keys(Key.Down);
            Assert.True(filter.IsListOpen);

            scene.Keys(Key.Enter);
            await scene.Until(() => model.LastFind != null && !model.Searching && model.Items.Count == 0);

            Assert.Equal(missing, filter.Text);
            Assert.False(model.HasFound);
            Assert.Null(model.FoundIn(scene.FileNode));
        }

        [AvaloniaFact]
        public async Task ReplacingSearchTextWithoutAKeyPressClearsTheOldResults()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;
            await Search(scene, "content");

            scene.Find<AutoCompleteTextBox>("findTextBox").Text = "other";
            scene.Settle();

            Assert.Null(model.LastFind);
            Assert.False(model.HasFound);
            Assert.Null(model.FoundIn(scene.FileNode));
        }

        [AvaloniaFact]
        public async Task ChangingTextEncodingClearsMarksEvenWhenTheTextStaysTheSame()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;
            await Search(scene, "content");

            scene.Find<ComboBox>("encodingComboBox").SelectedIndex = 1;
            scene.Settle();

            Assert.Equal("content", scene.Find<AutoCompleteTextBox>("findTextBox").Text);
            Assert.Null(model.LastFind);
            Assert.False(model.HasFound);
            Assert.Null(model.FoundIn(scene.FileNode));
        }

        [AvaloniaFact]
        public async Task InvalidHexClearsTheOldResultsWithoutStartingProgress()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;
            await model.Find("content");
            Assert.True(model.HasFound);

            var started = false;
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(model.Searching) && model.Searching) started = true;
            };
            await model.Find("XX", encoding: "HEX");

            Assert.Equal(L.Format("StatusSearchFailed", L.Text("InvalidHex")), model.Status);
            Assert.False(started);
            Assert.False(model.Searching);
            Assert.False(model.HasFound);
            Assert.Null(model.FoundIn(scene.FileNode));
            Assert.Null(model.LastFind);
        }

        [AvaloniaFact]
        public async Task SupersededSearchCannotPublishOverANewerQuery()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;
            var first = model.Find("content");
            var second = model.Find("other");
            await Task.WhenAll(first, second);

            Assert.False(model.Searching);
            Assert.Equal("other", model.LastFind.Text);
            Assert.False(model.FoundIn(scene.FileNode));
            Assert.True(model.FoundIn(scene.OtherNode));
            Assert.Same(scene.OtherNode, Assert.Single(model.FoundFiles()));
        }

        [AvaloniaFact]
        public async Task ClearingASearchWithNoFilesAlsoClearsTheQuery()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;
            model.Items.Clear();
            await model.Find("empty");
            Assert.False(model.Searching);
            Assert.NotNull(model.LastFind);

            await model.Find();
            Assert.Null(model.LastFind);
            Assert.False(model.HasFound);
        }

        [AvaloniaFact]
        public async Task SearchReportsMatchesMissesAndUnreadableFilesSeparately()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;
            var missing = new FileNode(System.IO.Path.Combine(scene.Root, "gone.txt"));
            model.Items.Add(missing);

            await model.Find("content");

            Assert.True(model.FoundIn(scene.FileNode));
            Assert.False(model.FoundIn(scene.OtherNode));
            Assert.Null(model.FoundIn(missing));
            Assert.Contains("1/1/1", model.Status);
            Assert.Same(scene.FileNode, Assert.Single(model.FoundFiles()));
        }

        [AvaloniaFact]
        public async Task SwitchingTheEncodingRewritesTheTypedTextAndBack()
        {
            using var scene = await UiScene.Open();
            var find = scene.Find<AutoCompleteTextBox>("findTextBox");
            var encoding = scene.Find<ComboBox>("encodingComboBox");
            scene.Click(find);
            scene.Type("AB");

            encoding.SelectedIndex = 2;
            scene.Settle();
            Assert.Equal("4142", new string(find.Text.Where(char.IsLetterOrDigit).ToArray()));

            encoding.SelectedIndex = 0;
            scene.Settle();
            Assert.Equal("AB", find.Text);
        }

        [AvaloniaFact]
        public async Task HexBytesFindTheSameFile()
        {
            using var scene = await UiScene.Open();
            var model = (SearchModel)scene.Window.DataContext;
            var find = scene.Find<AutoCompleteTextBox>("findTextBox");
            scene.Click(find);
            scene.Type("content");
            scene.Find<ComboBox>("encodingComboBox").SelectedIndex = 2;
            scene.Settle();
            Assert.NotEqual("content", find.Text);

            scene.Click(find);
            scene.Keys(Key.Enter);

            await scene.Until(() => model.HasFound && !model.Searching);
            Assert.True(model.FoundIn(scene.FileNode));
            Assert.False(model.FoundIn(scene.OtherNode));
            scene.Click(scene.Find<CheckBox>("caseInsensitive"));
            Assert.True(model.HasFound); // HEX ignores case settings
        }

        static async Task Search(UiScene scene, string text, bool found = true)
        {
            var model = (SearchModel)scene.Window.DataContext;
            scene.Click(scene.Find<AutoCompleteTextBox>("findTextBox"));
            scene.Retype(text);
            scene.Keys(Key.Enter);
            //Finished - its last refresh of the rows would close a menu opened too soon - and
            //every file has its answer; the folder never gets one
            await scene.Until(() => model.FoundIn(scene.FileNode) != null && model.FoundIn(scene.OtherNode) != null
                && !model.Searching && model.HasFound == found);
        }
    }
}
