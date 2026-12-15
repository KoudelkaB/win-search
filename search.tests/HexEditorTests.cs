using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Headless.XUnit;
using HexEditor;
using Xunit;

namespace search.Tests;

public sealed class HexEditorTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("hex-test-").FullName;

    string FileWith(string name, params byte[] bytes)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void HistoryAndSavePreserveOriginalAcrossPieces()
    {
        var source = FileWith("input", 1, 2, 3, 4, 5);
        var target = FileWith("output", 10);
        using var doc = new Document(source);
        doc.Replace(1, 2, [7, 8, 9]);
        doc.Replace(2, 3, [0]);
        Assert.Equal(new byte[] { 1, 7, 0, 5 }, doc.Current.Bytes(0, 99));
        doc.Undo();
        Assert.Equal(new byte[] { 7, 8, 9, 4 }, doc.Current.Bytes(1, 4));
        doc.Redo();
        Assert.Throws<OperationCanceledException>(() => doc.SaveAs(target, new CancellationToken(true)));
        Assert.Equal(new byte[] { 10 }, File.ReadAllBytes(target));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        doc.SaveAs(target, TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 1, 7, 0, 5 }, File.ReadAllBytes(target));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, File.ReadAllBytes(source));
        doc.Undo();
        doc.Replace(0, doc.Current.Length, []);
        Assert.False(doc.CanRedo);
        Assert.Equal(0, doc.Current.Length);
        doc.Replace(0, 0, [42]);
        Assert.Equal(new byte[] { 42 }, doc.Current.Bytes(0, 1));
    }

    [Fact]
    public void SparseFileUsesLongOffsets()
    {
        var path = FileWith("sparse");
        const long end = (long)uint.MaxValue + 123;
        using (var stream = File.OpenWrite(path))
        {
            stream.Position = end;
            stream.WriteByte(64);
        }
        using var doc = new Document(path);
        doc.Replace(end, 0, [23, 24]);
        Assert.Equal(new byte[] { 0, 23, 24, 64 }, doc.Current.Bytes(end - 1, 4));
        Assert.Equal(end + 3, doc.Current.Length);
        doc.Replace(1, 1, [9]);
        var map = Alignment.Compare(doc.Current, doc.Original, TestContext.Current.CancellationToken, againstOriginal: true);
        Assert.Equal(new long[] { 1, end }, map.Changes);
        Assert.Equal(end, map.Offset(end + 2, true));
    }

    [Fact]
    public void OverlappingHitsStraddleBlocksAndIncludeStart()
    {
        const int boundary = 65536;
        byte[] data = new byte[boundary + 4];
        Array.Fill(data, (byte)1, boundary - 1, 3);
        using var doc = new Document(FileWith("hits", data));
        var hits = new Hits(doc.Current, [1, 1], TestContext.Current.CancellationToken);
        Assert.Equal(2, hits.Count);
        Assert.Equal(0, hits.Offset(0));
        Assert.Equal(boundary - 1, hits.Offset(1));
        Assert.Equal(boundary, hits.Offset(2));
        Assert.False(hits.Contains(boundary - 2));
        Assert.True(hits.Contains(boundary + 1));
        Assert.False(hits.Contains(boundary + 2));
        var zeros = new Hits(doc.Current, [0], TestContext.Current.CancellationToken);
        Assert.Equal(data.Length - 3, zeros.Count);
        Assert.Equal(data.Length - 1, zeros.Offset(zeros.Count));
    }

    [Theory]
    [InlineData("Int8", "128")]
    [InlineData("UInt32", "-1")]
    [InlineData("Int16", "1.5")]
    [InlineData("Float32", "1e39")]
    [InlineData("Float64", "1e-400")]
    [InlineData("Hex", "0xFF")]
    [InlineData("Hex", "0AB")]
    public void InvalidInputCannotWrap(string name, string input)
    {
        var format = ByteFormat.All.First(f => f.Name == name);
        Assert.True(Record.Exception(() => format.Encode(input)) is FormatException or OverflowException);
    }

    [Fact]
    public void TypedSearchAndEditingUseTheSameByteOrder()
    {
        Assert.Equal(new byte[] { 65, 0, 61, 216, 0, 222 }, ByteFormat.Text[2].Encode("A😀"));
        Assert.Equal(new byte[] { 0, 255, 161 }, ByteFormat.Text[0].Encode("00 FF\na1"));
        Assert.Equal(new byte[] { 0, 128 }, new ByteFormat("Int16", 2).Encode("-32768"));
        Assert.Equal(new byte[] { 128, 0 }, new ByteFormat("Int16", 2, true).Encode("-32768"));
        foreach (var type in ByteFormat.All.Where(f => f.Size > 0))
            Assert.Equal("42", type.Decode(type.Encode("42")));
    }

    [Fact]
    public void DiffAlignsInteriorGapsAndChanges()
    {
        using var a = new Document(FileWith("a", 0, 1, 2, 3, 4, 5, 6, 7, 8));
        using var b = new Document(FileWith("b", 0, 7, 1, 2, 3, 9, 5, 6, 8));
        var map = Alignment.Compare(a.Current, b.Current, TestContext.Current.CancellationToken);
        Assert.False(map.Approximate);
        Assert.Equal(10, map.Length);
        Assert.Equal(-1, map.Offset(1, false));
        Assert.Equal(-1, map.Offset(8, true));
        Assert.Equal(new long[] { 1, 5, 8 }, map.Changes);
    }

    [Fact]
    public void DiffMapsEveryByteOnceInBothDirections()
    {
        using var a = new Document(FileWith("a"));
        using var b = new Document(FileWith("b"));
        var random = new Random(12);
        byte[] Sample() => Enumerable.Range(0, random.Next(40)).Select(_ => (byte)random.Next(5)).ToArray();
        for (int i = 0; i < 250; i++)
        {
            a.Replace(0, a.Current.Length, Sample());
            b.Replace(0, b.Current.Length, Sample());
            var map = Alignment.Compare(a.Current, b.Current, TestContext.Current.CancellationToken);
            foreach (bool second in new[] { false, true })
            {
                long n = 0;
                for (long cell = 0; cell < map.Length; cell++)
                {
                    long offset = map.Offset(cell, second);
                    if (offset == -1) continue;
                    Assert.Equal(n++, offset);
                    Assert.Equal(cell, map.Cell(offset, second));
                }
                Assert.Equal((second ? b : a).Current.Length, n);
            }
        }
    }

    [AvaloniaFact]
    public async Task FirstEditComparesWithOriginalAndRightPaneIsReadOnly()
    {
        var editor = new EditorWindow([]);
        editor.Show();
        try
        {
            await editor.Open([FileWith("a b", 1, 2)], false);
            var view = editor.FindControl<HexView>("View");
            var edit = editor.FindControl<TextBox>("Edit");
            void Click(string name) => editor.FindControl<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("01", edit.Text);
            edit.Text = "AB CD";
            Click("Replace");
            Assert.Equal("AB CD", edit.Text);
            Assert.Contains("Original", editor.Title);
            view.SelectBytes(true, 0);
            Assert.Equal("01", edit.Text);
            Assert.True(edit.IsReadOnly);
            Assert.False(editor.FindControl<Button>("Delete").IsEnabled);
            Click("Undo");
            Assert.Equal("01", edit.Text);
            Assert.DoesNotContain("*", editor.Title);
        }
        finally { editor.Close(); }
    }
}
