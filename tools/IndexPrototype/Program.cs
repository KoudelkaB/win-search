using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using IndexPrototype;
using search.Models;

CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("cs-CZ");
bool pages = args.FirstOrDefault() == "--pages";
bool live = args.FirstOrDefault() == "--pages-live";
bool scattered = args.FirstOrDefault() == "--mft-scattered";
bool mft = scattered || args.FirstOrDefault() == "--mft";
if (pages || live || mft) args = args[1..];
if (args.Length > 2 || args.Any(s => !int.TryParse(s, out int n) || n < 1))
{
    Console.Error.WriteLine("Usage: IndexPrototype [--pages|--pages-live|--mft|--mft-scattered] [folders] [rounds]");
    return 2;
}

int folders = args.Length > 0 ? int.Parse(args[0]) : 200_000;
int rounds = args.Length > 1 ? int.Parse(args[1]) : 7;
Console.WriteLine($".NET {Environment.Version}, {Environment.ProcessorCount} CPUs, {CultureInfo.CurrentCulture}");
if (live)
{
    RunLive(new Corpus(folders, asciiLeaves: true), rounds);
    return 0;
}
if (mft)
{
    MftBenchmark.Run(Math.Min(folders, 5000), 1, false, scattered);
    MftBenchmark.Run(folders, rounds, true, scattered);
    return 0;
}
Console.WriteLine("Synthetic parent-first UTF-8 snapshot, 24 files per folder. Times in ms, memory in MiB.");
Action<Corpus, int, bool> benchmark = pages ? RunPages : Run;
benchmark(new Corpus(Math.Min(folders, 6000)), 1, true);
benchmark(new Corpus(folders), rounds, false);
return 0;

static long LiveBytes()
{
    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    return GC.GetTotalMemory(false);
}

static void RunLive(Corpus source, int rounds)
{
    const double mib = 1048576d;
    var before = LiveBytes();
    var watch = Stopwatch.StartNew();
    var index = PageIndex.Build(source, linkAfterSeal: true);
    watch.Stop();
    Console.WriteLine($"{source.Count:N0} rows, build {watch.Elapsed.TotalMilliseconds:F1} ms, index {(LiveBytes() - before) / mib:F1} MiB");
    var filter = new NodeFilter("");
    var path = Path.Join(Corpus.Root, "live.txt");
    var times = new double[rounds];
    List<INode> window = null;
    long start = 0;
    for (int i = 0; i <= rounds; i++)
    {
        var node = FileNode.Create(path, new NodeMetadataSnapshot(false, (ulong)i, DateTime.MaxValue.AddTicks(-i)));
        index[path] = node;
        watch.Restart();
        if (!index.TryPackedWindow(filter, static (a, b) => b.LastChangeTime.CompareTo(a.LastChangeTime),
            "+LastChangeTime", SearchModel.MaterializedWindowLimit, static () => false, out window, out _)
            || !ReferenceEquals(window[0], node)) throw new Exception("Stale grid after a file update");
        watch.Stop();
        if (i > 0) times[i - 1] = watch.Elapsed.TotalMilliseconds;
        else
        {
            Console.WriteLine($"With first window {(LiveBytes() - before) / mib:F1} MiB");
            start = GC.GetTotalAllocatedBytes(true);
        }
    }
    var allocated = GC.GetTotalAllocatedBytes(true) - start;
    Array.Sort(times);
    Console.WriteLine($"{rounds} refreshes, median {times[rounds / 2]:F1} ms, allocated {allocated / mib / rounds:F2} MiB/refresh, retained {(LiveBytes() - before) / mib:F1} MiB");
    GC.KeepAlive(window);
    GC.KeepAlive(index);
    GC.KeepAlive(source);
}

[MethodImpl(MethodImplOptions.NoInlining)]
static T Build<T>(string label, Func<T> factory, bool report, Action<T> retire = null)
{
    var before = LiveBytes();
    var start = Stopwatch.GetTimestamp();
    var index = factory();
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    var one = LiveBytes();
    if (report)
    {
        start = Stopwatch.GetTimestamp();
        var replacement = factory();
        double reloadMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var both = LiveBytes();
        Console.WriteLine($"{label,-11} build {ms,8:F1}   second {reloadMs,8:F1}   one {(one-before)/1048576d,7:F1}   both {(both-before)/1048576d,7:F1}");
        retire?.Invoke(replacement);
        GC.KeepAlive(replacement);
    }
    return index;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void RunPages(Corpus source, int rounds, bool warmup)
{
    int limit = Math.Min(source.Count, SearchModel.MaterializedWindowLimit);
    if (!warmup) Console.WriteLine($"{source.Count:N0} nodes, production pages with {limit:N0} rows including reserve");
    var objects = Build("FileNode", () => new ObjectIndex(source), !warmup);
    var index = Build("Pages", () => PageIndex.Build(source), !warmup);
    foreach (var (label, term) in new[] { ("date", ""), ("folder", ""), ("name+date", "FILE-010"),
        ("parent+date", "SLOŽKA-9e3779b1" + new string(PathText.Sep, 2)) })
    {
        var filter = new NodeFilter(term);
        Comparison<INode> compare = label == "folder" ? NodePath.ByFolderThenName.Compare
            : (a, b) => b.LastChangeTime.CompareTo(a.LastChangeTime);
        Func<INode, ulong> key = label == "folder" ? null : n => ulong.MaxValue - (ulong)n.LastChangeTime.Ticks;
        INode[] Baseline() => SearchModel.SelectTop(filter.MatchesAll
            ? objects.Rows : objects.Files.FilterSnapshot(filter.Matches, null), compare, limit, null, key).ToArray();
        INode[] Pages()
        {
            if (!index.TryPackedWindow(filter, compare, label == "folder" ? "+Folder" : "+LastChangeTime",
                limit, static () => false, out var rows, out _))
                throw new Exception("Packed storage was bypassed");
            return rows.ToArray();
        }
        var expected = Baseline();
        var actual = Pages();
        if (expected.Length != actual.Length) throw new Exception("Wrong window size");
        for (int i = 0; i < actual.Length; i++)
        {
            var a = expected[i];
            var b = actual[i];
            if (a.FullName != b.FullName || a.Count != b.Count || NodePath.KeyHashCode(a) != NodePath.KeyHashCode(b)
                || NodeMetadataSnapshot.From(a) != NodeMetadataSnapshot.From(b) || !ReferenceEquals(index[a.FullName], b))
                throw new Exception($"Wrong {label} result at {i}: {a.FullName} / {b.FullName}");
        }
        Pair(label, () => Bind(Baseline()), () => Bind(Pages()), rounds, warmup);
        GC.KeepAlive(actual); // The current grid stays visible during a refresh.
    }
    GC.KeepAlive(source);
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void Run(Corpus source, int rounds, bool warmup)
{
    int limit = Math.Min(source.Count, SearchModel.MaterializedWindowLimit);
    if (!warmup) Console.WriteLine($"{source.Count:N0} nodes, {limit:N0} published including reserve");
    var objects = Build("FileNode", () => new ObjectIndex(source), !warmup);
    var selection = new SelectionProbe();
    var packed = Build("Packed", () => new PackedIndex(source), !warmup, selection.Capture);
    if (!warmup)
    {
        long retained = LiveBytes();
        selection.DropView();
        long released = retained - LiveBytes();
        selection.CheckReleased(packed);
        Console.WriteLine($"Released {released/1048576d:F1} MiB by detaching the last selected row.");
    }
    LiveBytes();

    // A hit and a miss for each sampled path, prepared outside timed code.
    var random = new Random(4217);
    var probes = Enumerable.Range(0, Math.Min(source.Count, 10_000))
        .Select(j => source.Count <= 10_000 || j < 26 ? j : random.Next(source.Count))
        .SelectMany(id => new[] { (id, path: objects.Rows[id].FullName), (id: -1, path: objects.Rows[id].FullName + "!") })
        .ToArray();
    int LookupObjects()
    {
        int found = 0;
        foreach (var (id, path) in probes)
        {
            bool hit = objects.Paths.TryGetValue(path, out var node);
            if (hit != (id >= 0) || hit && !ReferenceEquals(node, objects.Rows[id])) throw new Exception($"Object lookup {path}");
            if (hit) found++;
        }
        return found;
    }
    int LookupPacked()
    {
        int found = 0;
        foreach (var (id, path) in probes)
        {
            int actual = packed.Find(path);
            if (actual != id) throw new Exception($"Packed lookup {path}: {actual} instead of {id}");
            if (actual >= 0) found++;
        }
        return found;
    }
    LookupObjects();
    LookupPacked();
    Pair("lookup", LookupObjects, LookupPacked, rounds, warmup);

    foreach (bool ancestors in new[] { false, true })
    {
        string needle = ancestors ? "SLOŽKA-9e3779b1" : "FILE-010";
        var filter = new NodeFilter(needle + (ancestors ? new string(PathText.Sep, 2) : ""));
        List<INode> Normal() => objects.Files.FilterSnapshot(filter.Matches, null);
        List<int> Dense() => packed.Filter(needle, ancestors);
        var expected = new HashSet<INode>(Normal(), ReferenceEqualityComparer.Instance);
        foreach (int i in Dense())
            if (!expected.Remove(objects.Rows[i])) throw new Exception($"Unexpected filter hit {i}");
        if (expected.Count != 0) throw new Exception($"Missing {expected.Count} filter results");
        Pair(ancestors ? "ancestor" : "name", Normal, Dense, rounds, warmup);
    }

    foreach (bool folder in new[] { false, true })
    {
        var label = folder ? "folder" : "date";
        var ids = packed.Window(folder, limit);
        var control = objects.Window(folder, limit);
        void Verify(INode[] rows)
        {
            if (ids.Length != limit || control.Length != limit) throw new Exception("Wrong window size");
            for (int j = 0; j < limit; j++)
            {
                var a = control[j];
                var b = rows[j];
                if (!ReferenceEquals(objects.Rows[ids[j]], a) || a.FullName != b.FullName ||
                    a.Folder != b.Folder || a.Name != b.Name || a.Count != b.Count ||
                    a.PathParent?.FullName != b.PathParent?.FullName ||
                    NodeMetadataSnapshot.From(a) != NodeMetadataSnapshot.From(b) ||
                    NodePath.KeyHashCode(a) != NodePath.KeyHashCode(b))
                    throw new Exception($"Wrong {label} result at {j}: {a.FullName} / {b.FullName}");
            }
        }
        Verify(packed.Detach(ids));
        Verify(packed.View(ids));
        // Include the INode[] boundary and reading the first screen's text.
        Pair(label + "+view", () => Bind(objects.Window(folder, limit)),
            () => Bind(packed.View(packed.Window(folder, limit))), rounds, warmup);
        if (!warmup)
        {
            PageCost("view", packed.View, ids);
            PageCost("detached", packed.Detach, ids);
        }
    }
    GC.KeepAlive(source);
    if (!warmup) Console.WriteLine("Verified lookup hits/misses, filter membership, order, paths, metadata, counts and hashes.");
}

[MethodImpl(MethodImplOptions.NoInlining)]
static int Bind(INode[] rows)
{
    int total = 0;
    foreach (var row in rows.AsSpan(0, Math.Min(rows.Length, 100)))
        total += row.Name.Length + row.Folder.Length;
    return total;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void PageCost(string label, Func<int[], INode[]> publish, int[] ids)
{
    var before = LiveBytes();
    var start = Stopwatch.GetTimestamp();
    var rows = publish(ids);
    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    var size = LiveBytes() - before;
    Console.WriteLine($"  {label} packed conversion alone {ms:F1} ms, retained {size/1048576d:F1} MiB");
    GC.KeepAlive(rows);
}

static (double Ms, double Allocated) Measure<T>(Func<T> operation)
{
    long bytes = GC.GetTotalAllocatedBytes();
    long start = Stopwatch.GetTimestamp();
    var result = operation();
    var duration = Stopwatch.GetElapsedTime(start);
    var allocated = GC.GetTotalAllocatedBytes() - bytes;
    GC.KeepAlive(result);
    return (duration.TotalMilliseconds, allocated / 1048576d);
}

static void Pair<T, U>(string name, Func<T> original, Func<U> packed, int rounds, bool warmup)
{
    var first = new (double Ms, double Allocated)[rounds];
    var other = new (double Ms, double Allocated)[rounds];
    LiveBytes();
    for (int i = 0; i < rounds; i++)
    {
        if (i % 2 == 0) first[i] = Measure(original);
        other[i] = Measure(packed);
        if (i % 2 != 0) first[i] = Measure(original);
    }
    static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[sorted.Length / 2] + sorted[(sorted.Length - 1) / 2]) / 2;
    }
    if (!warmup)
        Console.WriteLine($"{name,-11} FileNode {Median(first.Select(x => x.Ms)),7:F1}   Packed {Median(other.Select(x => x.Ms)),7:F1}   allocated {Median(first.Select(x => x.Allocated)),6:F1} / {Median(other.Select(x => x.Allocated)),6:F1}");
}

// Keep the selection across a simulated index replacement. The old index
// must die once the only remaining selection is an independent FileNode.
sealed class SelectionProbe
{
    WeakReference previous;
    INode row, saved;

    public void Capture(PackedIndex index)
    {
        previous = new WeakReference(index);
        row = index.View([2])[0];
        saved = index.Detach([2])[0];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void DropView()
    {
        if (!previous.IsAlive || row.FullName != saved.FullName)
            throw new Exception("Invalid live selection");
        row = null;
    }

    public void CheckReleased(PackedIndex current)
    {
        if (previous.IsAlive || current.Find(saved.FullName) != 2)
            throw new Exception("Retired index survived or selection could not be restored");
    }
}
