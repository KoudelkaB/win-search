using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using System.Buffers;

namespace search.Models
{
    internal readonly record struct DriveScanRequestBatch(
        int Total,
        IReadOnlyDictionary<DriveScanReason, int> Reasons)
    {
        public string Summary => string.Join(", ", Reasons
            .OrderBy(pair => pair.Key)
            .Select(pair => $"{pair.Key}={pair.Value}"));
    }

    /// <summary>
    /// Coalesces scan requests arriving before or during one full-drive snapshot. Completing
    /// a captured batch consumes only those requests; anything arriving while the scan runs
    /// remains pending and causes exactly one authoritative rerun with all reasons preserved.
    /// </summary>
    internal sealed class DriveScanRequestAccumulator
    {
        readonly object gate = new();
        readonly Dictionary<DriveScanReason, int> reasons = new();
        int total;

        /// <returns>True only for the request that must start the per-drive worker.</returns>
        public bool Add(DriveScanReason reason)
        {
            lock (gate)
            {
                var start = total == 0;
                total++;
                reasons[reason] = reasons.TryGetValue(reason, out var count) ? count + 1 : 1;
                return start;
            }
        }

        public DriveScanRequestBatch Snapshot()
        {
            lock (gate)
                return new DriveScanRequestBatch(total,
                    new Dictionary<DriveScanReason, int>(reasons));
        }

        /// <returns>True when no request arrived after the supplied snapshot.</returns>
        public bool Complete(DriveScanRequestBatch batch)
        {
            lock (gate)
            {
                total -= batch.Total;
                foreach (var pair in batch.Reasons)
                {
                    if (!reasons.TryGetValue(pair.Key, out var count)) continue;
                    count -= pair.Value;
                    if (count <= 0) reasons.Remove(pair.Key);
                    else reasons[pair.Key] = count;
                }
                return total == 0;
            }
        }
    }

    /// <summary>
    /// The deletes of one change batch, waiting to be applied together: every deleted folder
    /// is searched for in the whole index, and all that wait share one pass. Paths that have
    /// nothing to do with each other commute, so a delete waits until an event comes whose
    /// meaning depends on it - at the latest for the end of the batch.
    /// </summary>
    internal sealed class PendingDeletes
    {
        readonly List<FsEvent> events = new();
        readonly PathTreeSet paths = new();

        public IReadOnlyList<FsEvent> Events => events;
        public int Count => events.Count;
        /// <summary>The first one waiting (diagnostics name the batch by it)</summary>
        public FsEvent First => events.Count == 0 ? null : events[0];

        public void Add(FsEvent deleted)
        {
            events.Add(deleted);
            paths.Add(PathText.TrimEndSeparators(deleted.FullPath));
        }

        public void Clear()
        {
            events.Clear();
            paths.Clear();
        }

        /// <summary>
        /// A create or a rename of these paths: a waiting delete of the same path, of a folder
        /// above it or of anything below it has to be in the index first
        /// </summary>
        public bool Overlap(params string[] changed)
            => events.Count != 0 && events.Any(deleted => changed.Any(path =>
                SearchModel.PathsOverlap(deleted.FullPath, path)));

        /// <summary>
        /// Whether the waiting deletes have to be applied before this change of an item's
        /// state. The state is the item's own - its metadata, nothing of what is below it -
        /// so it depends only on a delete that took the item: its own or that of a folder
        /// above it. A delete BELOW it commutes with it and keeps waiting. That is the usual
        /// case: whatever is deleted, the folder it was in follows with its new time - and
        /// applying the deletes for that made every folder of a removed tree pay a pass over
        /// the whole index of its own, the changes behind it waiting for minutes.
        /// A hard-link repair and what the Linux service says about a folder's content read
        /// the index around the path as well: they see every overlapping delete applied.
        /// </summary>
        public bool MustPrecede(FsEvent change)
        {
            if (events.Count == 0 || change?.FullPath == null) return false;
            if (change.IsHardLinkUpdate || change.Content != FolderContent.Unchanged)
                return Overlap(change.FullPath);
            return paths.Covers(PathText.TrimEndSeparators(change.FullPath));
        }
    }

    /// <summary>
    /// The newest of a series of tasks where a later one supersedes the earlier (the filter/sort
    /// updates). Settled once the newest known one has finished, whatever it ended with.
    /// </summary>
    internal sealed class LatestWork
    {
        volatile Task latest = Task.CompletedTask;

        public Task Track(Task work) => latest = work;

        public async Task Settled()
        {
            for (var pending = latest; !pending.IsCompleted; pending = latest)
            {
                try { await pending; }
                catch { } // Reported by whoever started it - only its end matters here
            }
        }
    }

    /// <summary>
    /// Thread-safe one-shot action used to release startup work after the first rendered frame.
    /// Dispose can cancel it before the dispatcher callback runs, and duplicate window events
    /// can never start filesystem processing twice.
    /// </summary>
    internal sealed class OneShotAction
    {
        Action action;

        public OneShotAction(Action action)
            => this.action = action ?? throw new ArgumentNullException(nameof(action));

        public bool Pending => Volatile.Read(ref action) != null;

        public void Run() => Interlocked.Exchange(ref action, null)?.Invoke();

        public void Cancel() => Interlocked.Exchange(ref action, null);
    }

    class SearchModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        public event Action UIRefreshRequested;

        /// <summary>
        /// Repaint just the rows of these nodes (their displayed values changed in place).
        /// Unlike UIRefreshRequested this never regenerates the whole view - unrelated file
        /// system activity must not blink the grid or disturb keyboard selection.
        /// </summary>
        public event Action<INode[]> RowsRefreshRequested;

        public string Status { get; set; }

        /// <summary>
        /// Background drive-loading progress. Kept separate from Status so it does not
        /// replace feedback for actions initiated by the user.
        /// </summary>
        public string LoadStatus { get; private set; }

        /// <summary>
        /// Supplementary drive-loading details shown when hovering LoadStatus.
        /// </summary>
        public string LoadStatusTooltip { get; private set; }

        /// <summary>Health of automatic filesystem-to-grid delivery.</summary>
        public LiveUpdateHealthState LiveHealthState { get; private set; } = LiveUpdateHealthState.Healthy;
        public long LiveUpdateLatencyMs { get; private set; }
        public string LiveUpdateHealthText { get; private set; } = "";
        public string LiveUpdateHealthDetails { get; private set; } = "";
        public bool LiveUpdateHealthMessageVisible { get; private set; }

        /// <summary>
        /// True while the filter update is running
        /// </summary>
        public bool Filtering { get; private set; }

        /// <summary>
        /// True while search in file contents is running
        /// </summary>
        public bool Searching { get; private set; }

        /// <summary>
        /// The content search whose results are marked in the list (green/red rows), null without one
        /// </summary>
        public FindQuery LastFind { get; private set; }

        /// <summary>
        /// Some file of the last content search contains the text (a green row)
        /// </summary>
        public bool HasFound { get; private set; }

        /// <summary>
        /// True while the file system is being (re)loaded from the NTFS MFT
        /// </summary>
        public bool Loading { get; private set; }

        public string CountsInfo => FormatCounts(Items.Count, files.Count);

        /// <summary>
        /// Group a count in threes. A "#"-only mask emits an EMPTY string for zero and a
        /// literal space for every unused placeholder, so an empty result showed no count
        /// at all ("/1 234 567") and small ones carried leading padding.
        /// </summary>
        internal static string FormatCount(int value) => value.ToString("# ### ##0").TrimStart();

        internal static string FormatCounts(int shown, int total)
            => shown == total
                ? FormatCount(total)
                : $"{FormatCount(shown)}/{FormatCount(total)}";

        public ObservableCollection<INode> Items { get; private set; } = new RangeObservableCollection<INode>();

        // Keyed by the nodes themselves (NodePath hashes/compares their component chains),
        // yet still queried by plain path strings - so the bulk MFT load holds no full-path
        // strings at all. Watcher additions may key by the path string; it is the same
        // instance their FileNode stores anyway.
        static readonly DriveNodeIndex files = new();
        static ConcurrentBag<ZipNode> zipNodes = new();
        static INode[] exes;
        Dispatcher Dispatcher = Dispatcher.UIThread;
        SemaphoreSlim Updating = new SemaphoreSlim(1, 1);
        readonly LiveUpdateHealthMonitor health;
        internal const string DefaultSort = "+" + nameof(INode.LastChangeTime);
        string filter = null, sort = DefaultSort;
        NodeFilter nodeFilter = new NodeFilter("");
        /// <summary>
        /// Post-filter snapshot of the index, reused while index MEMBERSHIP and the filter
        /// are unchanged - repeated column sorts and coalesced refreshes then skip the
        /// full-dictionary copy, the most memory-bound step of a query. Node metadata may
        /// mutate freely underneath: the list holds references and every sort reads live
        /// values. Small add/remove batches advance <see cref="filesVersion"/> and patch an
        /// immutable cache overlay; large changes (and directory changes for an explicit
        /// directory filter) retire it. A drive publish additionally brackets its replacement with a
        /// bulk-mutation epoch, so a partially replaced index is never cached or published.
        /// </summary>
        internal sealed class SnapshotCache
        {
            const int MaxPatchedNodes = 1024;
            public readonly string Filter;
            public readonly int Version;
            public readonly IReadOnlyList<INode> Nodes;
            public readonly NodeFilter Matcher;
            public readonly INode[] Added;
            public readonly HashSet<INode> Removed;
            public bool HasDeltas => Added.Length != 0 || Removed.Count != 0;

            public SnapshotCache(string filter, int version, IReadOnlyList<INode> nodes, NodeFilter matcher,
                INode[] added = null, HashSet<INode> removed = null)
            {
                Filter = filter;
                Version = version;
                Nodes = nodes;
                Matcher = matcher;
                Added = added ?? Array.Empty<INode>();
                Removed = removed ?? new HashSet<INode>(ReferenceEqualityComparer.Instance);
            }

            public SnapshotCache Patch(int version, IReadOnlyList<INode> added, IReadOnlyList<INode> removed)
            {
                if (Added.Length + Removed.Count + added.Count + removed.Count > MaxPatchedNodes)
                    return null; //A large structural change is cheaper and safer to rebuild.

                var nextAdded = new List<INode>(Added);
                var nextRemoved = new HashSet<INode>(Removed, ReferenceEqualityComparer.Instance);
                bool Matches(INode node) => Matcher.MatchesAll || Matcher.Matches(node);

                foreach (var node in removed)
                {
                    if (node == null) continue;
                    //Always remember a removal. The node may no longer match after mutable
                    //metadata/path state changed, and it may already be present in Added.
                    //Removing from both sides is harmless when the base never contained it.
                    var at = nextAdded.FindIndex(x => ReferenceEquals(x, node));
                    if (at >= 0) nextAdded.RemoveAt(at);
                    nextRemoved.Add(node);
                }
                foreach (var node in added)
                {
                    if (node == null || !Matches(node)) continue;
                    //Keep the addition even when the same instance was removed. Materialize
                    //de-duplicates it against the base, which also closes the narrow race where
                    //dictionary insertion becomes visible just before its version bump.
                    nextRemoved.Remove(node);
                    if (!nextAdded.Any(x => ReferenceEquals(x, node))) nextAdded.Add(node);
                }
                return new SnapshotCache(Filter, version, Nodes, Matcher, nextAdded.ToArray(), nextRemoved);
            }

            public IReadOnlyList<INode> Materialize(Func<bool> isCanceled)
            {
                if (!HasDeltas) return Nodes;
                var result = new List<INode>(Math.Max(0, Nodes.Count + Added.Length - Removed.Count));
                var pendingAdded = Added.Length == 0 ? null
                    : new HashSet<INode>(Added, ReferenceEqualityComparer.Instance);
                var seen = 0;
                foreach (var node in Nodes)
                {
                    if ((++seen & 0x1FFF) == 0 && isCanceled()) return null;
                    if (Removed.Contains(node)) continue;
                    result.Add(node);
                    pendingAdded?.Remove(node);
                }
                if (pendingAdded != null)
                    foreach (var node in Added)
                        if (pendingAdded.Contains(node)) result.Add(node);
                return result;
            }
        }
        static readonly object snapshotCacheLock = new();
        static volatile SnapshotCache snapshotCache;
        static int filesVersion; //Bumped by every index membership change
        static void BumpFilesVersion()
        {
            lock (snapshotCacheLock)
            {
                Interlocked.Increment(ref filesVersion);
                snapshotCache = null;
            }
        }
        static void PatchFilesVersion(IReadOnlyList<INode> added, IReadOnlyList<INode> removed)
        {
            lock (snapshotCacheLock)
            {
                var previous = Volatile.Read(ref filesVersion);
                var version = Interlocked.Increment(ref filesVersion);
                var cache = snapshotCache;
                try
                {
                    //Only an explicit directory criterion caches ancestor identity. Other
                    //filters can patch small directory changes just like file changes.
                    var changesResolvedDirectory = cache?.Matcher.DependsOnDirectoryIdentity == true
                        && (added.Any(n => n?.IsDirectory == true)
                        || removed.Any(n => n?.IsDirectory == true));
                    snapshotCache = !changesResolvedDirectory && cache != null && cache.Version == previous
                        ? cache.Patch(version, added, removed)
                        : null;
                }
                catch
                {
                    //Cache maintenance must never break the authoritative index mutation.
                    snapshotCache = null;
                }
            }
        }
        static void PatchFileAdded(INode node)
            => PatchFilesVersion(new[] { node }, Array.Empty<INode>());
        static void PatchFileRemoved(INode node)
            => PatchFilesVersion(Array.Empty<INode>(), new[] { node });
        static int bulkFilesMutations;
        static int bulkFilesVersion;
        static void BeginBulkFilesMutation() => Interlocked.Increment(ref bulkFilesMutations);
        static void EndBulkFilesMutation()
        {
            //Publish the completed epoch before readers are allowed to observe an idle index.
            Interlocked.Increment(ref bulkFilesVersion);
            Interlocked.Decrement(ref bulkFilesMutations);
        }
        static bool TryCaptureBulkFilesVersion(out int version)
        {
            version = 0;
            if (Volatile.Read(ref bulkFilesMutations) != 0) return false;
            version = Volatile.Read(ref bulkFilesVersion);
            return Volatile.Read(ref bulkFilesMutations) == 0;
        }
        static bool IsBulkFilesVersionStable(int version)
            => Volatile.Read(ref bulkFilesMutations) == 0
                && Volatile.Read(ref bulkFilesVersion) == version;

        volatile object lastUpdate = DateTime.MinValue;
        volatile bool itemsComplete = true; //false => Items hold only a part of the filtered result (publishing was canceled)
        //True means Items are only the published MaxItems window. Unlike Items.Count this
        //survives incremental removals, so a column change never sorts an incomplete window.
        volatile bool itemsTruncated;
        volatile bool refreshPending = false; //true => files changed and no refresh published since => Items lag behind files
        int refreshQueued = 0; //1 => a data refresh is already queued and covers all changes arriving before it runs
        //Completed to cut the queued data refresh's change-batching delay short - a caller
        //that needs the refresh now (a finished drive scan) must not wait out that second
        TaskCompletionSource debounceShortcut = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int deferredReconciliationQueued; //1 => a fast local sort has already queued its authoritative refresh
        int tailReconciliationQueued; //1 => one quiet-time refill of a capped window is pending
        long tailReconciliationRequestedAt;
        int reserveRefillQueued;
        int reserveRefillNeeded;
        int reserveRefillUrgent;
        long reserveRefillRequestedAt;
        volatile Task dataRefreshPublished = Task.CompletedTask; //Completes when the queued data refresh has really hit the grid
        //Taking refreshQueued and publishing its dataRefreshPublished is one step: the task is
        //written before the bit, so whoever sees the bit set awaits the queue owner's task
        readonly object refreshQueueGate = new();
        const int MaxItems = 100000; //Publish just the first 100 000 filtered items
        internal const int ResultReserveItems = 4096;
        internal const int ResultReserveLowWatermark = 1024;
        internal const int MaterializedWindowLimit = MaxItems + ResultReserveItems;
        internal const int IncrementalBatchLimit = 64;
        //A targeted remove/add only touches shifted virtualized indices. Above this number
        //of actually visible removals, a single Reset is the safer upper bound for WPF event
        //traffic. Most filesystem delete storms contain many off-screen descendants and
        //therefore remain far below this limit even when the source batch has thousands.
        internal const int TargetedBulkRemovalLimit = 512;
        internal const int TargetedBulkMutationLimit = 768;
        internal const int TailReconciliationQuietMs = 2500;
        internal const int MaxDataRefreshVersionRetries = 2;
        readonly LiveResultWindow<INode> liveWindow = new(MaxItems,
            ResultReserveItems, ResultReserveLowWatermark);

        sealed class MetadataRefreshSlot
        {
            public readonly string Path;
            public readonly object Gate = new();
            public long Version;
            public INode ExpectedNode;
            public ulong Frn;
            public bool QueuedOrRunning;

            public MetadataRefreshSlot(string path) => Path = path;
        }

        //Metadata I/O can block for seconds even on a local NTFS path (the captured incident
        //stalled on Windows\Prefetch). Keep it off the ordered drive queue. Workers batch
        //FRNs so the service/admin helper pays one IPC round trip for a whole change burst.
        readonly ConcurrentDictionary<string, MetadataRefreshSlot> metadataRefreshSlots =
            new(PathText.Comparer);
        readonly BlockingCollection<MetadataRefreshSlot> metadataRefreshQueue = new();
        readonly NtfsMetadataSource metadataSource = new();
        internal const int SlowMetadataReadLogMs = 1000;
        internal const int MaxMetadataRefreshWorkers = 4;
        internal const int MetadataRefreshBatchLimit = 256;
        //The window is sorted and filtered by the query that last published it. During a
        //user filter/sort query the public fields already contain the requested values while
        //the window still has the previous ordering, so live mutations must wait for replay.
        volatile string liveWindowFilter;
        volatile string liveWindowSort;
        const int MaxViewQueryDeltas = 131072;
        readonly object viewQueryDeltaLock = new();
        readonly HashSet<INode> viewQueryDeltas = new(ReferenceEqualityComparer.Instance);
        long viewQuerySequence;
        long activeViewQuery;
        bool viewQueryDeltaOverflow;

        /// <summary>
        /// A drive's scan is on the grid (any thread) - each drive's on its own, a hung network
        /// walk holds back none of the others
        /// </summary>
        public event Action DriveLoaded;

        public Action BeforeItemsExchange = () => { };
        public Action AfterItemsExchange = () => { };

        internal static void ExchangeItems(
            Action before, Action mutation, Action after)
        {
            try
            {
                before();
                mutation();
            }
            finally
            {
                //Selection/focus preservation keeps transient UI state between these
                //callbacks. Always release it, including when capture or mutation fails.
                after();
            }
        }

        void ExchangeItems(Action mutation)
            => ExchangeItems(BeforeItemsExchange, mutation, AfterItemsExchange);

        long BeginViewQuery()
        {
            lock (viewQueryDeltaLock)
            {
                viewQueryDeltas.Clear();
                viewQueryDeltaOverflow = false;
                return activeViewQuery = ++viewQuerySequence;
            }
        }

        bool RecordViewQueryDeltas(IEnumerable<INode> nodes)
        {
            lock (viewQueryDeltaLock)
            {
                if (activeViewQuery == 0) return false;
                //The active query will reject an overflowed journal and schedule an
                //authoritative quiet-time retry, so later nodes are already covered.
                if (viewQueryDeltaOverflow) return true;
                foreach (var node in nodes)
                {
                    if (node == null) continue;
                    viewQueryDeltas.Add(node);
                    if (viewQueryDeltas.Count <= MaxViewQueryDeltas) continue;
                    viewQueryDeltas.Clear();
                    viewQueryDeltaOverflow = true;
                    return true;
                }
                return true;
            }
        }

        (bool Valid, INode[] Nodes) SealViewQueryDeltas(long query)
        {
            lock (viewQueryDeltaLock)
            {
                if (query == 0 || query != activeViewQuery || viewQueryDeltaOverflow)
                {
                    if (query == activeViewQuery) activeViewQuery = 0;
                    viewQueryDeltas.Clear();
                    viewQueryDeltaOverflow = false;
                    return (false, Array.Empty<INode>());
                }
                var nodes = viewQueryDeltas.ToArray();
                //No update can enter this journal after the snapshot. It will instead be
                //queued behind the dispatcher callback that is currently publishing it.
                activeViewQuery = 0;
                viewQueryDeltas.Clear();
                return (true, nodes);
            }
        }

        void EndViewQuery(long query)
        {
            if (query == 0) return;
            lock (viewQueryDeltaLock)
            {
                if (query != activeViewQuery) return;
                activeViewQuery = 0;
                viewQueryDeltas.Clear();
                viewQueryDeltaOverflow = false;
            }
        }

        public Task Update(string newFilter = null, string newSort = null, Task typingDelay = null)
        {
            var update = UpdateCore(newFilter, newSort, healthRecovery: false, skipDataDebounce: false, typingDelay);
            return (newFilter ?? newSort) == null ? update : userUpdates.Track(update);
        }

        /// <summary>
        /// Filter/sort changes - Items follow one only after its debounced update publishes them
        /// </summary>
        readonly LatestWork userUpdates = new();

        /// <summary>The filter/sort changes asked for so far are on the grid</summary>
        internal Task UserUpdatesSettled() => userUpdates.Settled();

        async Task UpdateCore(string newFilter, string newSort, bool healthRecovery, bool skipDataDebounce,
            Task typingDelay = null)
        {
            var dataRefreshRequest = (newFilter ?? newSort) == null;
            if (dataRefreshRequest && !healthRecovery) health?.GridUpdatePending();
            //In degraded mode filesystem events still mutate the authoritative index, but
            //automatic presentation work collapses to one recovery refresh. User filter/sort
            //commands carry a non-null argument and remain available.
            if (dataRefreshRequest && !healthRecovery && health?.SuspendAutomaticGridUpdates == true)
            {
                refreshPending = true;
                return;
            }

            // A data refresh is already queued and covers this change too => skip the Task.Run
            // (change storms during a load would otherwise spawn thousands of tasks per second)
            if (dataRefreshRequest && Volatile.Read(ref refreshQueued) == 1)
            {
                if (skipDataDebounce) CutDebounceShort();
                if (!healthRecovery) return;
                //A refresh can own the queue bit for a few instructions before publishing
                //its completion task. Wait without recursive polling; degraded mode prevents
                //new automatic refreshes from continually taking the bit behind it.
                while (Volatile.Read(ref refreshQueued) == 1)
                {
                    var outstanding = dataRefreshPublished;
                    if (outstanding.IsCompleted) await Task.Delay(25);
                    else await outstanding;
                }
            }

            var created = DateTime.Now;
            object update = created;
            PendingUserUpdate pendingUser = null;
            if (!dataRefreshRequest)
            {
                //User change - take over the pipeline, the running update is canceled. Here and
                //not on the pool: the changes take over in the order they were asked for. The
                //empty filter of the window's opening, run by a busy pool after the filter typed
                //right after it, published "" under the typed text until it was typed again.
                lock (takeOverGate)
                {
                    // Sorting during the typing delay still applies the typed filter.
                    // Likewise, another keystroke must keep a pending column change.
                    pendingUser = new PendingUserUpdate(newFilter ?? pendingUserUpdate?.Filter,
                        newSort ?? pendingUserUpdate?.Sort);
                    lastUpdate = update;
                    pendingUserUpdate = pendingUser;
                }
                Filtering = true;
            }

            // Return immediately => do not slow down UI!!!
            var run = Task.Run(async () =>
            {
                // null in both filter and sort means unchanged => pure data refresh
                var dataRefresh = dataRefreshRequest;
                TaskCompletionSource published = null;
                var yieldedToUser = false;
                var authoritativePublished = false;
                var plannedDelayMs = 0L;
                if (dataRefresh)
                {
                    //Coalesce data refreshes - the single queued one covers all changes arriving before it runs
                    //and it never cancels a running update (a canceled publish would leave Items partial forever
                    //under a steady stream of file system events)
                    Task shortcut = null;
                    lock (refreshQueueGate)
                    {
                        if (Volatile.Read(ref refreshQueued) == 0)
                        {
                            //Captured before the queue bit: a CutDebounceShort that saw the bit
                            //set completes this very instance
                            shortcut = Volatile.Read(ref debounceShortcut).Task;
                            //This run owns the queued refresh - its end is the moment the
                            //refreshed data is really on the grid, which the "Loaded" status and
                            //a finished drive scan wait for
                            published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            dataRefreshPublished = published.Task;
                            Volatile.Write(ref refreshQueued, 1);
                        }
                    }
                    if (published == null)
                    {
                        if (skipDataDebounce) CutDebounceShort();
                        return;
                    }
                    //Items lag behind files until a refresh from files really publishes - a user
                    //update superseding this one must refilter, never resort the stale window in place
                    refreshPending = true;
                    if (!skipDataDebounce)
                    {
                        var delayWatch = Stopwatch.StartNew();
                        await Task.WhenAny(Task.Delay(1000), shortcut); //Batch bursts of changes
                        plannedDelayMs = delayWatch.ElapsedMilliseconds;
                    }
                }
                else if (typingDelay != null && filter != newFilter)
                {
                    // Register even a delayed keystroke immediately so sorting, Find and
                    // filesystem refreshes all see the latest requested filter.
                    var delayWatch = Stopwatch.StartNew();
                    await typingDelay;
                    plannedDelayMs = delayWatch.ElapsedMilliseconds;
                    if (!ReferenceEquals(update, lastUpdate))
                    {
                        EndPendingUserUpdate(pendingUser);
                        return;
                    }
                }

                // Do not run for out dated filter/sort/files
                bool IsCanceled() => !ReferenceEquals(update, lastUpdate);

                var waitWatch = Stopwatch.StartNew();
                var queueDeferredReconciliation = false;
                var queueTailReconciliation = false;
                var viewQuery = 0L;
                await Updating.WaitAsync();
                var waitMs = waitWatch.ElapsedMilliseconds;
                var refreshGeneration = health?.RefreshStarted(plannedDelayMs, waitMs) ?? 0;
                try
                {
                    if (dataRefresh)
                    {
                        refreshQueued = 0; //Changes from now on queue a new refresh
                        //One step with a user change taking over: one registered between the
                        //check and the take-over would be canceled by it
                        lock (takeOverGate)
                        {
                            if ((DateTime)lastUpdate > created) return; //A newer update runs against current data anyway
                            //A filter or sort asked for and not yet published (in its debounce, or
                            //waiting for this lock) refilters from the current files anyway
                            //(refreshPending). Taking over would cancel it, and the files would be
                            //published under the previous filter - until it was typed again.
                            if (pendingUserUpdate != null)
                            {
                                yieldedToUser = true;
                                return;
                            }
                            RefreshTakingOver?.Invoke();
                            lastUpdate = update;
                        }
                        Filtering = true;
                    }

                    if (IsCanceled()) return;
                    newFilter = pendingUser?.Filter ?? filter;
                    newSort = pendingUser?.Sort ?? sort;
                    // A canceled query can have installed its parameters without ever
                    // publishing rows. Only the published view is safe to sort in place.
                    var filterChanged = liveWindowFilter != newFilter;
                    var sortChanged = liveWindowSort != newSort;
                    //A complete small result can be re-sorted immediately even when files
                    //changed. The authoritative refilter follows asynchronously, so a rare
                    //full-index reconciliation never holds the header click for seconds.
                    var deferReconciliation = CanResortPublishedItems(dataRefresh, filterChanged,
                        sortChanged, itemsComplete, itemsTruncated, refreshPending);
                    var refresh = dataRefresh
                        | filterChanged //refilter also on new filter
                        | !itemsComplete //previous publishing was canceled => Items are partial and can not be resorted in place
                        | (refreshPending && !deferReconciliation) //small complete views reconcile after their immediate sort
                        //A sort-only change can reorder Items only when they hold the complete
                        //filtered result. The persistent flag matters after visible removals make
                        //a capped window temporarily smaller than MaxItems.
                        | SortChangeNeedsFullSource(liveWindowSort, newSort, itemsTruncated);
                    var refreshReasons = new List<string>();
                    if (dataRefresh) refreshReasons.Add("data");
                    if (filterChanged) refreshReasons.Add("filter");
                    if (!itemsComplete) refreshReasons.Add("incomplete");
                    if (refreshPending && !deferReconciliation) refreshReasons.Add("pending");
                    if (SortChangeNeedsFullSource(liveWindowSort, newSort, itemsTruncated)) refreshReasons.Add("truncated-sort");
                    var refreshReason = deferReconciliation ? "items+deferred"
                        : refreshReasons.Count == 0 ? "items" : string.Join("+", refreshReasons);

                    // Only explicit directories cache identities that a refresh can replace.
                    if (filter != newFilter || nodeFilter.DependsOnDirectoryIdentity)
                        nodeFilter = new NodeFilter(newFilter);
                    filter = newFilter;
                    sort = newSort;

                    // Repeating the current view must not rebuild a capped window
                    // from just its visible rows and lose the reserve and truncation flag.
                    if (!refresh && !sortChanged) return;
                    if (IsCanceled()) return;
                    var queryWatch = Stopwatch.StartNew();
                    viewQuery = BeginViewQuery();
                    var query = GetItems(refresh, IsCanceled,
                        dataRefresh ? MaxDataRefreshVersionRetries : int.MaxValue);
                    if (query == null || IsCanceled())
                    {
                        //A membership storm can invalidate an expensive 100k-row selection
                        //again and again. Incremental delivery is already keeping the visible
                        //window live; abandon this run after a bounded number of retries and
                        //reconcile once the change stream has been quiet for a moment.
                        if (!IsCanceled()) queueTailReconciliation = true;
                        return;
                    }
                    //The query materializes a private reserve after the visible prefix. It is
                    //never bound to WPF; live deltas consume it to fill visible holes without
                    //another full-index query.
                    var window = query.Value.Items;
                    var queryMs = queryWatch.ElapsedMilliseconds;
                    health?.RefreshQueryCompleted(queryMs, Math.Min(MaxItems, window.Count),
                        query.Value.CacheStatus);

                    var applied = false;
                    var invalidated = false;
                    var reset = false;
                    var replayedViewDeltas = false;
                    var reserveNeedsRefill = false;
                    var publishedRows = 0;
                    var uiAppliedAt = 0L;
                    var dispatcherWatch = Stopwatch.StartNew();
                    await Dispatcher.InvokeAsync(() =>
                    {
                        var dispatcherWaitMs = dispatcherWatch.ElapsedMilliseconds;
                        var applyWatch = Stopwatch.StartNew();
                        try
                        {
                            if (IsCanceled()) return; //Do not flash outdated results
                            //Clear the old pending marker before sealing. A mutation that
                            //arrives after the seal can set it again without this publication
                            //mistaking that newer work for part of its own snapshot.
                            if (refresh) refreshPending = false;
                            var delta = SealViewQueryDeltas(viewQuery);
                            var compare = SortComparison(sort);
                            if (!delta.Valid || delta.Nodes.Length > 0 && compare == null)
                            {
                                invalidated = true;
                                return;
                            }
                            replayedViewDeltas = delta.Nodes.Length > 0;

                            liveWindow.Reset(window, query.Value.UnknownTail);
                            if (delta.Nodes.Length > 0)
                            {
                                var nf = nodeFilter;
                                bool Include(INode node) => files.TryGetValue(node, out var current)
                                    && ReferenceEquals(current, node) && nf.Matches(node);
                                liveWindow.ApplyBatch(delta.Nodes, Include, compare);
                            }
                            liveWindowFilter = filter;
                            liveWindowSort = sort;
                            publishedRows = liveWindow.VisibleCount;
                            if (!liveWindow.VisibleEquals(Items))
                            {
                                var items = liveWindow.VisibleSnapshot();
                                //A Reset on a 100k ObservableCollection makes WPF's existing
                                //ListCollectionView reconcile the entire old source even when a
                                //new filter has only a few hundred rows. Retire that large view
                                //for a substantial filter shrink; ordinary refreshes keep the
                                //stable collection and its scroll/selection state.
                                var replaceSource = PreferFreshItemsSource(filterChanged,
                                    Items.Count, items.Length);
                                ExchangeItems(() =>
                                {
                                    itemsComplete = false;
                                    if (replaceSource)
                                    {
                                        var fresh = new RangeObservableCollection<INode>();
                                        fresh.AddRange(items);
                                        //The Fody-woven setter raises Items immediately, before
                                        //AfterItemsExchange checks surviving selection/focus.
                                        Items = fresh;
                                    }
                                    else if (Items is RangeObservableCollection<INode> target)
                                        target.ReplaceRange(items);
                                    else
                                    {
                                        var fresh = new RangeObservableCollection<INode>();
                                        fresh.AddRange(items);
                                        Items = fresh;
                                    }
                                });
                                reset = true;
                                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountsInfo)));
                            }
                            itemsTruncated = liveWindow.IsTruncated;
                            reserveNeedsRefill = liveWindow.NeedsRefill;
                            Volatile.Write(ref reserveRefillNeeded, reserveNeedsRefill ? 1 : 0);
                            Volatile.Write(ref reserveRefillUrgent,
                                liveWindow.IsVisibleIncomplete ? 1 : 0);
                            itemsComplete = true;
                            applied = true;
                        }
                        finally
                        {
                            health?.RefreshApplied(dispatcherWaitMs, applyWatch.ElapsedMilliseconds);
                            if (reset) uiAppliedAt = Environment.TickCount64;
                        }
                    }, DispatcherPriority.Background);
                    if (invalidated)
                    {
                        queueTailReconciliation = true;
                        return;
                    }
                    if (reserveNeedsRefill) QueueReserveRefill(
                        Volatile.Read(ref reserveRefillUrgent) != 0);
                    if (applied && health != null && uiAppliedAt != 0)
                    {
                        //A collection Reset schedules DataBind/render work after this callback.
                        //Measure when all higher-priority WPF work has drained without holding
                        //the refresh semaphore or altering presentation behavior.
                        try
                        {
                            Dispatcher.Post(() => health.RefreshUiSettled(refreshGeneration,
                                Math.Max(0, Environment.TickCount64 - uiAppliedAt)),
                                DispatcherPriority.ContextIdle);
                        }
                        catch { }
                    }
                    authoritativePublished = (refresh || replayedViewDeltas)
                        && applied && !IsCanceled();
                    queueDeferredReconciliation = applied && deferReconciliation;
                    $"update {(dataRefresh ? "refresh" : "user")} sort={sort} rows={publishedRows}: wait {waitMs} ms, reason={refreshReason}, cache={query.Value.CacheStatus}, query {queryMs} ms, publish {queryWatch.ElapsedMilliseconds - queryMs} ms".Debug();
                }
                catch (Exception e)
                {
                    await Log($"Exception: {e.Message}");
                }
                finally
                {
                    EndViewQuery(viewQuery);
                    health?.RefreshCompleted();
                    if (authoritativePublished) health?.GridUpdateReflected();
                    if (!IsCanceled()) Filtering = false; //When canceled the newer update owns the indicator
                    //Over before the lock is free: a refresh that takes it next must not leave
                    //its files to an update that has already published
                    EndPendingUserUpdate(pendingUser);
                    Updating.Release(); //Allow next change
                    //The refreshed files reach the grid with the user's update: "Loaded" and a
                    //finished drive scan wait for that
                    if (yieldedToUser && published != null) _ = PublishedWithUserUpdates(published);
                    else published?.SetResult();
                    if (queueDeferredReconciliation) QueueDeferredReconciliation();
                    if (queueTailReconciliation) QueueTailReconciliation();
                }
            });
            try { await run; }
            finally { EndPendingUserUpdate(pendingUser); } //Whatever ended it
        }

        void EndPendingUserUpdate(PendingUserUpdate pending)
        {
            if (pending == null) return;
            lock (takeOverGate)
                if (pendingUserUpdate == pending) pendingUserUpdate = null; //Unless a newer one replaced it
            pending.Done.TrySetResult();
        }

        /// <summary>
        /// Taking the pipeline over (lastUpdate) and the user change not yet over
        /// (pendingUserUpdate) change together under it
        /// </summary>
        readonly object takeOverGate = new();

        /// <summary>Runs as a data refresh takes the pipeline over, under takeOverGate (tests)</summary>
        internal Action RefreshTakingOver;

        /// <summary>A filter or sort change asked for and not yet over (published, canceled or failed)</summary>
        sealed class PendingUserUpdate(string filter, string sort)
        {
            public readonly string Filter = filter;
            public readonly string Sort = sort;
            public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        volatile PendingUserUpdate pendingUserUpdate;

        /// <summary>Completes a data refresh that left its files to the user's updates once they are over</summary>
        async Task PublishedWithUserUpdates(TaskCompletionSource published)
        {
            try
            {
                //A newer change replaces the pending one before the older is over
                for (var pending = pendingUserUpdate; pending != null; pending = pendingUserUpdate)
                    await pending.Done.Task;
            }
            finally { published.SetResult(); }
        }

        /// <summary>The refresh a published drive scan asks for, at once (tests)</summary>
        internal Task RefreshFromFilesNow() => UpdateCore(null, null, healthRecovery: false, skipDataDebounce: true);

        void CutDebounceShort()
            => Interlocked.Exchange(ref debounceShortcut,
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

        internal static bool CanResortPublishedItems(bool dataRefresh, bool filterChanged, bool sortChanged,
            bool complete, bool truncated, bool refreshPending)
            => !dataRefresh && !filterChanged && sortChanged && complete && !truncated && refreshPending;

        internal static bool SortChangeNeedsFullSource(string currentSort, string newSort, bool truncated)
            => truncated && currentSort != newSort;

        /// <summary>
        /// Replacing the collection instance is cheaper than asking WPF to Reset a very
        /// large existing CollectionView when a user filter collapses it to a small result.
        /// Keep the source stable for normal refreshes and modest changes so scrolling and
        /// selection retain their established incremental behavior.
        /// </summary>
        internal static bool PreferFreshItemsSource(bool filterChanged, int currentRows, int newRows)
            => filterChanged && currentRows >= 4096
            && (long)Math.Max(0, newRows) * 4 < currentRows;

        void QueueDeferredReconciliation()
        {
            //The recovery refresh is authoritative and already covers this work. Spawning a
            //new immediately-suppressed task from every finally block would form a hot loop.
            if (health?.SuspendAutomaticGridUpdates == true) return;
            if (Interlocked.Exchange(ref deferredReconciliationQueued, 1) == 1) return;
            //A data refresh that the user sort superseded still owns refreshQueued until its
            //finally block completes. Wait for that exact task, then enqueue one fresh run
            //under the newly selected sort without extending the header-click await.
            var supersededRefresh = dataRefreshPublished;
            _ = Task.Run(async () =>
            {
                try
                {
                    await supersededRefresh;
                    if (refreshPending) await Update();
                }
                finally
                {
                    Interlocked.Exchange(ref deferredReconciliationQueued, 0);
                    //A newer user sort may have canceled the run while this queue bit was
                    //owned. Hand the still-pending reconciliation to a fresh worker.
                    if (refreshPending) QueueDeferredReconciliation();
                }
            });
        }

        void ApplyLiveUpdateHealth(LiveUpdateHealthSnapshot snapshot)
        {
            LiveHealthState = snapshot.State;
            LiveUpdateLatencyMs = snapshot.DisplayLatencyMs;
            LiveUpdateHealthMessageVisible = snapshot.State != LiveUpdateHealthState.Healthy;
            LiveUpdateHealthText = snapshot.State switch
            {
                LiveUpdateHealthState.Delayed => L.Format("LiveUpdatesDelayed", snapshot.DisplayLatencyMs),
                LiveUpdateHealthState.Suspended => L.Text("LiveUpdatesSuspended"),
                LiveUpdateHealthState.Recovering => L.Text("LiveUpdatesRecovering"),
                _ => ""
            };
            var queue = string.IsNullOrWhiteSpace(snapshot.QueueRoot)
                ? snapshot.QueueDepth.ToString()
                : $"{snapshot.QueueRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)} "
                    + $"{snapshot.QueueRootDepth}/{snapshot.QueueDepth}";
            LiveUpdateHealthDetails = L.Format("LiveUpdatesHealthDetails",
                snapshot.DisplayLatencyMs, snapshot.DispatcherDelayMs,
                snapshot.ReflectionLatencyMs, queue, snapshot.OldestEventAgeMs,
                snapshot.RefreshDurationMs, snapshot.CpuCores,
                snapshot.DisplayMemoryBytes / (1024d * 1024));
        }

        async Task<bool> CatchUpLiveGrid()
        {
            try
            {
                //The ten-sample quiet window already coalesced the incident; another one-second
                //debounce would only prolong the intentionally stale red interval.
                await UpdateCore(null, null, healthRecovery: true, skipDataDebounce: true);
                return true;
            }
            catch (Exception e)
            {
                await Log($"Live grid catch-up failed: {e}");
                return false;
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref modelDisposed, 1);
            Interlocked.Exchange(ref lastFind, null)?.Cancel();
            fileSystemStart?.Cancel();
            metadataRefreshQueue.CompleteAdding();
            metadataSource.Dispose();
            DriveSelectionStore.SelectionChanged -= DriveSelectionChanged;
            //The scan owns/disposes its CTS after any abandoned pipe drain has finished.
            foreach (var active in activeDriveScans.Values)
                try { active.Cancel(); } catch { }
            foreach (var retry in driveRetries.ToArray())
                if (driveRetries.TryRemove(retry.Key, out var cts))
                {
                    try { cts.Cancel(); } catch { }
                    cts.Dispose();
                }
            health?.Dispose();
        }

        void StartMetadataRefreshWorkers()
        {
            var count = Math.Min(MaxMetadataRefreshWorkers,
                Math.Max(2, Environment.ProcessorCount / 2));
            for (var i = 0; i < count; i++)
                new Thread(MetadataRefreshLoop)
                {
                    IsBackground = true,
                    Name = $"metadata refresh {i + 1}"
                }.Start();
        }

        void QueueMetadataRefresh(string path, ulong frn = 0)
        {
            if (string.IsNullOrWhiteSpace(path) || Volatile.Read(ref modelDisposed) != 0) return;
            files.TryGetValue(path, out var expected);
            if (frn == 0) frn = expected?.Frn ?? 0;
            while (Volatile.Read(ref modelDisposed) == 0)
            {
                var slot = metadataRefreshSlots.GetOrAdd(path,
                    p => new MetadataRefreshSlot(p));
                lock (slot.Gate)
                {
                    //The worker removes an idle slot while holding this same gate. A caller
                    //that captured that old slot retries against the dictionary's new owner.
                    if (!metadataRefreshSlots.TryGetValue(path, out var current)
                        || !ReferenceEquals(current, slot)) continue;
                    slot.ExpectedNode = expected;
                    if (frn != 0) slot.Frn = frn;
                    slot.Version++;
                    if (slot.QueuedOrRunning) return;
                    slot.QueuedOrRunning = true;
                    try { metadataRefreshQueue.Add(slot); }
                    catch (InvalidOperationException) { slot.QueuedOrRunning = false; }
                    return;
                }
            }
        }

        void MetadataRefreshLoop()
        {
            foreach (var first in metadataRefreshQueue.GetConsumingEnumerable())
            {
                var slots = new List<MetadataRefreshSlot> { first };
                while (slots.Count < MetadataRefreshBatchLimit
                    && metadataRefreshQueue.TryTake(out var additional))
                    slots.Add(additional);

                while (slots.Count > 0 && Volatile.Read(ref modelDisposed) == 0)
                {
                    var states = new (MetadataRefreshSlot Slot, long Version,
                        INode Expected, ulong Frn)[slots.Count];
                    var requests = new MetadataReadRequest[slots.Count];
                    for (var i = 0; i < slots.Count; i++)
                    {
                        var slot = slots[i];
                        lock (slot.Gate)
                        {
                            states[i] = (slot, slot.Version, slot.ExpectedNode, slot.Frn);
                            requests[i] = new MetadataReadRequest(slot.Path, slot.Frn);
                        }
                    }

                    var watch = Stopwatch.StartNew();
                    var snapshots = metadataSource.Read(requests, MetadataOrigin);
                    var elapsed = watch.ElapsedMilliseconds;
                    if (elapsed >= SlowMetadataReadLogMs)
                        _ = Log($"Slow metadata batch {elapsed}ms found="
                            + $"{snapshots.Count(x => x.HasValue)}/{snapshots.Length}"
                            + $" first={slots[0].Path}");

                    var retry = new List<MetadataRefreshSlot>();
                    for (var i = 0; i < states.Length; i++)
                    {
                        var state = states[i];
                        if (snapshots[i].HasValue
                            && Volatile.Read(ref modelDisposed) == 0)
                            //Do not wait and do not use the urgent app-action lane. Let all
                            //workers fill the normal coalescing window so one grid diff
                            //covers the complete build/change burst.
                            _ = FSChangeProcessor.PostDeferredMetadata(FsEvent.MetadataResult(
                                state.Slot.Path, state.Expected,
                                snapshots[i].Value, elapsed));

                        lock (state.Slot.Gate)
                        {
                            if (state.Slot.Version != state.Version)
                            {
                                retry.Add(state.Slot); //Changed again while reading
                                continue;
                            }
                            state.Slot.QueuedOrRunning = false;
                            ((ICollection<KeyValuePair<string, MetadataRefreshSlot>>)
                                metadataRefreshSlots).Remove(
                                new KeyValuePair<string, MetadataRefreshSlot>(
                                    state.Slot.Path, state.Slot));
                        }
                    }
                    slots = retry;
                }
            }
        }

        MftOrigin? MetadataOrigin(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return null;
            var key = root.TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            return origins.TryGetValue(key, out var origin) ? origin : null;
        }

        /// <summary>
        /// Apply changed nodes to the UI - in place when possible, otherwise queue a full refresh
        /// </summary>
        /// <param name="nodes"></param>
        /// <returns></returns>
        public async Task UpdateFor(params INode[] nodes)
        {
            var changed = nodes.Where(x => x != null).ToArray();
            if (changed.Length == 0) return;
            await UpdateSmall(changed);
        }

        /// <summary>
        /// Update Items in place for a few changed nodes (remove + sorted insert)
        /// instead of refiltering and resorting all files
        /// </summary>
        /// <param name="changed"></param>
        /// <returns>Handled plus whether the private reserve should be replenished</returns>
        async Task<BatchUpdateOutcome> TryIncrementalUpdate(INode[] changed)
        {
            var currentFilter = filter;
            var currentSort = sort;
            var nf = nodeFilter;
            var compare = SortComparison(currentSort);
            //Medium batches remain targeted even while a drive scan runs. The old Loading
            //fallback converted every ordinary watcher notification into a complete Reset;
            //WPF's deferred DataBind/render work then accumulated faster than it could drain.
            //Large loading batches are intercepted by UpdateSmall before reaching this path.
            if (compare == null || !itemsComplete
                || currentFilter != liveWindowFilter || currentSort != liveWindowSort)
                return new BatchUpdateOutcome(false);

            var dispatcherWatch = Stopwatch.StartNew();
            return await Dispatcher.InvokeAsync(() =>
            {
                var dispatcherWaitMs = dispatcherWatch.ElapsedMilliseconds;
                var applyWatch = Stopwatch.StartNew();
                try
                {
                    //Revalidate on the UI thread - Items are exchanged only here
                    if (!itemsComplete || currentFilter != filter || currentSort != sort
                        || currentFilter != liveWindowFilter || currentSort != liveWindowSort)
                        return new BatchUpdateOutcome(false);
                    var operations = new List<LiveResultWindow<INode>.Operation>();
                    bool Include(INode node) => files.TryGetValue(node, out var current)
                        && ReferenceEquals(current, node) && nf.Matches(node);
                    liveWindow.ApplySmallBatch(changed, Include, compare, operations);
                    // Several timestamps can change without altering final row
                    // order. Do not remove and reinsert those rows in Avalonia.
                    if (operations.Count > 0 && !liveWindow.VisibleEquals(Items))
                    {
                        ExchangeItems(() =>
                            LiveResultWindow<INode>.ApplyOperations(Items, operations));
                        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountsInfo)));
                    }
                    itemsTruncated = liveWindow.IsTruncated;
                    Volatile.Write(ref reserveRefillNeeded, liveWindow.NeedsRefill ? 1 : 0);
                    Volatile.Write(ref reserveRefillUrgent,
                        liveWindow.IsVisibleIncomplete ? 1 : 0);
                    //Inserted rows already bind their current values; repainting the changed
                    //identities is still cheap and covers metadata that stayed in place.
                    RowsRefreshRequested?.Invoke(changed);
                    return new BatchUpdateOutcome(true, liveWindow.NeedsRefill,
                        liveWindow.IsVisibleIncomplete);
                }
                finally
                {
                    health?.GridMutationCompleted("window-incremental", changed.Length, Items.Count,
                        dispatcherWaitMs, applyWatch.ElapsedMilliseconds);
                }
            }, DispatcherPriority.Background);
        }

        readonly struct BatchUpdateOutcome
        {
            public bool Handled { get; }
            public bool NeedsRefresh { get; }
            public bool NeedsImmediateRefresh { get; }
            public BatchUpdateOutcome(bool handled, bool needsRefresh = false,
                bool needsImmediateRefresh = false)
            {
                Handled = handled;
                NeedsRefresh = needsRefresh;
                NeedsImmediateRefresh = needsImmediateRefresh;
            }
        }

        /// <summary>
        /// Apply a larger mixed batch with one pass over the materialized window and one UI
        /// reset. The ItemsSource instance stays in place so the virtualized viewport does
        /// not jump. The old per-node path performs IndexOf + RemoveAt/Insert for every item;
        /// on a 100k-row newest-first view that becomes O(rows * changes). This path is
        /// O(rows + changes log changes) and preserves the same sorted/capped result.
        /// </summary>
        async Task<BatchUpdateOutcome> TryBulkIncrementalUpdate(INode[] changed)
        {
            var currentFilter = filter;
            var currentSort = sort;
            var nf = nodeFilter;
            var compare = SortComparison(currentSort);
            if (Loading || compare == null || !itemsComplete
                || currentFilter != liveWindowFilter || currentSort != liveWindowSort)
                return new BatchUpdateOutcome(false);

            var dispatcherWatch = Stopwatch.StartNew();
            var dispatcherWaitMs = 0L;
            var applyMs = 0L;
            var publishedRowCount = 0;
            var gridMode = "bulk-skipped";
            var outcome = await Dispatcher.InvokeAsync(() =>
            {
                dispatcherWaitMs = dispatcherWatch.ElapsedMilliseconds;
                var applyWatch = Stopwatch.StartNew();
                try
                {
                    if (Loading || !itemsComplete || currentFilter != filter || currentSort != sort
                        || currentFilter != liveWindowFilter || currentSort != liveWindowSort)
                        return new BatchUpdateOutcome(false);

                    var items = Items;
                    publishedRowCount = items.Count;
                    bool Include(INode node) => files.TryGetValue(node, out var current)
                        && ReferenceEquals(current, node) && nf.Matches(node);
                    var changedSet = new HashSet<INode>(ReferenceEqualityComparer.Instance);
                    var removed = new HashSet<INode>(ReferenceEqualityComparer.Instance);
                    var pureRemovals = true;
                    foreach (var node in changed)
                    {
                        if (node == null) continue;
                        changedSet.Add(node);
                        if (Include(node))
                        {
                            pureRemovals = false;
                            continue;
                        }
                        removed.Add(node);
                    }
                    var merged = liveWindow.ApplyBatch(changed, Include, compare);
                    itemsTruncated = liveWindow.IsTruncated;
                    Volatile.Write(ref reserveRefillNeeded, liveWindow.NeedsRefill ? 1 : 0);
                    Volatile.Write(ref reserveRefillUrgent,
                        liveWindow.IsVisibleIncomplete ? 1 : 0);

                    var identical = merged.Length == items.Count;
                    for (var i = 0; identical && i < merged.Length; i++)
                        identical = ReferenceEquals(merged[i], items[i]);
                    if (identical)
                    {
                        //Metadata changed without crossing a neighbour. Rebind realized rows,
                        //but leave the collection and selection completely untouched.
                        gridMode = "bulk-repaint";
                        RowsRefreshRequested?.Invoke(changed);
                        return new BatchUpdateOutcome(true, liveWindow.NeedsRefill,
                            liveWindow.IsVisibleIncomplete);
                    }

                    //A structural delete cannot reorder surviving rows. Remove only visible
                    //victims and append promoted reserve rows; resetting the full 100k-row
                    //ItemsSource made WPF rebuild its virtualized bookkeeping for every
                    //large Explorer delete and was the direct source of red UI incidents.
                    var removalCount = pureRemovals
                        ? LiveResultWindow<INode>.PureRemovalDiffCount(items, merged, removed)
                        : -1;
                    if (removalCount >= 0 && removalCount <= TargetedBulkRemovalLimit)
                    {
                        gridMode = "bulk-remove";
                        ExchangeItems(() =>
                            LiveResultWindow<INode>.ApplyPureRemovalDiff(
                                items, merged, removed));
                        PropertyChanged?.Invoke(this,
                            new PropertyChangedEventArgs(nameof(CountsInfo)));
                        publishedRowCount = items.Count;
                        return new BatchUpdateOutcome(true, liveWindow.NeedsRefill,
                            liveWindow.IsVisibleIncomplete);
                    }

                    //Size/time sorts mix deleted rows with surviving ancestor metadata rows.
                    //The survivors still keep their relative order; move only those changed
                    //identities plus the small number of rows entering/leaving the 100k
                    //boundary. This covers the same delete storm without a collection Reset.
                    var targeted = LiveResultWindow<INode>.PlanTargetedDiff(
                        items, merged, changedSet);
                    if (targeted != null
                        && targeted.OperationCount <= TargetedBulkMutationLimit)
                    {
                        gridMode = "bulk-diff";
                        ExchangeItems(() =>
                            LiveResultWindow<INode>.ApplyTargetedDiff(
                                items, merged, targeted));
                        PropertyChanged?.Invoke(this,
                            new PropertyChangedEventArgs(nameof(CountsInfo)));
                        publishedRowCount = items.Count;
                        return new BatchUpdateOutcome(true, liveWindow.NeedsRefill,
                            liveWindow.IsVisibleIncomplete);
                    }

                    gridMode = "bulk-reset";
                    ExchangeItems(() =>
                    {
                        if (items is RangeObservableCollection<INode> target)
                            target.ReplaceRange(merged);
                        else
                        {
                            target = new RangeObservableCollection<INode>();
                            target.AddRange(merged);
                            Items = target;
                        }
                    });
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountsInfo)));
                    publishedRowCount = Items.Count;
                    return new BatchUpdateOutcome(true, liveWindow.NeedsRefill,
                        liveWindow.IsVisibleIncomplete);
                }
                finally { applyMs = applyWatch.ElapsedMilliseconds; }
            }, DispatcherPriority.Background);
            health?.GridMutationCompleted(gridMode, changed.Length, publishedRowCount,
                dispatcherWaitMs, applyMs);
            return outcome;
        }

        /// <summary>
        /// A metadata-only watcher event can move a row only under a metadata sort. Name,
        /// path, folder and content-result ordering are invariant, so those views need no
        /// Items.IndexOf or collection mutation at all.
        /// </summary>
        internal static bool MetadataSortMayMove(string currentSort)
        {
            if (string.IsNullOrWhiteSpace(currentSort) || currentSort.Length < 2) return false;
            var key = currentSort.Substring(1);
            return key == nameof(INode.Size)
                || key == nameof(INode.LastChangeTime);
        }

        /// <summary>Merge two already sorted sequences, keeping at most one published window.</summary>
        internal static List<T> MergeSortedWindow<T>(IReadOnlyList<T> first, IReadOnlyList<T> second,
            Comparison<T> compare, int limit)
        {
            var merged = new List<T>(Math.Min(limit, first.Count + second.Count));
            var fi = 0;
            var si = 0;
            while (merged.Count < limit && (fi < first.Count || si < second.Count))
            {
                if (si >= second.Count || fi < first.Count && compare(first[fi], second[si]) <= 0)
                    merged.Add(first[fi++]);
                else
                    merged.Add(second[si++]);
            }
            return merged;
        }

        /// <summary>
        /// First index at which node can be inserted keeping items sorted
        /// </summary>
        static int BinaryIndex(IList<INode> items, INode node, Comparison<INode> compare)
        {
            int lo = 0, hi = items.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (compare(items[mid], node) <= 0) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        /// <summary>
        /// Comparison producing the same ordering as GetItems for the given sort
        /// </summary>
        Comparison<INode> SortComparison(string sort)
        {
            if (string.IsNullOrWhiteSpace(sort)) return null;
            var up = sort[0] == '+';
            Comparison<INode> key;
            bool ascending;
            switch (sort.Substring(1))
            {
                case "C": key = (a, b) => FoundRank(a).CompareTo(FoundRank(b)); ascending = up; break;
                case nameof(INode.Name): key = CompareNames; ascending = up; break;
                case nameof(INode.Size): key = (a, b) => a.Size.CompareTo(b.Size); ascending = !up; break;
                case nameof(INode.Count): key = (a, b) => a.Count.CompareTo(b.Count); ascending = !up; break;
                case nameof(INode.LastChangeTime): key = (a, b) => a.LastChangeTime.CompareTo(b.LastChangeTime); ascending = !up; break;
                case nameof(INode.FullName): key = NodePath.ByPath.Compare; ascending = up; break;
                case nameof(INode.Folder): key = NodePath.ByFolderThenName.Compare; ascending = up; break;
                default: return null;
            }
            return ascending ? key : (a, b) => key(b, a);
        }

        /// <summary>
        /// The Name column and the leaf tie-break of the Folder column order names by the
        /// same rule - see <see cref="NodePath.NameOrder"/>.
        /// </summary>
        internal static int CompareNames(INode a, INode b)
            => NodePath.CompareNames(a, b);

        int FoundRank(INode x) => FoundIn(x) switch { true => 1, false => 2, null => x.IsDirectory ? 4 : 3 };

        readonly struct QueryResult
        {
            public readonly List<INode> Items;
            public readonly bool UnknownTail;
            public readonly string CacheStatus;
            public QueryResult(List<INode> items, bool unknownTail, string cacheStatus)
            {
                Items = items;
                UnknownTail = unknownTail;
                CacheStatus = cacheStatus;
            }
        }

        static IReadOnlyList<INode> CopyFilesCancellable(Func<bool> isCanceled)
        {
            //A freshly published MFT shard already owns a dense immutable node array.
            //Reuse it directly: no 2M-entry dictionary walk, list allocation or reference copy.
            if (files.TryGetDenseSnapshot(out var dense)) return dense;
            //A watcher mutation shadows the immutable base with a tiny delta. Merge it over
            //the retained dense arrays rather than walking/copying a million-entry hash map.
            return files.CopySnapshot(isCanceled);
        }

        /// <summary>
        /// Get items according to current filter and sort. Truncated records whether the
        /// returned rows are only the MaxItems window of a larger filtered result.
        /// </summary>
        /// <param name="refresh">refilter from files (false - use Items)</param>
        /// <param name="IsCanceled">Check if to cancel</param>
        /// <returns>null when canceled</returns>
        QueryResult? GetItems(bool refresh, Func<bool> IsCanceled,
            int maxVersionRetries = int.MaxValue)
        {
            var retries = 0;
            while (!IsCanceled())
            {
                try
                {
                    IReadOnlyList<INode> all;
                    var unknownTail = false;
                    var bulkVersion = 0;
                    var sourceVersion = 0;
                    var cacheStatus = "items";
                    SnapshotCache builtCache = null;
                    if (refresh)
                    {
                        //A drive subtree is replaced in place. Wait until no replacement is
                        //active, then verify the same completed epoch after filtering/sorting;
                        //otherwise a point-in-time Values copy could still be a partial drive.
                        if (!TryCaptureBulkFilesVersion(out bulkVersion))
                        {
                            Thread.Sleep(1);
                            continue;
                        }
                        var packedSort = sort;
                        if (files.TryPackedWindow(nodeFilter, SortComparison(packedSort), packedSort,
                            MaterializedWindowLimit, IsCanceled,
                            out var packedWindow, out var packedTail))
                        {
                            if (packedWindow == null || IsCanceled()) return null;
                            if (!IsBulkFilesVersionStable(bulkVersion))
                            {
                                if (++retries > maxVersionRetries) return null;
                                continue;
                            }
                            return new QueryResult(packedWindow, packedTail, "packed");
                        }
                        var cache = snapshotCache;
                        sourceVersion = Volatile.Read(ref filesVersion);
                        if (cache != null && cache.Version == sourceVersion && cache.Filter == filter)
                        {
                            cacheStatus = cache.HasDeltas ? "hit+delta" : "hit";
                            all = cache.Materialize(IsCanceled);
                            if (all == null) return null;
                            //Compact the overlay after this reconciliation so later sorts
                            //reuse one dense filtered list again.
                            if (cache.HasDeltas)
                                builtCache = new SnapshotCache(filter, sourceVersion, all, cache.Matcher);
                        }
                        else
                        {
                            cacheStatus = "miss";
                            var nf = nodeFilter;
                            //A filtered query matches straight over the immutable drive arrays
                            //and their small deltas. It never needs the complete node list, so
                            //the multi-million reference copy a shadowed base would cost on
                            //every keystroke is skipped. An empty search box matches everything
                            //- it takes the (cached) full snapshot and pays no delegate calls.
                            all = filter != null && !nf.MatchesAll
                                ? files.FilterSnapshot(nf.Matches, IsCanceled)
                                : CopyFilesCancellable(IsCanceled);
                            if (all == null) return null;
                            if (!IsBulkFilesVersionStable(bulkVersion))
                            {
                                if (++retries > maxVersionRetries) return null;
                                continue;
                            }
                            builtCache = new SnapshotCache(filter, sourceVersion, all, nf);
                        }
                        unknownTail = all.Count > MaterializedWindowLimit;
                    }
                    else
                    {
                        //Items mutates on the UI thread - the enumerator's version check
                        //turns a torn read into the InvalidOperationException retry below
                        var snapshot = new List<INode>(Items.Count);
                        var seen = 0;
                        foreach (var item in Items)
                        {
                            if ((++seen & 0x07FF) == 0 && IsCanceled()) return null;
                            snapshot.Add(item);
                        }
                        all = snapshot;
                    }
                    if (IsCanceled()) return null;
                    var compare = SortComparison(sort);
                    List<INode> result;
                    if (compare == null)
                        result = all.Take(MaterializedWindowLimit).ToList(); //Unknown sort => bounded arbitrary prefix
                    else
                    {
                        //Bounded selection instead of a full sort: only the visible window and its
                        //small reserve are materialized. Sorting the whole multi-million-node index
                        //would burn CPU and allocate heavily on every authoritative refresh.
                        result = SelectTop(all, compare, MaterializedWindowLimit,
                            IsCanceled, SortScalarKey(sort));
                    }
                    if (result == null || IsCanceled()) return null;
                    if (refresh && !IsBulkFilesVersionStable(bulkVersion))
                    {
                        if (++retries > maxVersionRetries) return null;
                        continue;
                    }
                    if (builtCache != null)
                    {
                        lock (snapshotCacheLock)
                            if (builtCache.Version == Volatile.Read(ref filesVersion)
                                && IsBulkFilesVersionStable(bulkVersion))
                                snapshotCache = builtCache;
                    }
                    if (retries != 0) cacheStatus += $"+retry{retries}";
                    return new QueryResult(result, unknownTail, cacheStatus);
                }
                catch (OperationCanceledException)
                {
                    return null;   //Discard and run new filter
                }
                catch (InvalidOperationException)
                {
                    continue; //Enumeration changed => try again
                }
            }
            return null;
        }

        /// <summary>
        /// The first limit elements of src exactly as a full sort would order them, without
        /// sorting the rest. A sorted sample estimates the limit-th quantile of the sort key;
        /// nodes at or better than that threshold are collected with ONE comparison each,
        /// in parallel, and only that sliver is sorted. Any node outside the collection
        /// compares worse than every node inside it, so whenever the collection holds at
        /// least limit nodes its head IS the exact window - the count check makes an
        /// unlucky sample fall back (to the exact bounded heap) instead of ever showing a
        /// wrong window. Order among equal keys may differ from a full sort, but src
        /// enumerates a concurrent index in arbitrary order anyway.
        /// </summary>
        /// <returns>null when canceled</returns>
        internal static List<INode> SelectTop(IEnumerable<INode> src, Comparison<INode> compare, int limit, Func<bool> IsCanceled = null, Func<INode, ulong> scalarKey = null)
            => SelectTopCore(src, compare, limit, IsCanceled, scalarKey);

        // A packed query sorts four-byte row IDs with the same bounded
        // selection algorithm as a conventional list of node references.
        internal static List<T> SelectTopCore<T>(IEnumerable<T> src, Comparison<T> compare, int limit,
            Func<bool> IsCanceled, Func<T, ulong> scalarKey, ScalarBuffers buffers = null)
        {
            if (IsCanceled?.Invoke() == true) return null;
            if (limit <= 0) return new();
            //The passes below need a stable, index-partitionable view twice (sample, then
            //threshold filter) - impossible over a live concurrent stream. A source that is
            //already a materialized list (files.Values snapshot, the Items copy) is used
            //as-is; only a lazy source (a PLINQ filter query) materializes here, executing
            //its filter in parallel on the way in.
            var all = src as IReadOnlyList<T> ?? src.ToList();
            if (IsCanceled?.Invoke() == true) return null;
            // When the whole result fits, read each size, count or timestamp only once.
            // A metadata change during the sort cannot change a key between comparisons.
            if (all.Count <= limit && scalarKey != null) return all.OrderBy(scalarKey).ToList();
            if (all.Count > limit)
            {
                //Scalar keys (sizes, dates) sweep and sort densely: one node touch per node,
                //no delegate comparison, no pointer chasing across the heap in the sort phase
                if (scalarKey != null && ScalarTop(all, scalarKey, limit, IsCanceled, buffers) is { } top)
                    return top;
                if (IsCanceled?.Invoke() == true) return null;
                var candidates = ThresholdCandidates(all, compare, limit, IsCanceled);
                if (IsCanceled?.Invoke() == true) return null;
                //Sampling could not prune (heavy ties at the threshold, unlucky sample) =>
                //the sequential heap pass is exact for any key distribution
                if (candidates == null) return HeapTop(all, compare, limit, IsCanceled);
                all = candidates;
            }
            // A narrow filter often leaves just a handful of files. Starting and
            // merging a parallel sort then costs far more than the comparisons.
            var comparer = Comparer<T>.Create(compare);
            if (all.Count <= 4096)
                return all.OrderBy(x => x, comparer).Take(limit).ToList();
            return all.AsParallel().OrderBy(x => x, comparer).Take(limit).ToList();
        }

        /// <summary>
        /// Monotone unsigned key producing exactly SortComparison's order for numeric and
        /// date sorts (smaller key = earlier row; '+' shows largest values first, so it
        /// inverts the key). Null for comparer-based sorts - names, paths, content rank.
        /// </summary>
        internal static Func<INode, ulong> SortScalarKey(string sort)
        {
            if (string.IsNullOrWhiteSpace(sort) || sort.Length < 2) return null;
            Func<INode, ulong> key = sort.Substring(1) switch
            {
                nameof(INode.Size) => n => n.Size,
                nameof(INode.Count) => n => n.Count,
                nameof(INode.LastChangeTime) => n => (ulong)Math.Max(0, n.LastChangeTime.Ticks),
                _ => null
            };
            if (key == null) return null;
            return sort[0] == '+' ? n => ulong.MaxValue - key(n) : key;
        }

        // The packed window lends these arrays to one query at a time. No node
        // references survive a refresh. Only the freshly written prefixes are read.
        internal sealed class ScalarBuffers
        {
            ulong[] keys;
            int[] positions, ties;

            public (ulong[], int[], int[]) Prepare(int cap, int limit)
            {
                if (keys == null || keys.Length < cap)
                {
                    keys = GC.AllocateUninitializedArray<ulong>(cap);
                    positions = GC.AllocateUninitializedArray<int>(cap);
                }
                if (ties == null || ties.Length < limit)
                    ties = GC.AllocateUninitializedArray<int>(limit);
                return (keys, positions, ties);
            }
        }

        /// <summary>
        /// Sort only rows strictly better than the sampled threshold. At most limit
        /// ties can ever be needed, even when millions of files have Count = 1.
        /// An unlucky sample still falls back to the exact comparer-based paths.
        /// </summary>
        static List<T> ScalarTop<T>(IReadOnlyList<T> all, Func<T, ulong> key, int limit, Func<bool> IsCanceled,
            ScalarBuffers buffers)
        {
            var stride = Math.Max(1, all.Count >> 12);
            var sample = new List<ulong>(all.Count / stride + 1);
            for (var i = 0; i < all.Count; i += stride) sample.Add(key(all[i]));
            sample.Sort();
            var at = (int)Math.Min(sample.Count - 1.0, sample.Count * 1.5 * limit / all.Count);
            var threshold = sample[at];

            int cap = (int)Math.Min(all.Count, 3L * limit + 1024);
            var (keys, positions, ties) = (buffers ?? new ScalarBuffers()).Prepare(cap, limit);
            int better = 0, tied = 0;
            const int batch = 2048;
            var sweep = Parallel.For(0, (all.Count - 1) / batch + 1, (block, state) =>
            {
                if (state.IsStopped || IsCanceled?.Invoke() == true) { state.Stop(); return; }
                // Grow from both ends of a private batch. Merge once per batch,
                // avoiding per-row contention and retaining only source indices.
                Span<int> rows = stackalloc int[batch];
                Span<ulong> localKeys = stackalloc ulong[batch];
                int count = 0, tail = batch;
                bool needTies = Volatile.Read(ref tied) < limit;
                int start = block * batch;
                int end = start + Math.Min(batch, all.Count - start);
                for (int i = start; i < end; i++)
                {
                    ulong k = key(all[i]);
                    if (k < threshold)
                    {
                        rows[count] = i;
                        localKeys[count++] = k;
                    }
                    else if (needTies && k == threshold) rows[--tail] = i;
                }
                if (count != 0)
                {
                    int offset = Interlocked.Add(ref better, count) - count;
                    if (offset > cap - count) { state.Stop(); return; }
                    rows[..count].CopyTo(positions.AsSpan(offset));
                    localKeys[..count].CopyTo(keys.AsSpan(offset));
                }
                if (tail < batch)
                {
                    // Reservations may cross the limit. Only copy the prefix we need.
                    int length = batch - tail;
                    int offset = Interlocked.Add(ref tied, length) - length;
                    if (offset < limit)
                        rows.Slice(tail, Math.Min(length, limit - offset)).CopyTo(ties.AsSpan(offset));
                }
            });
            if (!sweep.IsCompleted || better < limit - tied || IsCanceled?.Invoke() == true) return null;

            Array.Sort(keys, positions, 0, better);
            var result = new List<T>(limit);
            for (int i = 0; i < Math.Min(better, limit); i++) result.Add(all[positions[i]]);
            for (int i = 0; result.Count < limit; i++) result.Add(all[ties[i]]);
            return result;
        }

        /// <summary>
        /// Nodes at or better than a sampled quantile threshold: a verified superset of the
        /// published window, or null when the guarantee fails - the candidate cap overflowed
        /// (massive ties at the threshold; low-cardinality keys defeat quantiles) or fewer
        /// than limit nodes passed (the sample misjudged the quantile). Runs the expensive
        /// comparisons (culture-aware names, path chains) across all cores.
        /// </summary>
        static List<T> ThresholdCandidates<T>(IReadOnlyList<T> all, Comparison<T> compare, int limit, Func<bool> IsCanceled)
        {
            //A ~4k sample nails the quantile within a few percent; aiming the threshold at
            //1.5x limit leaves an unlucky sample still admitting the whole window
            var stride = Math.Max(1, all.Count >> 12);
            var sample = new List<T>(all.Count / stride + 1);
            for (var i = 0; i < all.Count; i += stride) sample.Add(all[i]);
            sample.Sort(compare);
            var at = (int)Math.Min(sample.Count - 1.0, sample.Count * 1.5 * limit / all.Count);
            var threshold = sample[at];

            var cap = limit * 3 + 1024;
            var candidates = new List<T>(Math.Min(cap, all.Count));
            var total = 0;
            Parallel.ForEach(Partitioner.Create(0, all.Count, 16384), () => new List<T>(),
                (range, state, local) =>
                {
                    if (state.IsStopped || IsCanceled?.Invoke() == true) { state.Stop(); return local; }
                    var found = 0;
                    for (var i = range.Item1; i < range.Item2; i++)
                        if (compare(all[i], threshold) <= 0) { local.Add(all[i]); found++; }
                    //Cap enforcement is per range - the overshoot stays a few ranges' worth
                    if (Interlocked.Add(ref total, found) > cap) state.Stop();
                    return local;
                },
                local => { lock (candidates) candidates.AddRange(local); });
            return total > cap || candidates.Count < limit ? null : candidates;
        }

        /// <summary>
        /// Exact top-limit for any key distribution: a worst-out heap of at most limit
        /// nodes streams over the snapshot - O(N log limit), sequential.
        /// </summary>
        static List<T> HeapTop<T>(IReadOnlyList<T> all, Comparison<T> compare, int limit, Func<bool> IsCanceled)
        {
            //Inverted comparer => the heap root is the worst kept node, evicted first
            var heap = new PriorityQueue<T, T>(Comparer<T>.Create((a, b) => compare(b, a)));
            var seen = 0;
            foreach (var node in all)
            {
                if ((++seen & 0xFFFF) == 0 && IsCanceled?.Invoke() == true) return null;
                if (heap.Count < limit) heap.Enqueue(node, node);
                //Compares against the root first - a node beyond the window never sifts the heap
                else heap.EnqueueDequeue(node, node);
            }
            var result = new List<T>(heap.Count);
            foreach (var (node, _) in heap.UnorderedItems) result.Add(node);
            result.Sort(compare);
            return result;
        }

        /// <summary>
        /// What the Linux service's state of an item does to its indexed node. An item that
        /// changed between file and folder is deleted first - its node cannot become the other
        /// kind - and so is a folder the user can no longer list, which then comes back without
        /// what was below it. A folder that arrived with its content, or that the user can list
        /// now and that shows nothing, gets its content indexed.
        /// </summary>
        internal static (bool DeleteFirst, bool IndexContent) PlanServiceState(INode known,
            NodeMetadataSnapshot state, FolderContent content)
        {
            var deleteFirst = known != null && (known.IsDirectory != state.IsDirectory
                || content == FolderContent.Unlistable && known.IsDirectory && known.Count > 0);
            var remaining = deleteFirst ? null : known;
            var indexContent = state.IsDirectory && (content == FolderContent.Arrived
                || content == FolderContent.Listable && (remaining == null || remaining.Count == 0));
            return (deleteFirst, indexContent);
        }

        /// <summary>
        /// Remove node and subtract its size/item contribution from ancestor directories
        /// </summary>
        /// <param name="path"></param>
        INode Remove(string path, bool patchVersion = true)
        {
            //Apply the delta while this entry and its drive shard are still current. A
            //path-backed watcher node has no parent references and resolves directories
            //through the index; doing that after TryRemove allowed a concurrent MFT publish
            //to place the lookup and the visible rows in different shard generations.
            if (!files.TryRemove(path, SubtractNodeAggregates, out var n)) return null;
            if (patchVersion) PatchFileRemoved(n);
            //Directories are routed through RemoveTrees by the batch handler. That method
            //subtracts their remaining aggregate once and removes every indexed descendant;
            //doing it here as well would double-count a recursive delete.
            return n;
        }

        void SubtractNodeAggregates(INode node)
            => PropagateUnsignedAggregateDelta(node,
                node.IsDirectory ? 0 : node.Size, 1, subtract: true);

        /// <summary>
        /// Remove a path and every indexed descendant. FileSystemWatcher normally emits
        /// only one rename event for a directory, so removing just that directory leaves
        /// all of its old child paths searchable forever.
        /// </summary>
        INode[] RemoveTree(string path) => RemoveTrees(new[] { path });

        /// <summary>
        /// Remove several paths and their indexed descendants in ONE pass over the index -
        /// the pass costs hundreds of milliseconds on a million-file index, so deleting
        /// nine folders at once must not scan nine times (the user watched their folders
        /// leave the grid one by one, paced by exactly that scan).
        /// </summary>
        INode[] RemoveTrees(IReadOnlyList<string> paths)
        {
            var candidatesForRoot = new List<(string Path, INode Node)>(paths.Count);
            var distinctRoots = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var path in paths)
            {
                //Never uproot a whole drive from an event - only a drive scan may do that.
                //A drive-root path here is a half-delivered watcher rename/delete (see IsDriveRoot).
                if (IsDriveRoot(path)) continue;
                if (!files.TryGetValue(path, out var root)) continue;
                if (!distinctRoots.Add(root)) continue;
                candidatesForRoot.Add((path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root));
            }
            if (candidatesForRoot.Count == 0) return Array.Empty<INode>();

            //USN may report one delete for the parent directory and more for directories
            //inside it. Keep only top-level roots: subtracting both aggregates would count
            //the nested tree twice. Ordering by path length lets a small accepted-path set
            //identify ancestors in O(number of paths * directory depth), not O(paths²).
            var acceptedPaths = PathText.NewSet();
            var treeRoots = new List<(string Path, INode Node)>();
            foreach (var candidate in candidatesForRoot.OrderBy(x => x.Path.Length))
            {
                var nested = false;
                for (var parent = Path.GetDirectoryName(candidate.Path);
                    !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                    if (acceptedPaths.Contains(parent.TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar)))
                    {
                        nested = true;
                        break;
                    }
                if (nested) continue;
                acceptedPaths.Add(candidate.Path);
                treeRoots.Add(candidate);
            }

            var roots = new HashSet<object>(treeRoots.Select(x => x.Node), NodePath.KeyComparer);
            var rootPaths = new PathTreeSet(treeRoots.Select(x => x.Path));

            //The directory node already stores both aggregates for its complete subtree.
            //Subtract them once from surviving ancestors. Walking every removed item was
            //both expensive and dependent on receiving every descendant USN event.
            foreach (var (_, root) in treeRoots) SubtractTreeAggregatesFromAncestors(root);

            //The drives' dense arrays, matched on every core. Enumerating the index entry by
            //entry asks its live overlay about every node - a hash of the whole path each -
            //on one thread: half a second for 4.5 million nodes, paid for every folder that
            //a package removal or a cache cleanup deleted, while the changes behind it
            //waited for an hour.
            var candidates = files.FilterSnapshot(n => NodePath.IsInAnyTree(n, roots, rootPaths), null,
                allowPackedCursor: true);
            var removed = new List<INode>(candidates.Count);
            foreach (var candidate in candidates)
            {
                if (!files.TryRemove(candidate, out var actual)) continue;
                removed.Add(actual);
            }
            if (removed.Count > 0) PatchFilesVersion(Array.Empty<INode>(), removed);
            return removed.ToArray();
        }

        void SubtractTreeAggregatesFromAncestors(INode root)
            => PropagateUnsignedAggregateDelta(root, root?.Size ?? 0,
                root?.IsDirectory == true ? root.Count + 1 : 1, subtract: true);

        void PropagateUnsignedAggregateDelta(INode node, ulong size, uint count,
            bool subtract)
        {
            var remaining = size;
            var countDelta = subtract ? -(long)count : count;
            //The signed propagation API covers every practical tree in one pass. The loop
            //also keeps byte aggregates beyond Int64.MaxValue correct; Count is applied
            //only on the first pass so even that edge case does not walk parents extra.
            do
            {
                var part = Math.Min(remaining, (ulong)long.MaxValue);
                PropagateAggregateDelta(node,
                    subtract ? -(long)part : (long)part, countDelta);
                countDelta = 0;
                remaining -= part;
            }
            while (remaining > 0);
        }

        /// <summary>
        /// Re-index descendants after a directory rename. Windows reports the directory
        /// rename but does not report a rename for every child. Returns the added nodes.
        /// </summary>
        List<INode> ReindexRenamedTree(string oldPath, string newPath,
            IEnumerable<INode> removed, NodeMetadataSnapshot? rootFallback = null,
            ulong rootFrn = 0, bool preserveDescendantFrns = false)
        {
            var removedItems = removed.ToArray();
            var archivePaths = removedItems.OfType<ZipNode>()
                .Select(n => n.ZIP.FullName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path.Length)
                .ToArray();
            var oldRoot = removedItems.FirstOrDefault(n =>
                string.Equals(n.FullName, oldPath, StringComparison.OrdinalIgnoreCase));
            var rootSnapshot = oldRoot != null
                ? NodeMetadataSnapshot.From(oldRoot) : rootFallback;
            var added = new List<INode>
            {
                GetOrAddNew(newPath, rootSnapshot,
                    rootFrn != 0 ? rootFrn : oldRoot?.Frn ?? 0)
            };
            var oldPrefix = oldPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var newPrefix = newPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var old in removedItems
                .Where(n => n is not ZipNode)
                .Where(n => !string.Equals(n.FullName, oldPath, StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n.IsDirectory ? 0 : 1)
                .ThenBy(n => n.FullName.Length))
            {
                if (!old.FullName.StartsWith(oldPrefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                added.Add(GetOrAddNew(
                    newPrefix + old.FullName.Substring(oldPrefix.Length),
                    NodeMetadataSnapshot.From(old),
                    preserveDescendantFrns ? old.Frn : 0));
            }
            // Re-open renamed archives so their entries remain real ZipNodes rather than
            // path-only FileNodes that do not exist on disk.
            foreach (var oldArchive in archivePaths)
            {
                if (!oldArchive.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                var newArchive = newPrefix + oldArchive.Substring(oldPrefix.Length);
                if (files.TryGetValue(newArchive, out var archive)) AddArchive(archive);
            }
            return added;
        }

        static bool HasArchiveChildren(INode node)
            => node != null && zipNodes.Any(z => ReferenceEquals(z.ZIP, node));

        /// <summary>
        /// Diff these directories against the disk: prune indexed entries that no longer
        /// exist, index files that appeared. The USN watcher's safety net for journal
        /// records it could not resolve to a path (no names in the unprivileged read, file
        /// reference not in the map) - the watcher batches a storm's worth of misses into
        /// one call with the affected directories deduplicated.
        /// </summary>
        async Task ReconcileDirectories(string[] dirs)
        {
            //The drive root reconciles like any directory: one index pass plus one
            //top-level listing. Handing it to the drive scan instead would reload the
            //whole MFT - and since the FRN map is empty until a scan publishes (and
            //cleared by every rescan), root-level file activity during the scan kept
            //queuing scan reruns: a self-sustaining full-reload loop.
            var targets = new List<(INode Dir, string Prefix, HashSet<string> OnDisk)>();
            foreach (var dir in dirs)
            {
                if (string.IsNullOrEmpty(dir)) continue;
                if (!files.TryGetValue(dir, out var dirNode)) continue; //Unindexed parent => nothing stale under it
                try
                {
                    targets.Add((dirNode,
                        dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                        new HashSet<string>(Directory.EnumerateFileSystemEntries(dir), PathText.Comparer)));
                }
                catch { } //Directory gone or unreadable - its own delete record handles it
            }
            if (targets.Count == 0) return;

            //Indexed descendants whose direct-child ancestor no longer exists on disk.
            //ONE pass over the index covers every directory of the call - the stale scan
            //is a full-index walk and the watcher batches a storm's worth of misses, so
            //N directories must not cost N passes.
            var changed = new List<INode>();
            var stale = files.FilterSnapshot(n =>
            {
                foreach (var (dirNode, prefix, onDisk) in targets)
                {
                    if (ReferenceEquals(n, dirNode) || !NodePath.IsUnder(n, dirNode, prefix)) continue;
                    var full = n.FullName;
                    var end = full.IndexOf(Path.DirectorySeparatorChar, prefix.Length);
                    if (!onDisk.Contains(end < 0 ? full : full.Substring(0, end))
                        && !MftDriveReader.IsVolumeMetadata(n)) return true;
                }
                return false;
            }, null, allowPackedCursor: true);
            foreach (var candidate in stale)
            {
                if (!files.TryRemove(candidate, SubtractNodeAggregates, out var actual)) continue;
                changed.Add(actual);
            }
            if (changed.Count > 0) PatchFilesVersion(Array.Empty<INode>(), changed);

            //Files that appeared without a resolvable record (or before the map was filled)
            foreach (var (_, _, onDisk) in targets)
                foreach (var entry in onDisk)
                    if (!files.ContainsKey(entry)) changed.Add(GetOrAddNew(entry));

            if (changed.Count > 0) await UpdateSmall(changed);
        }

        /// <summary>
        /// Refresh node and apply its size change to ancestor directory sizes
        /// </summary>
        /// <param name="path"></param>
        INode Refresh(string path)
        {
            if (files.TryGetValue(path, out var n))
            {
                //Directory sizes are aggregates - only file sizes contribute, including the
                //rare flip between file and directory
                var oldSize = n.IsDirectory ? 0L : (long)n.Size;
                n.Refresh();
                files.Touch(n, n);
                PropagateSizeDelta(n, (n.IsDirectory ? 0L : (long)n.Size) - oldSize);
                return n;
            }
            return null;
        }

        /// <summary>
        /// A create or rename names a file by its exact NTFS reference. If the index holds
        /// that path for a different reference, the old owner is gone from the disk - its
        /// delete could not be named (the journal record carried no path the map knew) or
        /// has not reached this queue - and it must not shadow the new file: the row would
        /// keep the old metadata forever, because refreshes by the old reference fail.
        /// Returns what was removed (empty when the path is free or owned by the same file).
        /// </summary>
        INode[] RemoveStaleOwner(string path, ulong frn)
        {
            if (frn == 0 || !files.TryGetValue(path, out var owner) || owner.Frn == 0
                || owner.Frn == frn)
                return Array.Empty<INode>();
            //A directory row is replaced with its whole subtree - what the index knew under
            //the old directory reference cannot be under the new one.
            if (owner.IsDirectory || HasArchiveChildren(owner)) return RemoveTree(path);
            var removed = Remove(path);
            return removed == null ? Array.Empty<INode>() : new[] { removed };
        }

        long hardLinkSkipReportedAt;
        int hardLinkSkipsSinceReport;

        /// <summary>
        /// One line per quiet window, not per file: a package update can skip thousands
        /// of hard-link repairs in a second.
        /// </summary>
        void ReportHardLinkApplySkipped(FsEvent e, string failure)
        {
            Interlocked.Increment(ref hardLinkSkipsSinceReport);
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref hardLinkSkipReportedAt);
            if (now - last < 5000
                || Interlocked.CompareExchange(ref hardLinkSkipReportedAt, now, last) != last)
                return;
            var skipped = Interlocked.Exchange(ref hardLinkSkipsSinceReport, 0);
            StorageMaintenance.AppendDiagnostic(
                $"USN hard-link apply skipped on {Path.GetPathRoot(e.FullPath)}: "
                + $"skipped={skipped}; frn={e.Frn:x}; path={e.FullPath}; failure={failure}; "
                + "directory sizes may drift until the next refresh from NTFS");
        }

        /// <summary>
        /// Whether a path exists on disk right now - null when the disk cannot say
        /// (access denied, transient I/O error). A drive publication asks this before it
        /// lets a stale scan overrule the live index.
        /// </summary>
        internal static bool? ExistsOnDisk(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch { return null; }
        }

        /// <summary>
        /// Get the node or index a newly seen entry, adding its contribution to ancestor
        /// directory size and item-count aggregates.
        /// </summary>
        INode GetOrAddNew(string path, NodeMetadataSnapshot? snapshot = null,
            ulong frn = 0)
        {
            //USN reason bits accumulate while a file handle is open, so installers and
            //OneDrive can report the same Create several times. The old code statted the
            //path before discovering that it was already indexed; under an update storm
            //those redundant disk round trips serialized the whole drive queue.
            if (files.TryGetValue(path, out var indexed)) return indexed;
            var added = snapshot.HasValue
                ? FileNode.Create(path, snapshot.Value, frn)
                : FileNode.Create(path);
            //A path that does not resolve on disk must never enter the index: it carries no
            //metadata (1601 times, empty size) and would shadow nothing real. It happens for
            //watcher events of already-vanished temp files and for the ghost paths built from
            //half-delivered renames - the vanished file's delete event (or the next scan)
            //rules the index, not this stat miss.
            if (!added.Exists) return files.TryGetValue(path, out indexed) ? indexed : added;
            var node = files.GetOrAdd(path, added);
            if (ReferenceEquals(node, added)) PatchFileAdded(node);
            //Only a first sighting contributes - an already indexed node was counted by the scan.
            //Size and Count share one parent walk instead of doubling watcher-storm CPU.
            if (ReferenceEquals(node, added))
                PropagateAggregateDelta(node, node.IsDirectory ? 0 : (long)node.Size, 1);
            return node;
        }

        /// <summary>
        /// Update ancestor size and recursive item-count aggregates in one walk. Ordinary
        /// MFT nodes use their parent chain; hard links supply explicit parent deltas.
        /// </summary>
        void PropagateSizeDelta(INode node, long delta)
            => PropagateAggregateDelta(node, delta, 0);

        void PropagateAggregateDelta(INode node, long sizeDelta, long countDelta)
        {
            if (sizeDelta == 0 && countDelta == 0) return;
            var changed = false;
            var generation = Interlocked.Increment(ref aggregateChangeGeneration);
            // Only the changed paths need to survive a concurrent scan. ReplaceDrive
            // derives their ancestors' totals from the new snapshot and those paths.
            //MFT nodes already carry their parent chain. A cleanup storm can delete hundreds
            //of thousands of files; walking these references avoids Path.GetDirectoryName
            //allocations and a hash lookup for every ancestor of every deleted file.
            if (node?.PathParent != null)
            {
                changed = ApplyAggregateDeltaToParentChain(node, sizeDelta, countDelta,
                    dir => pendingAggregateRows[dir] = generation, ResolveCurrentDirectory) != 0;
            }
            else
            {
                var path = node?.FullName;
                for (var dir = Path.GetDirectoryName(path); dir != null; dir = Path.GetDirectoryName(dir))
                    if (files.TryGetValue(dir, out var d) && d.IsDirectory)
                    {
                        if (sizeDelta != 0) d.AddSizeDelta(sizeDelta);
                        if (countDelta != 0) d.AddCountDelta(countDelta);
                        pendingAggregateRows[d] = generation;
                        changed = true;
                    }
            }
            if (changed) RefreshAggregatesSoon();
        }

        /// <summary>
        /// Synchronize the searchable directory entries of one NTFS file, whose aggregate
        /// contributions are applied separately through the complete topology delta.
        /// </summary>
        internal static bool CanApplyHardLinkDelta(DriveNodeIndex index, FsEvent change)
            => HardLinkDeltaRejection(index, change) == null;

        internal static string HardLinkDeltaRejection(DriveNodeIndex index, FsEvent change)
        {
            if (!index.TryGetValue(change.FullPath, out var current)) return "canonical path missing";
            if (current.Frn == 0) return "canonical FRN unknown";
            if (change.MetadataNode != null ? !ReferenceEquals(current, change.MetadataNode)
                : current.Frn != change.Frn) return "canonical identity replaced";
            return HardLinkAffectedPaths(change).Any(path =>
                index.TryGetValue(path, out var row) && row.Frn == 0)
                ? "affected path FRN unknown" : null;
        }

        static IEnumerable<string> HardLinkAffectedPaths(FsEvent change)
            => (change.OldLinkPaths ?? Array.Empty<string>())
                .Concat(change.CurrentLinkPaths ?? Array.Empty<string>()).Append(change.FullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase);

        internal static (bool Known, NodeMetadataSnapshot? Snapshot, ulong Frn) ReadHardLinkPath(string path)
        {
            try
            {
                //Distinguish missing from inaccessible: a failed stat must not erase a
                //protected row. The fresh snapshot may belong to a replacement file.
                if (search.Core.NtfsFileMetadataReader.TryReadPath(path, out var frn, out var metadata))
                    return (true, new NodeMetadataSnapshot((FileAttributes)metadata.Attributes,
                        metadata.Size, DateTime.FromFileTime(metadata.LastWriteFileTimeUtc)), frn);
                _ = File.GetAttributes(path);
                return INode.TryReadMetadata(path, out var snapshot) ? (true, snapshot, 0) : (false, null, 0);
            }
            catch (FileNotFoundException) { return (true, null, 0); }
            catch (DirectoryNotFoundException) { return (true, null, 0); }
            catch (IOException) { return (false, null, 0); }
            catch (UnauthorizedAccessException) { return (false, null, 0); }
        }

        internal static void ReconcileHardLinkRows(DriveNodeIndex index, FsEvent change,
            Func<string, (bool Known, NodeMetadataSnapshot? Snapshot, ulong Frn)> read,
            Action<INode, long, long> aggregate, Action<INode, bool> structural)
        {
            //The queued topology's baseline is obsolete. Re-read only its affected paths,
            //and derive contributions from the rows we actually replace, not stale deltas.
            foreach (var path in HardLinkAffectedPaths(change))
            {
                var live = read(path);
                if (!live.Known || live.Snapshot?.IsDirectory == true) continue;
                if (index.TryGetValue(path, out var old))
                {
                    if (old.IsDirectory) continue;
                    if (index.TryRemove(path, row => aggregate(row, -(long)row.Size, -1), out var removed))
                        structural(removed, false);
                }
                if (live.Snapshot is { } snapshot)
                {
                    //Use the freshly read identity, never the possibly stale event FRN.
                    var added = FileNode.Create(path, snapshot, live.Frn);
                    if (ReferenceEquals(index.GetOrAdd(path, added), added))
                    {
                        aggregate(added, (long)added.Size, 1);
                        structural(added, true);
                    }
                }
            }
        }

        internal static void ApplyHardLinkRows(DriveNodeIndex index, FsEvent change,
            Action<INode, bool> structural, Action<INode> metadata)
        {
            // Parent deltas account for the entire topology once. Row changes here
            // must not propagate size/count a second time through their own paths.
            var currentPaths = new HashSet<string>(change.CurrentLinkPaths, StringComparer.OrdinalIgnoreCase);
            foreach (var path in change.OldLinkPaths)
                if (!currentPaths.Contains(path) && index.TryGetValue(path, out var old)
                    && (old.Frn == change.Frn || ReferenceEquals(old, change.MetadataNode))
                    && index.TryRemove(path, out var removed))
                    structural(removed, false);
            foreach (var path in currentPaths)
            {
                if (index.TryGetValue(path, out var row))
                {
                    if (row.Frn != change.Frn && !ReferenceEquals(row, change.MetadataNode)) continue;
                    row.ApplyMetadata(change.MetadataSnapshot.Value);
                    index.Touch(row, row);
                    metadata(row);
                }
                else
                {
                    var added = FileNode.Create(path, change.MetadataSnapshot.Value, change.Frn);
                    row = index.GetOrAdd(path, added);
                    if (ReferenceEquals(row, added)) structural(row, true);
                }
            }
        }

        // Resolve every parent before applying the topology's aggregate contributions.
        bool ApplyHardLinkParentDeltas(IReadOnlyList<HardLinkParentDelta> deltas)
        {
            if (deltas == null) return false;
            if (deltas.Count == 0) return true;
            var roots = new INode[deltas.Count];
            for (var i = 0; i < deltas.Count; i++)
                if (!files.TryGetValue(deltas[i].ParentPath, out roots[i])
                    || !roots[i].IsDirectory)
                {
                    //Package replacement commonly removes an old hard-link parent while
                    //its already queued topology update is waiting. The directory's own
                    //removal discarded that complete aggregate, so its negative delta is
                    //obsolete. A parent that exists but is not indexed (a directory the
                    //package created moments ago) is indexed now - the same thing its
                    //queued create would do - so the delta lands where it belongs.
                    roots[i] = Directory.Exists(deltas[i].ParentPath)
                        ? GetOrAddNew(deltas[i].ParentPath) : null;
                    if (roots[i] != null && (!roots[i].IsDirectory || !roots[i].Exists))
                        return false;
                }

            var generation = Interlocked.Increment(ref aggregateChangeGeneration);
            var changed = false;
            for (var i = 0; i < deltas.Count; i++)
            {
                var delta = deltas[i];
                var root = roots[i];
                if (root == null) continue;
                if (root.PathParent != null || IsDriveRoot(root.FullName))
                {
                    var depth = 0;
                    for (var ancestor = root; ancestor != null && depth++ < 512; ancestor = ancestor.PathParent)
                    {
                        var dir = ResolveCurrentDirectory(ancestor);
                        if (dir?.IsDirectory != true) continue;
                        if (delta.SizeDelta != 0) dir.AddSizeDelta(delta.SizeDelta);
                        if (delta.CountDelta != 0) dir.AddCountDelta(delta.CountDelta);
                        pendingAggregateRows[dir] = generation;
                        changed = true;
                    }
                }
                else
                {
                    for (var path = delta.ParentPath; path != null;
                        path = Path.GetDirectoryName(path))
                        if (files.TryGetValue(path, out var dir) && dir.IsDirectory)
                        {
                            if (delta.SizeDelta != 0) dir.AddSizeDelta(delta.SizeDelta);
                            if (delta.CountDelta != 0) dir.AddCountDelta(delta.CountDelta);
                            pendingAggregateRows[dir] = generation;
                            changed = true;
                        }
                }
            }
            if (changed) RefreshAggregatesSoon();
            return true;
        }

        internal static int ApplySizeDeltaToParentChain(INode node, long delta, Action<INode> markChanged)
            => ApplyAggregateDeltaToParentChain(node, delta, 0, markChanged);

        internal static int ApplyCountDeltaToParentChain(INode node, long delta,
            Action<INode> markChanged)
            => ApplyAggregateDeltaToParentChain(node, 0, delta, markChanged);

        static INode ResolveCurrentDirectory(INode directory)
            => files.TryGetValue(directory, out var current) ? current : null;

        internal static int ApplyAggregateDeltaToParentChain(INode node, long sizeDelta,
            long countDelta, Action<INode> markChanged, Func<INode, INode> resolve = null)
        {
            var changed = 0;
            var depth = 0;
            for (var ancestor = node?.PathParent; ancestor != null && depth++ < 512;
                ancestor = ancestor.PathParent)
            {
                //A preserved child can still point to the previous scan's ancestors.
                //Mutate the currently published directory, including when an intermediate
                //ancestor was removed, and keep walking the original path to its root.
                var dir = resolve == null ? ancestor : resolve(ancestor);
                if (dir?.IsDirectory != true) continue;
                if (sizeDelta != 0) dir.AddSizeDelta(sizeDelta);
                if (countDelta != 0) dir.AddCountDelta(countDelta);
                markChanged?.Invoke(dir);
                changed++;
            }
            return changed;
        }

        int aggregateRefreshQueued; //1 => a row repaint covering all aggregate changes so far is queued
        long aggregateChangeGeneration;
        //Directories whose aggregated size or recursive count changed since the last repaint
        readonly NonBlocking.ConcurrentDictionary<INode, long> pendingAggregateRows = new();
        /// <summary>
        /// Repaint directory rows whose size or Count changed, coalesced to one refresh per
        /// 2s - never per event, which would saturate the dispatcher during change storms.
        /// Only affected rows are repainted (and only when actually on screen).
        /// </summary>
        void RefreshAggregatesSoon()
        {
            if (Interlocked.CompareExchange(ref aggregateRefreshQueued, 1, 0) != 0) return;
            Task.Run(async () =>
            {
                await Task.Delay(2000);
                //Reset before the snapshot: a directory added after the snapshot finds the
                //flag cleared and queues the next round - no aggregate change is ever dropped
                Interlocked.Exchange(ref aggregateRefreshQueued, 0);
                var pending = pendingAggregateRows.ToArray();
                var changed = pending.Select(change => change.Key).ToArray();
                //Remove only the exact generation captured above. If another delete changed
                //the same directory meanwhile, its newer generation remains queued instead
                //of being accidentally consumed by this older repaint batch.
                foreach (var change in pending) ConsumePendingSizeChange(pendingAggregateRows, change);
                if (changed.Length == 0) return;
                if (health?.SuspendAutomaticGridUpdates == true)
                {
                    refreshPending = true;
                    return;
                }
                //Repaint unconditionally: a directory whose aggregate changed usually keeps
                //its row (the drive root is usually the largest aggregate row), and a
                //collection update alone leaves such a row showing its old value. Only rows
                //realized on screen are touched, so this stays cheap under any sort.
                RowsRefreshRequested?.Invoke(changed);
                //Under an aggregate sort the new values can also reorder rows.
                if (IsAggregateSort(sort))
                    await UpdateSmall(changed);
            });
        }

        static bool IsAggregateSort(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length < 2) return false;
            var key = value.Substring(1);
            return key == nameof(INode.Size) || key == nameof(INode.Count);
        }

        /// <summary>
        /// Checks if desired text was found in file
        /// </summary>
        /// <param name="n"></param>
        /// <returns></returns>
        public bool? FoundIn(INode n) => searched.TryGetValue(n, out var v) ? v : null;

        /// <summary>
        /// Files containing the searched text in list order, followed by those beyond the result
        /// window (a capped list is searched as a whole) ordered by path
        /// </summary>
        public INode[] FoundFiles() => FoundFiles(Items, searched);

        internal static INode[] FoundFiles(IEnumerable<INode> items, IEnumerable<KeyValuePair<INode, bool?>> results)
        {
            var found = results.Where(x => x.Value == true && !x.Key.IsDirectory).Select(x => x.Key)
                .ToHashSet(ReferenceEqualityComparer.Instance);
            var shown = items.Where(found.Contains).ToArray();
            found.ExceptWith(shown);
            return shown.Concat(found.Cast<INode>().OrderBy(n => n.FullName, StringComparer.OrdinalIgnoreCase)).ToArray();
        }

        // Keyed by node identity - result rows are the same instances, and no path strings are held
        NonBlocking.ConcurrentDictionary<INode, bool?> searched = new();

        CancellationTokenSource lastFind;

        internal void ClearFind()
        {
            Interlocked.Exchange(ref lastFind, null)?.Cancel();
            // Typing after clearing the markings must not refresh the grid on every key.
            if (LastFind == null) return;
            // A worker finishing a file can still write to the old map.
            searched = new();
            if (Searching) Status = "";
            Searching = false;
            LastFind = null;
            HasFound = false;
            UIRefreshRequested?.Invoke();
        }

        public async Task Find(string text = null, bool caseInsensitive = false, string encoding = "UTF-8")
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                ClearFind();
                return;
            }

            // Validate before starting the progress timer. HEX is raw bytes. Fold only
            // ASCII in the needle, exactly as on the file side (e.g. leave Ř intact).
            var fold = caseInsensitive && encoding != "HEX";
            ReadOnlyMemory<byte> toFind;
            try
            {
                toFind = ConvertSearchTextToBytes(fold ? AsciiToLower(text) : text, encoding);
            }
            catch (ArgumentException ex)
            {
                ClearFind();
                Status = search.L.Format("StatusSearchFailed", ex.Message);
                return;
            }

            using var thisFind = new CancellationTokenSource();
            var token = thisFind.Token;
            Interlocked.Exchange(ref lastFind, thisFind)?.Cancel();
            var results = new NonBlocking.ConcurrentDictionary<INode, bool?>();
            searched = results;
            Searching = true;
            LastFind = new FindQuery(text, caseInsensitive, encoding);
            HasFound = false;
            var watch = Stopwatch.StartNew();

            // Count as files finish. Neither a progress tick nor the final summary
            // needs to copy and group the entire result map on the UI thread.
            int found = 0, missed = 0, failed = 0;
            async Task ReportProgress()
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        var hits = Volatile.Read(ref found);
                        var total = hits + Volatile.Read(ref missed) + Volatile.Read(ref failed);
                        Status = search.L.Format("StatusSearching", text, total, watch.Elapsed.TotalSeconds);
                        HasFound = hits != 0;
                        UIRefreshRequested?.Invoke();
                        await Task.Delay(1000, token);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }

            var progress = ReportProgress();
            string error = null;
            try
            {
                // Enter may have accepted a filter from the history just before searching.
                await userUpdates.Settled();
                if (token.IsCancellationRequested) return;

                // Only snapshot the UI collection if it contains the whole result.
                // A capped grid needs the full filtered index, including off-screen files.
                var fullFilter = itemsTruncated ? nodeFilter : null;
                IEnumerable<INode> visible = fullFilter == null ? Items.Where(n => !n.IsDirectory).ToArray() : null;
                await Task.Run(() =>
                {
                    var nodes = visible ?? files.FilterSnapshot(
                        n => !n.IsDirectory && fullFilter.Matches(n), () => token.IsCancellationRequested,
                        allowPackedCursor: true);
                    if (nodes == null) return;
                    nodes.AsParallel().WithCancellation(token).ForAll(n =>
                    {
                        var match = FindFileContents(n.FullName, toFind, fold,
                            utf16: encoding == "UTF-16", cancellationToken: token);
                        results[n] = match;
                        if (match == true) Interlocked.Increment(ref found);
                        else if (match == false) Interlocked.Increment(ref missed);
                        else Interlocked.Increment(ref failed);
                    });
                }, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                error = search.L.Format("StatusSearchFailed", ex.Message);
            }
            finally
            {
                thisFind.Cancel();
                await progress;
                if (Interlocked.CompareExchange(ref lastFind, null, thisFind) == thisFind)
                {
                    Searching = false;
                    HasFound = found != 0;
                    Status = error ?? search.L.Format("StatusSearchFinished", text, search.L.Text("SearchDone"),
                        found, missed, failed, watch.Elapsed.TotalSeconds);
                    UIRefreshRequested?.Invoke();
                }
            }
        }

        static string AsciiToLower(string text) => string.Create(text.Length, text, (dest, source) =>
        {
            for (int i = 0; i < source.Length; i++)
                dest[i] = source[i] is >= 'A' and <= 'Z' ? (char)(source[i] | 0x20) : source[i];
        });

        /// <summary>
        /// True when the file contains the bytes, null when it cannot be read. caseInsensitive
        /// folds ASCII A-Z. With utf16 only whole UTF-16LE code units are folded - an 'A'..'Z'
        /// low byte at an even file offset with a zero high byte. Folding single bytes would
        /// also change bytes inside other characters: 'Ł' (41 01) would become 'š' (61 01).
        /// </summary>
        internal static bool? FindFileContents(string path, ReadOnlyMemory<byte> search, bool caseInsensitive = false,
            bool utf16 = false, CancellationToken cancellationToken = default)
        {
            const int BlockLength = 1 << 16;
            if (cancellationToken.IsCancellationRequested) return null;
            if (search.IsEmpty) return true;
            if (utf16 && (search.Length & 1) != 0) return false;

            byte[] rented = null;
            try
            {
                // Leave room for at least half a block of new input after the overlap.
                // With a buffer barely larger than the needle, long queries used to
                // copy and rescan tens of KB for every one or two new bytes.
                scoped Span<byte> buffer;
                if (search.Length <= BlockLength / 2)
                    buffer = stackalloc byte[BlockLength];
                else
                {
                    var length = checked(search.Length + BlockLength);
                    rented = ArrayPool<byte>.Shared.Rent(length);
                    buffer = rented.AsSpan(0, length);
                }

                // Share with writers too: logs that are still being written are a typical target.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                var retained = 0;
                while (true)
                {
                    if (cancellationToken.IsCancellationRequested) return null;
                    var read = stream.Read(buffer[retained..]);
                    if (read == 0) return false;
                    var block = buffer[..(retained + read)];

                    if (utf16)
                    {
                        // Only compare aligned code units. A short read can leave a low
                        // byte behind. Retain it and fold it when its high byte arrives.
                        if (caseInsensitive)
                        {
                            for (int i = retained & ~1; i + 1 < block.Length; i += 2)
                                if (block[i] is >= (byte)'A' and <= (byte)'Z' && block[i + 1] == 0)
                                    block[i] |= 0x20;
                        }
                        if (MemoryMarshal.Cast<byte, ushort>(block).IndexOf(
                            MemoryMarshal.Cast<byte, ushort>(search.Span)) >= 0) return true;
                        retained = Math.Min(block.Length, search.Length - 2 + (block.Length & 1));
                    }
                    else
                    {
                        if (caseInsensitive)
                        {
                            // Fast path for ASCII. After the first non-ASCII byte, leave
                            // all UTF-8 multibyte sequences intact and fold only A-Z.
                            Ascii.ToLowerInPlace(block[retained..], out var folded);
                            for (int i = retained + folded; i < block.Length; i++)
                                if (block[i] is >= (byte)'A' and <= (byte)'Z') block[i] |= 0x20;
                        }
                        if (block.IndexOf(search.Span) >= 0) return true;
                        retained = Math.Min(block.Length, search.Length - 1);
                    }
                    block[^retained..].CopyTo(buffer);
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            }
        }

        // Registrations are added on the UI thread and completed on the FS change processing thread => lock
        Dictionary<string, List<TaskCompletionSource<INode>>> OnFileCreated =
            new Dictionary<string, List<TaskCompletionSource<INode>>>(PathText.Comparer);
        Task<INode> WaitForFileCreationIf(string path, Func<bool> p)
        {
            var t = new TaskCompletionSource<INode>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (OnFileCreated)
            {
                if (!OnFileCreated.TryGetValue(path, out var l)) l = OnFileCreated[path] = new List<TaskCompletionSource<INode>>();
                l.Add(t);
            }
            bool created;
            try { created = p(); }
            catch
            {
                RemoveCreationWaiter(path, t);
                throw;
            }
            if (!created)
            {
                RemoveCreationWaiter(path, t);
                t.TrySetCanceled();
            }
            else if (!t.Task.IsCompleted && (File.Exists(path) || Directory.Exists(path)))
            {
                // FileSystemWatcher is a notification mechanism, not a delivery guarantee.
                // Complete from the filesystem after a successful operation so a dropped or
                // coalesced Created event can never leave zip/unzip awaiting forever.
                var node = GetOrAddNew(path);
                RemoveCreationWaiter(path, t);
                t.TrySetResult(node);
            }
            // Indexed above, but only a change event puts the row on the grid - and Linux has
            // no watcher to raise one
            if (created) Extensions.EchoCreated(path);
            return t.Task;
        }

        void RemoveCreationWaiter(string path, TaskCompletionSource<INode> waiter)
        {
            lock (OnFileCreated)
            {
                if (!OnFileCreated.TryGetValue(path, out var waiters)) return;
                waiters.Remove(waiter);
                if (waiters.Count == 0) OnFileCreated.Remove(path);
            }
        }

        OneShotAction fileSystemStart;

        public SearchModel(bool startFileSystem = true)
        {
            DriveSelectionStore.SelectionChanged += DriveSelectionChanged;
            health = new LiveUpdateHealthMonitor(Dispatcher,
                FSChangeProcessor.GetHealthSnapshot,
                FSChangeProcessor.GetRecentEvents,
                () => new HealthWorkState(Loading, Filtering, Searching),
                ApplyLiveUpdateHealth,
                CatchUpLiveGrid);
            FSChangeProcessor.ShouldIndex = DriveSelectionStore.IsEnabled;
            FSChangeProcessor.Lookup = FindByPath;
            FSChangeProcessor.ReconcileDirs = ReconcileDirectories;
            StartMetadataRefreshWorkers();
            fileSystemStart = new OneShotAction(() => FSChangeProcessor.Run(
                (drive, reason) => { _ = InitFromNTFS(drive, reason); },
                async events =>
            {
                //Mutate the index in event order, but publish the complete watcher batch once.
                //Reference sets collapse a hot file's repeated notifications to one grid row.
                var structural = new List<INode>();
                var metadata = new List<INode>();
                var structuralSet = new HashSet<object>(ReferenceEqualityComparer.Instance);
                var metadataSet = new HashSet<object>(ReferenceEqualityComparer.Instance);
                void RecordStructuralNodes(IEnumerable<INode> nodes)
                {
                    foreach (var node in nodes)
                    {
                        if (node == null) continue;
                        metadataSet.Remove(node);
                        if (structuralSet.Add(node)) structural.Add(node);
                    }
                }
                void RecordStructuralNode(INode node) => RecordStructuralNodes(new[] { node });
                void RecordMetadata(INode node)
                {
                    if (node != null && !structuralSet.Contains(node) && metadataSet.Add(node)) metadata.Add(node);
                }

                //Deletes coalesce across the batch until a non-delete needs their effect:
                //their tree removals share ONE index pass and ONE grid update, so deleting
                //nine folders empties nine rows at once instead of one by one, each paced
                //by its own full-index scan.
                var pendingDeletes = new PendingDeletes();
                void FlushDeletes()
                {
                    if (pendingDeletes.Count == 0) return;
                    FSChangeProcessor.ReportActiveStage(pendingDeletes.First, "delete-index");
                    //Discover every tree before mutating anything. USN commonly reports a
                    //directory delete together with deletes of its children; those children
                    //are covered by the directory's stored aggregate and must not each walk
                    //their parent chain as well.
                    var trees = PathText.NewSet();
                    var skipped = new HashSet<FsEvent>(ReferenceEqualityComparer.Instance);
                    foreach (var deleted in pendingDeletes.Events)
                    {
                        var path = deleted.FullPath;
                        var indexed = files.TryGetValue(path, out var i) ? i : null;
                        //The path already belongs to a different file (created or renamed
                        //over the deleted one, its create applied first): this delete is
                        //about the old owner and must not take the new row with it.
                        if (deleted.Frn != 0 && indexed?.Frn is > 0 and var owner
                            && owner != deleted.Frn)
                        {
                            skipped.Add(deleted);
                            continue;
                        }
                        //A USN delete is exact: every descendant has its own ordered record.
                        //Fallback watchers and app echoes remain conservative and uproot the
                        //whole directory because they may report only its root. Archive
                        //members are virtual, so they always need the subtree path.
                        if ((!deleted.DescendantDeletesReported && indexed?.IsDirectory == true)
                            || HasArchiveChildren(indexed))
                            trees.Add(path.TrimEnd(Path.DirectorySeparatorChar,
                                Path.AltDirectorySeparatorChar));
                    }

                    var removed = new List<INode>();
                    var directlyRemoved = new List<INode>();
                    foreach (var deleted in pendingDeletes.Events)
                    {
                        if (skipped.Contains(deleted)) continue;
                        var path = deleted.FullPath;
                        var normalized = path.TrimEnd(Path.DirectorySeparatorChar,
                            Path.AltDirectorySeparatorChar);
                        if (trees.Contains(normalized) || IsBelowPendingTree(normalized, trees))
                            continue;
                        var direct = Remove(path, patchVersion: false);
                        if (direct != null) directlyRemoved.Add(direct);
                    }
                    pendingDeletes.Clear();
                    if (directlyRemoved.Count > 0)
                    {
                        //One immutable cache/version patch for the complete coalesced batch;
                        //cloning its removal overlay once per USN record becomes quadratic.
                        PatchFilesVersion(Array.Empty<INode>(), directlyRemoved);
                        removed.AddRange(directlyRemoved);
                    }
                    if (trees.Count > 0) removed.AddRange(RemoveTrees(trees.ToArray()));
                    RecordStructuralNodes(removed);
                }

                //Independent paths commute inside one watcher batch: their final index and
                //directory-size state is identical regardless of which is applied first.
                //Keep such deletes pending so every deleted directory shares one full-index
                //RemoveTrees pass. Only a create/rename of the same path or one of its
                //ancestors/descendants needs the delete to be visible before it is handled;
                //a change of an item's state needs still less (PendingDeletes.MustPrecede).
                void FlushConflictingDeletes(params string[] paths)
                {
                    if (pendingDeletes.Overlap(paths)) FlushDeletes();
                }

                var changeFailures = new List<(FsEvent Event, Exception Error)>();
                Exception batchMutationFailure = null;
                //A scan publication and one ordered watcher batch are indivisible. The
                //drive-index mutation watermark still preserves batches completed while
                //the scan was reading; this lock only closes the tiny replacement race.
                lock (publishLock)
                {
                    foreach (var e in events)
                    {
                        try
                        {
                        //Status = $"WATCHED {++watched}. changes => last {DateTime.Now.TimeOfDay} {e.FullPath}";
                        FSChangeProcessor.ReportActiveStage(e, e.ChangeType switch
                        {
                            WatcherChangeTypes.Created => "create-stat",
                            WatcherChangeTypes.Changed => e.IsMetadataResult
                                ? "metadata-apply" : "metadata-queue",
                            WatcherChangeTypes.Renamed => "rename-index",
                            WatcherChangeTypes.Deleted => "delete-queue",
                            _ => "event"
                        });
                        switch (e.ChangeType)
                        {
                            case WatcherChangeTypes.Created:
                                //Trace.WriteLine($"+{e.FullPath}");
                                FlushConflictingDeletes(e.FullPath); //A delete of this path must apply first
                                //USN already proved that this exact FRN existed. Index an
                                //identity-safe placeholder immediately (including protected
                                //files), then fill size/time away from the ordered queue.
                                var createHint = e.Frn != 0
                                    ? new NodeMetadataSnapshot(
                                        (FileAttributes)e.NtfsAttributes, 0,
                                        DateTime.MinValue)
                                    : (NodeMetadataSnapshot?)null;
                                RecordStructuralNodes(RemoveStaleOwner(e.FullPath, e.Frn));
                                var node = GetOrAddNew(e.FullPath, createHint, e.Frn);
                                if (e.Frn != 0)
                                    QueueMetadataRefresh(e.FullPath, e.Frn);
                                RecordStructuralNode(node);
                                List<TaskCompletionSource<INode>> tcs = null;
                                lock (OnFileCreated)
                                {
                                    if (OnFileCreated.TryGetValue(e.FullPath, out tcs)) OnFileCreated.Remove(e.FullPath);
                                }
                                if (tcs != null) foreach (var x in tcs) x.TrySetResult(node);
                                break;
                            case WatcherChangeTypes.Changed:
                                //Change attributes and size
                                if (pendingDeletes.MustPrecede(e)) FlushDeletes();
                                if (e.IsServiceState)
                                {
                                    //The Linux service's state of an item: applied without a
                                    //disk read - the user may not be able to make one - and
                                    //against the index as it is now, after what came before
                                    var state = e.MetadataSnapshot.Value;
                                    var known = files.TryGetValue(e.FullPath, out var indexed) ? indexed : null;
                                    var (deleteFirst, indexContent) = PlanServiceState(known, state, e.Content);
                                    if (deleteFirst)
                                    {
                                        pendingDeletes.Add(new FsEvent(WatcherChangeTypes.Deleted, e.FullPath));
                                        FlushDeletes();
                                        known = null;
                                    }
                                    if (known != null)
                                    {
                                        var before = known.IsDirectory ? 0L : (long)known.Size;
                                        known.ApplyMetadata(state);
                                        files.Touch(known, known);
                                        PropagateSizeDelta(known, (known.IsDirectory ? 0L : (long)known.Size) - before);
                                        RecordMetadata(known);
                                    }
                                    else
                                        RecordStructuralNode(GetOrAddNew(e.FullPath, state));
                                    //Moved in from where no change reached this user, or
                                    //listable for the user now: the content arrives with no
                                    //event of its own
                                    if (indexContent)
                                    {
                                        var folder = e.FullPath;
                                        _ = Task.Run(() => Extensions.EchoContent(folder));
                                    }
                                    break;
                                }
                                if (e.IsHardLinkUpdate)
                                {
                                    var current = files.TryGetValue(e.FullPath,
                                        out var indexedCurrent) ? indexedCurrent : null;
                                    //Reject a repair when a newer scan replaced its baseline.
                                    var rejection = HardLinkDeltaRejection(files, e);
                                    if (rejection != null || !ApplyHardLinkParentDeltas(e.HardLinkParentDeltas))
                                    {
                                        //A scan/reconcile replaced the baseline, or parent
                                        //resolution failed. Recover names and aggregates from
                                        //the disk now; emitting a second rename would double
                                        //apply a topology update that succeeded normally.
                                        ReportHardLinkApplySkipped(e, rejection
                                            ?? "hard-link parent delta could not be applied");
                                        ReconcileHardLinkRows(files, e, ReadHardLinkPath,
                                            PropagateAggregateDelta, (row, added) =>
                                            {
                                                if (added) PatchFileAdded(row);
                                                else PatchFileRemoved(row);
                                                RecordStructuralNode(row);
                                            });
                                        break;
                                    }
                                    if (e.CurrentLinkPaths != null)
                                        ApplyHardLinkRows(files, e, (row, added) =>
                                        {
                                            if (added) PatchFileAdded(row);
                                            else PatchFileRemoved(row);
                                            RecordStructuralNode(row);
                                        }, RecordMetadata);
                                    else
                                    {
                                        current.ApplyMetadata(e.MetadataSnapshot.Value);
                                        files.Touch(current, current);
                                        RecordMetadata(current);
                                    }
                                    break;
                                }
                                if (!e.IsMetadataResult)
                                {
                                    //The actual stat runs outside this ordered queue. A
                                    //result returns here carrying the expected node identity,
                                    //so a delete/rename/recreate that won the race cannot be
                                    //overwritten by stale metadata.
                                    QueueMetadataRefresh(e.FullPath, e.Frn);
                                    break;
                                }
                                var snapshot = e.MetadataSnapshot.Value;
                                if (e.MetadataNode != null)
                                {
                                    if (files.TryGetValue(e.FullPath, out var current)
                                        && ReferenceEquals(current, e.MetadataNode))
                                    {
                                        var oldSize = current.IsDirectory ? 0L : (long)current.Size;
                                        current.ApplyMetadata(snapshot);
                                        files.Touch(current, current);
                                        PropagateSizeDelta(current,
                                            (current.IsDirectory ? 0L : (long)current.Size) - oldSize);
                                        RecordMetadata(current);
                                    }
                                }
                                else if (!files.ContainsKey(e.FullPath))
                                    RecordStructuralNode(GetOrAddNew(e.FullPath, snapshot));
                                break;
                            case WatcherChangeTypes.Renamed:
                                //Trace.WriteLine($"{e.OldFullPath}->{e.FullPath}");
                                FlushConflictingDeletes(e.OldFullPath, e.FullPath);
                                //Under watcher buffer pressure ReadDirectoryChangesW can lose one half
                                //of a rename pair; .NET then raises Renamed with an empty name whose
                                //FullPath/OldFullPath is the watcher root. Tree surgery keyed on the
                                //drive root would remove the whole index and re-add it under ghost
                                //paths (1601 times, empty sizes) - rescan the drive instead.
                                if (IsDriveRoot(e.OldFullPath) || IsDriveRoot(e.FullPath))
                                {
                                    _ = InitFromNTFS(FsRoots.RootOf(e.FullPath),
                                        DriveScanReason.MalformedRootRename);
                                    break;
                                }
                                var oldRoot = files.TryGetValue(e.OldFullPath, out var indexedOld) ? indexedOld : null;
                                var renameFrn = e.Frn != 0 ? e.Frn : oldRoot?.Frn ?? 0;
                                //Keep the root identity for both watcher kinds. In particular,
                                //a newly created/renamed USN directory can immediately become
                                //the parent of hard links; targeted repair needs its FRN before
                                //the next MFT scan. Descendants remain compact below.
                                var storedRenameFrn = renameFrn;
                                var renameHint = oldRoot != null
                                    ? NodeMetadataSnapshot.From(oldRoot)
                                    : e.Frn != 0
                                        ? new NodeMetadataSnapshot(
                                            (FileAttributes)e.NtfsAttributes, 0,
                                            DateTime.MinValue)
                                        : (NodeMetadataSnapshot?)null;
                                if (oldRoot?.IsDirectory == true || HasArchiveChildren(oldRoot))
                                {
                                    var removedTree = RemoveTree(e.OldFullPath);
                                    var added = ReindexRenamedTree(e.OldFullPath,
                                        e.FullPath, removedTree, renameHint,
                                        storedRenameFrn,
                                        preserveDescendantFrns: true);
                                    //App echoes can precede the journal. Keep its resolver
                                    //in step so a subsequent child delete needs no disk lookup.
                                    if (e.Frn == 0 && oldRoot?.IsDirectory == true)
                                        FSChangeProcessor.RemapDirectory(renameFrn, e.OldFullPath, e.FullPath);
                                    if (renameFrn != 0)
                                        QueueMetadataRefresh(e.FullPath, renameFrn);
                                    RecordStructuralNodes(removedTree.Concat(added));
                                }
                                else
                                {
                                    //Remove first so a same-directory rename nets to zero on the shared ancestors
                                    var removed = Remove(e.OldFullPath);
                                    RecordStructuralNodes(RemoveStaleOwner(e.FullPath, renameFrn));
                                    var added = GetOrAddNew(e.FullPath, renameHint,
                                        storedRenameFrn);
                                    if (renameFrn != 0)
                                        QueueMetadataRefresh(e.FullPath, renameFrn);
                                    RecordStructuralNodes(new[] { removed, added });
                                }
                                break;
                            case WatcherChangeTypes.Deleted:
                                //Trace.WriteLine($"-{e.FullPath}");
                                //A drive-root delete is a mangled event (see the rename case) - a
                                //really vanished drive is handled by its own scan, never from here
                                if (IsDriveRoot(e.FullPath))
                                {
                                    _ = InitFromNTFS(FsRoots.RootOf(e.FullPath),
                                        DriveScanReason.MalformedRootDelete);
                                    break;
                                }
                                pendingDeletes.Add(e);
                                break;
                        }
                        }
                        catch (Exception ex)
                        {
                            changeFailures.Add((e, ex));
                        }
                    }
                    try { FlushDeletes(); }
                    catch (Exception ex) { batchMutationFailure = ex; }
                }

                foreach (var failure in changeFailures)
                    await Log($"FS change {failure.Event} failed: {failure.Error}");
                if (batchMutationFailure != null)
                    await Log($"FS change batch mutation failed: {batchMutationFailure}");
                try
                {
                    if (events.Length > 0)
                        FSChangeProcessor.ReportActiveStage(events[0], "grid-publish");
                    await UpdateSmall(structural.Concat(metadata), metadataSet.Cast<INode>());
                }
                catch (Exception ex) { await Log($"FS change batch failed: {ex}"); }
            }));
            if (startFileSystem) StartFileSystemProcessing();
        }

        /// <summary>
        /// Start watchers and initial drive scans exactly once. MainWindow calls this at
        /// ApplicationIdle after ContentRendered so WPF's first layout/render cannot be
        /// starved by MFT parsing, watcher replay, or initial grid publication.
        /// </summary>
        internal void StartFileSystemProcessing()
        {
            if (Volatile.Read(ref modelDisposed) != 0) return;
            fileSystemStart?.Run();
        }

        /// <summary>
        /// Publish a batch of added/removed/changed nodes to the grid. Pure removals of any
        /// size leave the published rows in one in-place pass. Small mixed batches use
        /// sorted row surgery; larger batches use one linear merge of the published window.
        /// </summary>
        async Task UpdateSmall(IEnumerable<INode> changed, IEnumerable<INode> metadataOnly = null)
        {
            health?.GridUpdatePending();
            var unique = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var nodeList = new List<INode>();
            foreach (var node in changed)
                if (node != null && unique.Add(node)) nodeList.Add(node);
            //Structural/count and file-size deltas mutate ancestor directory nodes too.
            //They must join an aggregate-sort batch; otherwise the "kept" side of the
            //merge is no longer sorted and directory rows remain at their old positions.
            if (IsAggregateSort(sort))
                foreach (var directory in pendingAggregateRows.Keys)
                    if (directory != null && unique.Add(directory)) nodeList.Add(directory);
            var nodes = nodeList.ToArray();
            if (nodes.Length == 0)
            {
                health?.GridUpdateReflected();
                return;
            }
            //An authoritative query may be traversing the source concurrently. It will
            //replay these identities onto its materialized prefix immediately before UI
            //publication instead of discarding and repeating the multi-million-node query.
            var replayQueued = RecordViewQueryDeltas(nodes);
            //A user query has already installed its requested filter/sort, but the visible
            //window still belongs to the previous query. Mutating that old sorted prefix with
            //the new comparer would corrupt it. The active query journal replays these nodes
            //onto the new authoritative prefix immediately before publication.
            if (Filtering && (filter != liveWindowFilter || sort != liveWindowSort))
            {
                //The event arrived after the publishing query sealed its journal. That
                //callback is already on the dispatcher, so reconcile once it has completed.
                if (!replayQueued) QueueTailReconciliation();
                return;
            }
            if (health?.SuspendAutomaticGridUpdates == true)
            {
                refreshPending = true;
                return;
            }

            //Changed does not alter path-based filter membership. A non-matching node can
            //never be published; under a non-metadata sort a matching node cannot move,
            //so only ask the UI to repaint it if its container is actually realized.
            if (metadataOnly != null)
            {
                var metadata = new HashSet<object>(metadataOnly, ReferenceEqualityComparer.Instance);
                if (metadata.Count > 0)
                {
                    var filterNow = nodeFilter;
                    var mayMove = MetadataSortMayMove(sort);
                    var repaint = new List<INode>();
                    var work = new List<INode>(nodes.Length);
                    foreach (var node in nodes)
                    {
                        if (!metadata.Contains(node))
                        {
                            work.Add(node);
                            continue;
                        }
                        if (!filterNow.Matches(node)) continue;
                        if (mayMove) work.Add(node);
                        else repaint.Add(node);
                    }
                    if (repaint.Count > 0) RowsRefreshRequested?.Invoke(repaint.ToArray());
                    nodes = work.ToArray();
                    if (nodes.Length == 0)
                    {
                        health?.GridUpdateReflected();
                        return;
                    }
                }
            }

            //A real loading storm is covered by the drive's authoritative publish. Do not
            //reset a 100k-row grid while the scan is still producing more changes; small
            //batches below stay live through the targeted path.
            if (DefersLoadingBatch(Loading, nodes.Length))
            {
                refreshPending = true;
                return;
            }
            BatchUpdateOutcome outcome;
            if (UsesIncrementalBatch(nodes.Length))
            {
                outcome = await TryIncrementalUpdate(nodes);
                if (!outcome.Handled && Loading)
                {
                    //Unknown sort/partial view: the final drive publish is authoritative.
                    refreshPending = true;
                    return;
                }
            }
            else
            {
                outcome = await TryBulkIncrementalUpdate(nodes);
            }
            if (outcome.Handled)
            {
                if (outcome.NeedsRefresh) QueueReserveRefill(outcome.NeedsImmediateRefresh);
                //A single huge delete can consume the complete reserve. Keep the latency
                //incident open until the immediate authoritative refill restores 100k rows.
                if (!outcome.NeedsImmediateRefresh) health?.GridUpdateReflected();
                return;
            }

            //Only an invalid/unknown sort or an incomplete authoritative publish can reach
            //this safety path. Ordinary filesystem deltas are handled solely by liveWindow
            //and never scan the multi-million-node source.
            var nf = nodeFilter;
            if (nodes.Any(nf.Matches)) _ = Update();
            else health?.GridUpdateReflected();
        }

        internal static bool UsesIncrementalBatch(int count)
            => count >= 0 && count <= IncrementalBatchLimit;

        internal static bool DefersLoadingBatch(bool loading, int count)
            => loading && !UsesIncrementalBatch(count);

        /// <summary>
        /// A capped grid may temporarily lose rows only at its invisible tail. Refill it once
        /// filesystem activity has been quiet for a moment instead of refiltering millions of
        /// index entries after every cache-file deletion.
        /// </summary>
        void QueueTailReconciliation()
        {
            refreshPending = true;
            Interlocked.Exchange(ref tailReconciliationRequestedAt, Environment.TickCount64);
            if (Interlocked.Exchange(ref tailReconciliationQueued, 1) == 1) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    while (refreshPending && health?.SuspendAutomaticGridUpdates != true)
                    {
                        var requested = Interlocked.Read(ref tailReconciliationRequestedAt);
                        var remaining = TailReconciliationQuietMs
                            - (Environment.TickCount64 - requested);
                        if (remaining > 0) await Task.Delay((int)Math.Min(remaining, int.MaxValue));
                        if (requested != Interlocked.Read(ref tailReconciliationRequestedAt)) continue;
                        if (!refreshPending || health?.SuspendAutomaticGridUpdates == true) return;

                        //The quiet-time delay already supplied the coalescing window.
                        await UpdateCore(null, null, healthRecovery: false, skipDataDebounce: true);
                        return;
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref tailReconciliationQueued, 0);
                    //Close the race where a new tail hole arrived between the final timestamp
                    //check and releasing the ownership bit.
                    if (refreshPending && health?.SuspendAutomaticGridUpdates != true
                        && Environment.TickCount64 - Interlocked.Read(ref tailReconciliationRequestedAt)
                            < TailReconciliationQuietMs)
                        QueueTailReconciliation();
                }
            });
        }

        /// <summary>
        /// Replenish only the private result reserve after filesystem quiet. The visible
        /// prefix is already exact, so this request deliberately does not set refreshPending
        /// or report the grid as stale while it waits.
        /// </summary>
        void QueueReserveRefill(bool urgent = false)
        {
            Volatile.Write(ref reserveRefillNeeded, 1);
            if (urgent) Volatile.Write(ref reserveRefillUrgent, 1);
            Interlocked.Exchange(ref reserveRefillRequestedAt, Environment.TickCount64);
            if (Interlocked.Exchange(ref reserveRefillQueued, 1) == 1) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    while (Volatile.Read(ref reserveRefillNeeded) != 0)
                    {
                        var requested = Interlocked.Read(ref reserveRefillRequestedAt);
                        if (Volatile.Read(ref reserveRefillUrgent) == 0)
                        {
                            var remaining = TailReconciliationQuietMs
                                - (Environment.TickCount64 - requested);
                            //Short slices let a later reserve-exhausting batch upgrade an
                            //already queued quiet refill without waiting the full 2.5 seconds.
                            if (remaining > 0)
                            {
                                await Task.Delay((int)Math.Min(remaining, 100));
                                continue;
                            }
                            if (requested != Interlocked.Read(ref reserveRefillRequestedAt)) continue;
                        }
                        if (Volatile.Read(ref reserveRefillNeeded) == 0
                            || health?.SuspendAutomaticGridUpdates == true) return;

                        await UpdateCore(null, null, healthRecovery: false, skipDataDebounce: true);
                        return;
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref reserveRefillQueued, 0);
                    if (Volatile.Read(ref reserveRefillNeeded) != 0
                        && health?.SuspendAutomaticGridUpdates != true
                        && (Volatile.Read(ref reserveRefillUrgent) != 0
                            || Environment.TickCount64 - Interlocked.Read(ref reserveRefillRequestedAt)
                                < TailReconciliationQuietMs))
                        QueueReserveRefill(Volatile.Read(ref reserveRefillUrgent) != 0);
                }
            });
        }

        internal static bool ConsumePendingSizeChange(
            NonBlocking.ConcurrentDictionary<INode, long> pending,
            KeyValuePair<INode, long> change)
            => pending.TryRemove(change);

        /// <summary>Whether a deleted path is covered by a directory delete in this batch.</summary>
        internal static bool IsBelowPendingTree(string path, IReadOnlySet<string> trees)
        {
            if (string.IsNullOrEmpty(path) || trees == null || trees.Count == 0) return false;
            for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent);
                parent = Path.GetDirectoryName(parent))
                if (trees.Contains(parent.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar))) return true;
            return false;
        }

        /// <summary>
        /// Whether applying one path mutation before another can affect its meaning. Sibling
        /// paths do not overlap even when they share a parent; equal paths and ancestor/
        /// descendant pairs do. Inputs are watcher paths and therefore already absolute.
        /// </summary>
        internal static bool PathsOverlap(string first, string second)
        {
            if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second)) return false;
            first = first.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            second = second.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (PathText.Equal(first, second)) return true;
            return IsDescendantPath(first, second) || IsDescendantPath(second, first);
        }

        static bool IsDescendantPath(string path, string ancestor)
            => path.Length > ancestor.Length
            && path.StartsWith(ancestor, PathText.Comparison)
            && (path[ancestor.Length] == Path.DirectorySeparatorChar
                || path[ancestor.Length] == Path.AltDirectorySeparatorChar);

        /// <summary>
        /// True for "C:\" (any drive/watcher root) and for null/empty. Watcher events carrying
        /// such a path are half-delivered renames/deletes - ReadDirectoryChangesW lost the other
        /// half of the pair to buffer pressure and .NET substituted the watcher root.
        /// </summary>
        internal static bool IsDriveRoot(string path)
            => string.IsNullOrEmpty(path) || FsRoots.IsRoot(path);

        /// <summary>
        /// Find file by name
        /// WARN: Slow implementation
        /// </summary>
        /// <param name="name"></param>
        /// <returns></returns>
        public static string FindFile(string name) => files.FilterSnapshot(
            x => !x.IsDirectory && x.NameSpan.Equals(name, StringComparison.OrdinalIgnoreCase),
            null, allowPackedCursor: true).FirstOrDefault()?.FullName;

        public static string FindFile(params string[] names)
        {
            foreach (var name in names)
            {
                var path = FindFile(name);
                if (path != null) return path;
            }
            return null;
        }

        public static string FindExe(params string[] names)
        {
            foreach (var name in names)
            {
                var path = exes?.AsParallel().FirstOrDefault(n =>
                NodePath.LeafEquals(n, name) &&
                // do not get development exes
                !NodePath.HasPathComponent(n, "debug") &&
                !NodePath.HasPathComponent(n, "obj"))?.FullName;

                if (path != null) return path;
            }
            return null;
        }

        // Per-drive pending scan requests - each drive loads and publishes independently, so a
        // hung network walk can never gate an NTFS drive's results or block its refresh
        readonly NonBlocking.ConcurrentDictionary<string, DriveScanRequestAccumulator> driveRequests =
            new(PathText.Comparer);
        // Per-drive load origin for the status tooltip - survives across scans
        readonly NonBlocking.ConcurrentDictionary<string, MftOrigin> origins = new(PathText.Comparer);
        readonly ConcurrentDictionary<string, string> unavailableDrives = new(PathText.Comparer);
        readonly ConcurrentDictionary<string, CancellationTokenSource> driveRetries = new(PathText.Comparer);
        readonly ConcurrentDictionary<string, CancellationTokenSource> activeDriveScans = new(PathText.Comparer);
        readonly ConcurrentDictionary<string, string> driveLogStates = new(PathText.Comparer);
        internal const int DriveRetryDelayMs = 15000;
        int modelDisposed;
        readonly object publishLock = new();     //Serializes finished-drive merges into files
        readonly object loadStatusLock = new();  //Guards the load burst bookkeeping below
        readonly SemaphoreSlim constrainedRescan = new(1, 1);
        int scanningDrives;                      //Number of drives currently scanning
        long loadingNodes;                       //Nodes streamed in by running scans, not yet published to files
        Stopwatch loadWatch;                     //Duration of the load burst (first drive in => last drive out)
        CancellationTokenSource loadProgress;
        Task loadProgressTask;
        bool compactAfterBurst;                  //A scan of this burst was not a background refresh
        // When each indexed drive's last completed scan started (UTC) - the age of its index
        readonly NonBlocking.ConcurrentDictionary<string, DateTime> scannedAt = new(PathText.Comparer);
        // When the scan running on a drive started (UTC) - the age its index will have
        readonly NonBlocking.ConcurrentDictionary<string, DateTime> scanStartedAt = new(PathText.Comparer);

        /// <summary>
        /// A drive nobody watches (Linux) is rescanned once its index is this old and the user
        /// comes back to the window. A warm background rescan of 4.5 million entries on four
        /// drives takes about 4 s and does not stall the window.
        /// </summary>
        internal static readonly TimeSpan UnwatchedRefreshAge = TimeSpan.FromMinutes(2);

        /// <summary>
        /// "Changes not tracked · indexed at 14:32" while an indexed drive has no live change
        /// source; null hides it
        /// </summary>
        public string UnwatchedStatus { get; private set; }

        /// <summary>Which drives are not tracked and how they get refreshed</summary>
        public string UnwatchedStatusTooltip { get; private set; }

        /// <summary>
        /// The user is back in the window: rescan each drive without live change tracking
        /// whose index is older than UnwatchedRefreshAge. A background rescan - fewer walk
        /// threads and no blocking memory compaction afterwards (a second-long freeze of the
        /// window the user has just switched to). A drive still in a scan that started too
        /// long ago gets its request too: the scan coalesces it into one rerun after it ends,
        /// since its walk may have passed a folder before the folder changed.
        /// </summary>
        public void RefreshUnwatchedDrives()
        {
            if (Volatile.Read(ref modelDisposed) != 0) return;
            //Off the UI thread: asking the file system service may take a moment
            _ = Task.Run(() =>
            {
                //The Linux service started (or was installed) meanwhile: watch through it -
                //the rescan that comes with the new source covers what changed until now
                var rewatched = PathText.NewSet();
                if (LinuxService.LinuxServiceClient.Installed)
                    foreach (var root in FSChangeProcessor.UnwatchedRoots())
                        if (LinuxService.LinuxServiceClient.WouldWatch(root))
                        {
                            $"drive {root}: the file system service is available => watching through it".Debug();
                            rewatched.Add(root);
                            FSChangeProcessor.RefreshDrive(root, DriveScanReason.ServiceAvailable);
                        }
                foreach (var root in DrivesToRefresh(scannedAt, scanStartedAt, DateTime.UtcNow,
                    UnwatchedRefreshAge, root => FSChangeProcessor.IsUnwatched(root) && !rewatched.Contains(root),
                    root => unavailableDrives.ContainsKey(FsRoots.KeyOf(root))))
                {
                    $"drive {root} index older than {UnwatchedRefreshAge.TotalMinutes:0.#} min and not watched => background rescan".Debug();
                    _ = InitFromNTFS(root, DriveScanReason.UnwatchedRefresh);
                }
            });
        }

        /// <param name="scannedAt">Start of each drive's last completed scan</param>
        /// <param name="running">
        /// Start of each running scan - the index it publishes is as fresh as that. A drive
        /// still in its first scan is only here: a long one (a cold disk) gets its rerun too.
        /// </param>
        /// <param name="waitingForRetry">The drive is unavailable and retries on its own</param>
        internal static string[] DrivesToRefresh(IEnumerable<KeyValuePair<string, DateTime>> scannedAt,
            IEnumerable<KeyValuePair<string, DateTime>> running, DateTime utcNow, TimeSpan age,
            Func<string, bool> unwatched, Func<string, bool> waitingForRetry)
        {
            var newest = new Dictionary<string, DateTime>(PathText.Comparer);
            foreach (var (root, at) in scannedAt.Concat(running))
                if (!newest.TryGetValue(root, out var known) || at > known) newest[root] = at;
            return newest
                .Where(pair => unwatched(pair.Key) && !waitingForRetry(pair.Key)
                    //A clock set back would otherwise hold the refresh off until it catches up
                    && (utcNow - pair.Value >= age || utcNow < pair.Value))
                .Select(pair => pair.Key)
                .ToArray();
        }

        void UpdateUnwatchedStatus()
        {
            //Drives finish their scans concurrently - the last one to set the texts has to
            //be the one that read the newest times
            lock (scannedAt)
            {
                var unwatched = scannedAt.Where(pair => FSChangeProcessor.IsUnwatched(pair.Key)).ToArray();
                (UnwatchedStatus, UnwatchedStatusTooltip) = UnwatchedStatusTexts(unwatched, DateTime.Now);
            }
        }

        /// <param name="unwatched">Unwatched drives and the UTC start of their last scan</param>
        /// <param name="now">Local now - the time alone for today, else date and time</param>
        internal static (string Status, string Tooltip) UnwatchedStatusTexts(
            IReadOnlyCollection<KeyValuePair<string, DateTime>> unwatched, DateTime now)
        {
            if (unwatched.Count == 0) return (null, null);
            var oldest = unwatched.Min(pair => pair.Value).ToLocalTime();
            var at = oldest.ToString(oldest.Date == now.Date ? "t" : "g", CultureInfo.CurrentCulture);
            var roots = string.Join(", ", unwatched.Select(pair => pair.Key).OrderBy(root => root, StringComparer.Ordinal));
            return (search.L.Format("StatusUnwatched", at),
                search.L.Format("StatusUnwatchedTooltip", roots, (int)UnwatchedRefreshAge.TotalMinutes));
        }

        // A replacement needs room for a second index and its temporary buffers.
        // Stagger local F12 scans if that could use half the GC budget (roughly
        // 2.5 times the current heap) or cross the GC's high memory threshold.
        internal static bool StaggerRescans(long heap, long budget, long load, long high)
            => heap > 0 && (budget > 0 && heap >= budget / 5
                || high > 0 && high - load <= heap + heap / 2);

        /// <summary>
        /// Refresh one drive. Concurrent requests for it coalesce into a single
        /// scan. Network drives always remain independent of other drives.
        /// </summary>
        Task InitFromNTFS(string root, DriveScanReason reason)
        {
            var pending = driveRequests.GetOrAdd(root, _ => new DriveScanRequestAccumulator());
            //The already queued/running scan of this drive covers this request too
            if (!pending.Add(reason)) return Task.CompletedTask;
            return Task.Run(async () =>
            {
                BeginDriveScan();
                try
                {
                    while (true)
                    {
                        var scanWatch = Stopwatch.StartNew();
                        var scanCts = new CancellationTokenSource();
                        activeDriveScans[root] = scanCts;
                        var scanToken = scanCts.Token;
                        await Task.Delay(500); //Batch the burst of watcher (re)starts
                        var requested = pending.Snapshot();
                        var requestSummary = requested.Summary;
                        var background = requested.Reasons.Keys.All(r => r == DriveScanReason.UnwatchedRefresh);
                        if (!background) lock (loadStatusLock) compactAfterBurst = true;
                        //A request arriving from now on is not covered by this scan
                        var startedAt = DateTime.UtcNow;
                        scanStartedAt[root] = startedAt;
                        $"drive {root} scan started (covering {requested.Total} requests: {requestSummary})".Debug();
                        await Log($"Drive {root} scan started: requests={requested.Total}; reasons={requestSummary}");
                        var key = FsRoots.KeyOf(root);
                        var streamed = 0L;
                        var drivePublished = false;
                        Task deferredCancellationWork = null;
                        MftOrigin? timingOrigin = null;
                        MftLoadTiming? mftTiming = null;
                        var timingNodes = 0;
                        var liveMutationWatermark = long.MaxValue;
                        var frnMutationWatermark = long.MaxValue;
                        var holdsRescanSlot = false;
                        long sourceMs = 0, indexMs = 0, publishMs = 0, gridMs = 0;
                        try
                        {
                            scanToken.ThrowIfCancellationRequested();
                            var prepared = DriveNodeIndex.Empty;
                            IFrnNodeSource frnNodes = null;
                            IReadOnlyList<INode> denseNodes = null;
                            var drive = new DriveInfo(root);
                            var hasExplicitSelection = DriveSelectionStore.TryGetExplicit(root,
                                out var explicitlyEnabled);
                            var keepExisting = false;
                            string skip;
                            if (hasExplicitSelection && !explicitlyEnabled)
                                skip = "not selected for indexing";
                            else if (!hasExplicitSelection && FsRoots.TypeOfRoot(root) == DriveType.Network)
                                //An unknown network drive is opt-in. Do not even probe/reconnect
                                //the SMB mapping until the user explicitly selects it.
                                skip = "not selected for indexing";
                            else if (!DriveAvailability.IsReady(drive))
                            {
                                skip = "not ready";
                                //A transiently disconnected selected mapping is not an empty
                                //drive. Keep its last good index and retry source setup + scan;
                                //publishing an empty replacement made P:/S: randomly disappear.
                                keepExisting = hasExplicitSelection && explicitlyEnabled;
                                if (keepExisting)
                                {
                                    unavailableDrives[key] = search.L.Text("DriveUnavailableRetrying");
                                    ScheduleDriveRetry(root);
                                    ReportDriveState(root, "not ready; retry scheduled");
                                }
                            }
                            else if (!DriveSelectionStore.IsEnabled(root))
                                skip = "not selected for indexing";
                            else
                                skip = null;
                            if (skip == null)
                            {
                                CancelDriveRetry(root);
                                unavailableDrives.TryRemove(key, out _);
                                if (requested.Reasons.ContainsKey(DriveScanReason.ManualRefresh)
                                    && files.ContainsKey(root) && drive.DriveType == DriveType.Fixed)
                                {
                                    var gc = GC.GetGCMemoryInfo();
                                    if (StaggerRescans(GC.GetTotalMemory(false), gc.TotalAvailableMemoryBytes,
                                        gc.MemoryLoadBytes, gc.HighMemoryLoadThresholdBytes))
                                    {
                                        // Wait before taking the mutation watermark. Bound
                                        // the wait even if a local device stops responding.
                                        holdsRescanSlot = await constrainedRescan.WaitAsync(
                                            TimeSpan.FromSeconds(15), scanToken);
                                    }
                                }
                                var phase = Stopwatch.StartNew();
                                //Pair both live overlays with the instant before the disk
                                //snapshot starts. Any later create/rename/delete/metadata
                                //mutation may be newer than the scan and must survive it -
                                //including the removal of an entry the current base never
                                //held, which the index keeps as a tombstone while the
                                //snapshot is pending.
                                liveMutationWatermark = files.BeginSnapshot(root);
                                frnMutationWatermark =
                                    FSChangeProcessor.CaptureFrnMutationVersion(root);
                                //A canceled walk (drive deselected, app closing) ends inside the
                                //app's own code: thrown out of the Task.Run delegate, it stopped the
                                //debugger as "not handled in user code" on every canceled scan. The
                                //check after the wait turns it back into the cancellation.
                                var sourceTask = Task.Run(() =>
                                {
                                    try { return DriveEntries(drive, scanToken, background); }
                                    catch (OperationCanceledException) when (scanToken.IsCancellationRequested)
                                    {
                                        return default;
                                    }
                                });
                                DriveEntryResult source;
                                try
                                {
                                    source = await sourceTask.WaitAsync(scanToken);
                                    scanToken.ThrowIfCancellationRequested(); //Never publish a canceled walk
                                }
                                catch (OperationCanceledException)
                                {
                                    ObserveAbandoned(sourceTask);
                                    deferredCancellationWork = sourceTask;
                                    throw;
                                }
                                var entries = source.Entries;
                                var origin = source.Origin;
                                sourceMs = phase.ElapsedMilliseconds;
                                timingOrigin = origin;
                                frnNodes = entries as IFrnNodeSource;
                                mftTiming = frnNodes?.LoadTiming;
                                denseNodes = frnNodes?.DenseNodes;
                                //The scan is almost entirely immutable. Build one compact table
                                //containing only dense-array indexes; live mutations use a small overlay.
                                phase.Restart();
                                (prepared, streamed) = PrepareDriveIndex(entries, denseNodes, scanToken);
                                indexMs = phase.ElapsedMilliseconds;
                                origins[key] = origin;
                                scanToken.ThrowIfCancellationRequested();
                                //Drain the events that were already translated. The short
                                //publish lock below then makes each concurrent batch land
                                //entirely before or after the shard replacement.
                                await FSChangeProcessor.DrainQueuedChanges(root)
                                    .WaitAsync(scanToken);
                                phase.Restart();
                                drivePublished = PublishDrive(root, prepared, streamed, frnNodes,
                                    liveMutationWatermark, frnMutationWatermark);
                                publishMs = phase.ElapsedMilliseconds;
                                timingNodes = prepared.Count;
                                ReportDriveState(root, $"loaded {prepared.Count} entries via {origin}");
                                scannedAt[root] = startedAt;
                                UpdateUnwatchedStatus();
                                streamed = 0; //Deducted from the loading counter at the publish
                            }
                            else
                            {
                                $"drive {root} {skip} => {(keepExisting ? "keeping the last index and retrying" : "entries are dropped")}".Debug();
                                if (!keepExisting)
                                {
                                    CancelDriveRetry(root);
                                    unavailableDrives.TryRemove(key, out _);
                                    origins.TryRemove(key, out _);
                                    drivePublished = PublishDrive(root, prepared); //Explicitly disabled => prune stale entries
                                    ReportDriveState(root, skip);
                                    if (scannedAt.TryRemove(root, out _)) UpdateUnwatchedStatus();
                                }
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            ReportDriveState(root, "load canceled");
                            $"drive {root} load canceled by selection change".Debug();
                        }
                        catch (Exception e)
                        {
                            //A failed selected network scan keeps the last good entries and
                            //gets another bounded attempt instead of silently vanishing forever.
                            if (DriveSelectionStore.TryGetExplicit(root, out var enabled) && enabled)
                            {
                                unavailableDrives[key] = search.L.Text("DriveScanFailedRetrying");
                                ScheduleDriveRetry(root);
                                ReportDriveState(root, $"scan failed; retry scheduled ({e.Message})");
                            }
                            $"drive {root} scan failed: {e.Message}".Debug();
                        }
                        finally
                        {
                            if (holdsRescanSlot) constrainedRescan.Release();
                            Interlocked.Add(ref loadingNodes, -streamed); //Not published => not counted by files
                            files.EndSnapshot(root); //No-op after a publication; releases a skipped/failed scan
                            scanStartedAt.TryRemove(root, out _);
                        }

                        //Update filtered files
                        if (drivePublished && !scanToken.IsCancellationRequested)
                        {
                            var phase = Stopwatch.StartNew();
                            //The one-second change-batching delay is for bursts of file system
                            //events; a published drive is shown at once (it was most of "grid")
                            var updateTask = UpdateCore(null, null, healthRecovery: false,
                                skipDataDebounce: true);
                            try
                            {
                                await updateTask.WaitAsync(scanToken);
                                //An already queued refresh may carry this drive instead - "grid"
                                //ends when the rows are really published, as "Loaded" does
                                await dataRefreshPublished.WaitAsync(scanToken);
                                DriveLoaded?.Invoke();
                            }
                            catch (OperationCanceledException)
                            {
                                ObserveAbandoned(updateTask);
                                deferredCancellationWork = deferredCancellationWork == null
                                    ? updateTask : Task.WhenAll(deferredCancellationWork, updateTask);
                            }
                            gridMs = phase.ElapsedMilliseconds;
                        }
                        if (timingOrigin.HasValue && !scanToken.IsCancellationRequested)
                            ReportDriveTiming(root, timingOrigin.Value, timingNodes,
                                sourceMs, indexMs, publishMs, gridMs, scanWatch.ElapsedMilliseconds,
                                mftTiming);

                        ((ICollection<KeyValuePair<string, CancellationTokenSource>>)activeDriveScans)
                            .Remove(new KeyValuePair<string, CancellationTokenSource>(root, scanCts));
                        if (deferredCancellationWork == null) scanCts.Dispose();
                        else _ = deferredCancellationWork.ContinueWith(t =>
                        {
                            _ = t.Exception;
                            scanCts.Dispose();
                        },
                            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);

                        //Quit when no new request for this drive arrived during the scan
                        if (pending.Complete(requested)) return;
                        var rerun = pending.Snapshot();
                        $"drive {root} scan rerun: {rerun.Total} requests arrived during the scan ({rerun.Summary})".Debug();
                        await Log($"Drive {root} scan rerun queued: requests={rerun.Total}; reasons={rerun.Summary}");
                    }
                }
                finally
                {
                    if (activeDriveScans.TryRemove(root, out var active))
                    {
                        try { active.Cancel(); } catch { }
                        active.Dispose();
                    }
                    await EndDriveScan();
                }
            });
        }

        void ScheduleDriveRetry(string root)
        {
            if (Volatile.Read(ref modelDisposed) != 0
                || !DriveSelectionStore.TryGetExplicit(root, out var enabled) || !enabled) return;
            var cts = new CancellationTokenSource();
            if (!driveRetries.TryAdd(root, cts))
            {
                cts.Dispose();
                return;
            }

            _ = Task.Run(async () =>
            {
                try { await Task.Delay(DriveRetryDelayMs, cts.Token); }
                catch (OperationCanceledException) { return; }

                var pair = new KeyValuePair<string, CancellationTokenSource>(root, cts);
                if (!((ICollection<KeyValuePair<string, CancellationTokenSource>>)driveRetries).Remove(pair))
                    return;
                cts.Dispose();
                if (Volatile.Read(ref modelDisposed) == 0
                    && DriveSelectionStore.TryGetExplicit(root, out enabled) && enabled)
                {
                    //Probe while the app remains in its normal Loaded state. Only a mapping
                    //that can now reconnect starts watcher setup and a visible drive scan;
                    //an offline share therefore does not make the status bar pulse forever.
                    var ready = false;
                    try { ready = DriveAvailability.IsReady(new DriveInfo(root)); } catch { }
                    if (ready) FSChangeProcessor.RefreshDrive(root, DriveScanReason.Retry);
                    else ScheduleDriveRetry(root);
                }
            });
        }

        void DriveSelectionChanged(IReadOnlyList<string> changedRoots)
        {
            foreach (var root in changedRoots.Distinct(PathText.Comparer))
            {
                if (!DriveSelectionStore.TryGetExplicit(root, out var enabled) || enabled) continue;
                if (activeDriveScans.TryGetValue(root, out var scan))
                {
                    try { scan.Cancel(); } catch (ObjectDisposedException) { }
                    ReportDriveState(root, "load cancellation requested");
                }
                CancelDriveRetry(root);
            }
        }

        void CancelDriveRetry(string root)
        {
            if (!driveRetries.TryRemove(root, out var cts)) return;
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        void ReportDriveState(string root, string state)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(state)) return;
            if (driveLogStates.TryGetValue(root, out var previous) && previous == state) return;
            driveLogStates[root] = state;
            _ = Log($"Drive {root} {state}");
        }

        void ReportDriveTiming(string root, MftOrigin origin, int nodes,
            long sourceMs, long indexMs, long publishMs, long gridMs, long totalMs,
            MftLoadTiming? mft)
            => _ = Log($"Drive {root} timing: source={origin} {sourceMs}ms; "
                + $"index={indexMs}ms; publish={publishMs}ms; grid={gridMs}ms; "
                + $"total={totalMs}ms; nodes={nodes}"
                + (mft.HasValue
                    ? $"; MFT(read/parse={mft.Value.ReadParseMs}ms, link={mft.Value.LinkMs}ms, "
                        + $"sizes/dir-hash={mft.Value.AggregateDirectoryHashMs}ms, "
                        + $"file-hash/dense={mft.Value.FileHashDenseMs}ms, "
                        + $"names={mft.Value.UniqueNames}/{mft.Value.NamesSeen}, "
                        + $"dedup={mft.Value.NameBytesSaved / 1048576d:F1}MiB)"
                    : ""));

        static void ObserveAbandoned(Task task)
            => _ = task.ContinueWith(t => _ = t.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted
                    | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        (DriveNodeIndex.PreparedDrive Index, long Streamed) PrepareDriveIndex(
            IEnumerable<INode> nodes, IReadOnlyList<INode> denseNodes,
            CancellationToken cancellationToken)
        {
            IEnumerable<INode> source = denseNodes ?? nodes;
            int count;
            if (source is PackedRows packed)
                count = packed.Count;
            else if (!source.TryGetNonEnumeratedCount(out count))
            {
                var materialized = new List<INode>();
                var seen = 0;
                foreach (var node in source)
                {
                    if ((seen++ & 0x0FFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    materialized.Add(node);
                }
                source = materialized;
                denseNodes ??= materialized;
                count = materialized.Count;
            }

            if (count == 0) return (DriveNodeIndex.Empty, 0);
            Interlocked.Add(ref loadingNodes, count);
            try
            {
                var index = DriveNodeIndex.PrepareDrive(source, denseNodes, cancellationToken);
                return (index, count);
            }
            catch
            {
                Interlocked.Add(ref loadingNodes, -count);
                throw;
            }
        }

        /// <summary>
        /// Swap one drive's subtree in the shared index: everything indexed under the drive is
        /// replaced by the fresh scan while all other drives' entries stay untouched. A finished
        /// drive shows immediately - a fast MFT drive never waits on the slowest drive's walk.
        /// </summary>
        bool PublishDrive(string root, DriveNodeIndex.PreparedDrive prepared,
            long streamed = 0, IEnumerable<INode> frnNodes = null,
            long preserveMutationsAfter = long.MaxValue,
            long preserveFrnMutationsAfter = long.MaxValue)
        {
            //Nothing new and nothing indexed under the drive => skip the subtree swap
            //(the common case for skipped/deselected drives on every refresh)
            if (prepared.IsEmpty && !files.ContainsKey(root))
            {
                Interlocked.Add(ref loadingNodes, -streamed);
                return false;
            }
            lock (publishLock)
            {
                BeginBulkFilesMutation();
                try
                {
                    //The completed immutable set was prepared outside the publication lock.
                    //Publish it by replacing one shard; live changes start in a fresh overlay.
                    files.ReplaceDrive(root, prepared, preserveMutationsAfter, ExistsOnDisk);
                    //files counts the streamed nodes from this very moment => deduct them from the
                    //streaming counter in the same breath, or the loading status double-counts them
                    //for as long as the archive re-add and exe recompute below take
                    Interlocked.Add(ref loadingNodes, -streamed);

                    // Re-add previously expanded archives that still exist
                    var zn = zipNodes.ToArray();
                    zipNodes.Clear();
                    zn.Select(x => x.ZIP.FullName).Distinct().OrderBy(x => x).ForEach(x =>
                      {
                          if (files.TryGetValue(x, out var n)) AddArchive(n);
                      });

                    //The FRN resolver is a second view of the same snapshot. Preserve its
                    //post-watermark path/link overrides in the same atomic publication so
                    //a create followed by a quick rename cannot lose its old path here.
                    FSChangeProcessor.PopulateFrnMap(root, frnNodes ?? prepared.Values,
                        preserveFrnMutationsAfter);
                }
                finally
                {
                    //Invalidate membership caches even when an exceptional drive node aborts
                    //the replacement, then expose the completed bulk epoch to waiting queries.
                    BumpFilesVersion();
                    EndBulkFilesMutation();
                }
            }
            // Only Windows resolves installed programs from the file index.
            // Linux uses PATH. Avoid a concurrent full scan of all drives for
            // every single drive publication, especially during F12.
            if (OperatingSystem.IsWindows())
                exes = files.ExecutableSnapshot().ToArray();
            Apps.RefreshInstalledApplications();
            LoadStatusTooltip = OriginsInfo(origins).Trim();
            return true;
        }

        /// <summary>
        /// First drive of a load burst => show the loading status and start its ticker
        /// </summary>
        void BeginDriveScan()
        {
            lock (loadStatusLock)
            {
                if (++scanningDrives != 1) return;
                Loading = true;
                LoadStatusTooltip = null;
                ntfsWalked = false;
                loadWatch = Stopwatch.StartNew();
                loadProgress = new CancellationTokenSource();
                var ct = loadProgress.Token;
                var watch = loadWatch;
                //A dedicated thread, not an async pool loop: the drive walks can saturate the
                //thread pool at startup and a starved ticker freezes the status at "0 files - 0s"
                //(LoadStatus binds via INPC => no UI refresh needed)
                loadProgressTask = Task.Factory.StartNew(() =>
                {
                    while (!ct.IsCancellationRequested)
                    {
                        //The larger of indexed vs streaming-in: their sum would double-count a
                        //rescan, whose fresh nodes replace indexed ones instead of adding to them
                        var count = Math.Max(files.Count, Volatile.Read(ref loadingNodes));
                        LoadStatus = search.L.Format("StatusLoadingDrives", count, (int)watch.Elapsed.TotalSeconds);
                        ct.WaitHandle.WaitOne(1000);
                    }
                }, TaskCreationOptions.LongRunning);
            }
        }

        /// <summary>
        /// Last drive of a load burst => final status + memory cleanup. Drives still scanning
        /// (e.g. a hung network walk) keep the ticker alive without blocking anything else.
        /// </summary>
        async Task EndDriveScan()
        {
            Task ticker;
            Stopwatch watch;
            bool compact;
            lock (loadStatusLock)
            {
                if (--scanningDrives != 0) return;
                loadProgress.Cancel();
                ticker = loadProgressTask;
                watch = loadWatch;
                Loading = false;
                compact = compactAfterBurst;
                compactAfterBurst = false;
            }
            await ticker;
            //The scan's last Update may have been covered by an already queued refresh =>
            //report "Loaded" only once the refreshed results are actually on the grid
            await dataRefreshPublished;
            LoadStatus = search.L.Format("StatusLoadedDrives", files.Count, watch.Elapsed.TotalSeconds);
            LoadStatusTooltip = OriginsInfo(origins).Trim();
            LoadStatus.Debug();
            // Clean freed memory. The compacting collection stops the whole process for about a
            // second with a few million entries - a background refresh (the user has just
            // switched to the window) frees the replaced index with a background collection
            // instead; left to the GC's own pace, each refresh added about 1.5 GB until the
            // process held 4.7 GB instead of 1.8 GB.
            if (compact) GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            else GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
            if (health?.SuspendAutomaticGridUpdates == true) refreshPending = true;
            //dataRefreshPublished already emitted the collection Reset (or proved the
            //published identities unchanged). A second full Items.Refresh here only repeats
            //WPF layout/virtualization after every drive scan; bound status values use INPC.
        }

        async Task Log(string text)
        {
            var tid = Thread.CurrentThread.ManagedThreadId; //Save logging thread id
            await StorageMaintenance.AppendLogAsync("log.txt", $"{DateTime.Now} {tid} {text}{Environment.NewLine}");
        }

        volatile bool ntfsWalked; //An NTFS drive had to fall back to the walk => hint how to get MFT indexing

        /// <summary>
        /// Get all files of the drive: NTFS via the raw $MFT (direct when elevated -> broker -> service),
        /// anything else - or NTFS with no MFT source available - via the directory walk
        /// </summary>
        /// <param name="drive"></param>
        /// <returns></returns>
        readonly record struct DriveEntryResult(IEnumerable<INode> Entries, MftOrigin Origin);

        /// <param name="background">A rescan nobody waits for - a walk uses fewer threads</param>
        DriveEntryResult DriveEntries(DriveInfo drive, CancellationToken cancellationToken, bool background = false)
        {
            var origin = MftOrigin.Walk;
            cancellationToken.ThrowIfCancellationRequested();
            //The caller already performed a bounded readiness/reconnect probe. In particular,
            //a persistent SMB mapping can have an accessible root while DriveInfo.IsReady
            //still reports its old disconnected state; testing it again would discard the walk.
            if (drive == null) return new DriveEntryResult(Enumerable.Empty<INode>(), origin);

            if (CanUseMftSource(drive.DriveType, drive.DriveFormat))
            {
                var nodes = MftSource.TryGetNodes(drive, out origin, cancellationToken);
                if (nodes != null) return new DriveEntryResult(nodes, origin);
                ntfsWalked = true;
            }

            //Linux with the file system service and the every-file view: the service walks
            //with its rights, so the user also finds what only an administrator can open
            if (OperatingSystem.IsLinux()
                && LinuxService.LinuxServiceClient.TryWalk(drive.RootDirectory.FullName, cancellationToken) is { } served)
                return new DriveEntryResult(served, MftOrigin.Service);

            origin = MftOrigin.Walk;
            return new DriveEntryResult(DirectoryWalker.Walk(drive, cancellationToken, background), origin);
        }

        internal static bool CanUseMftSource(DriveType driveType, string format)
            => OperatingSystem.IsWindows() && driveType != DriveType.Network
            && string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// "(C: service, D: folder walk)" tooltip text for the load status, with a hint
        /// when an NTFS drive had to be walked
        /// </summary>
        string OriginsInfo(NonBlocking.ConcurrentDictionary<string, MftOrigin> origins)
        {
            var keys = origins.Keys.Union(unavailableDrives.Keys, PathText.Comparer)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            if (keys.Length == 0) return "";
            var parts = string.Join(", ", keys.Select(key =>
            {
                if (unavailableDrives.TryGetValue(key, out var unavailable))
                    return $"{key} {unavailable}";
                var origin = origins.TryGetValue(key, out var loadedOrigin)
                    ? loadedOrigin : MftOrigin.Walk;
                var originText = origin switch
                {
                    MftOrigin.Service => search.L.Text("OriginService"),
                    MftOrigin.Direct => search.L.Text("OriginDirect"),
                    MftOrigin.Broker => search.L.Text("OriginHelper"),
                    _ => search.L.Text("OriginWalk")
                };
                return $"{key} {originText}";
            }));
            var hint = ntfsWalked
                ? " - " + search.L.Text("OriginHint")
                : "";
            return $" ({parts}){hint}";
        }

        /// <summary>
        /// Add the content of the archive into the search
        /// </summary>
        /// <param name="path"></param>
        public static bool AddArchive(INode n)
        {
            try
            {
                //Check if the zip is allready added
                if (zipNodes.FirstOrDefault(z => z.ZIP == n) != null)
                    return true; //Allready added

                //Get archive that the node represents or throw
                using var a = n.ToArchive();
                if (a == null) return false;

                //Add all entries from the archive to node tree
                // A crafted archive may contain rooted or parent-traversing names. Do not
                // let those entries escape the archive's virtual subtree (or abort adding
                // every otherwise valid entry in the archive).
                var src = a.Entries.AsParallel().Where(e => ZipExtensions.IsSafeArchivePath(e.Key));
                // Trim the trailing separator that directory entries carry ("Logs/PHP/") so an
                // explicit directory entry is recognised as the same folder later synthesized
                // from its children - otherwise both are indexed and one shows as a blank row.
                var keys = src.Select(e => e.Key.AsMemory().TrimEnd("/\\")).Where(x => !x.IsEmpty);
                src.Select(e => ZipNode.Create(n, e))
                    //Add remaining dirs not included in archive
                    .Concat(keys.Select(k => k.ParentFolder()).Where(x => !x.IsEmpty).Distinct()
                    .Except(keys, MemoryCharComparer.IgnoreCase)
                    .Select(d => (ZipNode)new ZipDirectoryNode(n, d.ToString()))
                    ).ForEach(n =>
                    {
                        files.AddOrUpdate(n.FullName, x => n, (x, y) => n);
                        zipNodes.Add(files[n.FullName] as ZipNode);
                    });
                BumpFilesVersion();

                // Aggregate entry sizes and recursive counts into ancestor archive folders.
                // Stop at the archive root: the .zip remains one real file in its filesystem
                // folder, while virtual archive members are counted only inside the archive.
                var root = n.FullName;
                foreach (var zn in zipNodes.Where(z => ReferenceEquals(z.ZIP, n)))
                    for (var dir = Path.GetDirectoryName(zn.FullName);
                         dir != null && dir.Length > root.Length;
                         dir = Path.GetDirectoryName(dir))
                        if (files.TryGetValue(dir, out var d) && d is ZipNode dzn && dzn.IsDirectory)
                        {
                            if (!zn.IsDirectory) dzn.AddSize(zn.Size);
                            dzn.AddCountDelta(1);
                        }
                return true;
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>
        /// Get the filter for given folders adding archives content as a folder
        /// </summary>
        /// <param name="nodes"></param>
        /// <returns></returns>
        public NodeFilter FilterFolders(params INode[] nodes) => new NodeFilter(string.Join(" ",
            nodes.Where(n => n.IsDirectory || AddArchive(n))
            .Select(n => $"\"{n.FullName}\"")));

        /// <summary>
        /// Get parent node TODO: Create if not exist?
        /// </summary>
        /// <param name="n"></param>
        /// <returns></returns>
        public INode GetParent(INode n) => n.PathParent ?? FindByPath(Path.GetDirectoryName(n.FullName));

        /// <summary>
        /// Node indexed under the path, tolerating the trailing-backslash-less root form ("C:")
        /// and a folder named with its trailing separator: the clipboard and drops hand a
        /// folder over as "/huge/DEV/", indexed as "/huge/DEV". Missing it there left a
        /// 76 GB copy estimated at 1 B - the progress showed "1 B of 1 B" from the start.
        /// </summary>
        internal static INode FindByPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (files.TryGetValue(path, out var n)) return n;
            var last = path[^1];
            if (last != PathText.Sep && last != Path.AltDirectorySeparatorChar)
                return files.TryGetValue(path + PathText.Sep, out n) ? n : null;
            var trimmed = PathText.TrimEndSeparators(path);
            return trimmed.Length != path.Length && files.TryGetValue(trimmed, out n) ? n : null;
        }

        /// <summary>
        /// Unzip all zip nodes - each in separate directory
        /// </summary>
        /// <param name="nodes"></param>
        /// <returns></returns>
        public async IAsyncEnumerable<INode> UnZip(bool call7zip, params INode[] nodes)
        {
            // Start all unzips on the thread pool (Unzip runs synchronously inside WaitForFileCreationIf)
            var tasks = nodes.Select(z => Task.Run(async () =>
             {
                 var dir = (z.FullName + "_").NewOutDir();
                 var created = await WaitForFileCreationIf(dir, () => z.Unzip(dir, call7zip));
                 //The output folder alone is indexed by now - the extracted files are left to
                 //the change source, and Linux has none
                 Extensions.EchoContent(dir);
                 return created;
             })).ToArray();
            foreach (var t in tasks)
            {
                INode item = null;
                try { item = await t; } catch (OperationCanceledException) { } //Failed unzip => no node
                if (item != null) yield return item;
            }
        }

        /// <summary>
        /// Zip all nodes into ziped file named after first node
        /// </summary>
        /// <param name="seven"></param>
        /// <param name="nodes"></param>
        /// <returns></returns>
        public async Task<INode> Zip(bool call7zip, bool seven = false, params INode[] nodes)
        {
            if (nodes.FirstOrDefault() == null) return null;
            var zip = (nodes[0].FullName + (seven || call7zip ? ".7z" : ".zip")).NewOutFile();
            var paths = nodes.Select(n => n.FullName).ToArray();
            Exception failure = null;
            try
            {
                // Register the watcher before writing, but perform archive creation
                // on a worker thread so large directory trees do not freeze the UI.
                return await Task.Run(() => WaitForFileCreationIf(zip, () =>
                {
                    try
                    {
                        ZipExtensions.Zip(zip, call7zip, paths);
                        return File.Exists(zip);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                        $"Zip failed: {ex}".Debug();
                        return false;
                    }
                }));
            }
            catch (OperationCanceledException) when (failure != null)
            {
                throw new InvalidOperationException(failure.Message, failure);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        public IEnumerable<INode> ToTextNodes(params INode[] nodes) => TextNodes(false, nodes);

        /// <summary>
        /// Text nodes for a diff tool, which takes exactly one file per side: every node
        /// stays one node, a workbook becomes a single file of all its sheets.
        /// </summary>
        public IEnumerable<INode> ToComparisonNodes(params INode[] nodes) => TextNodes(true, nodes);

        internal static IEnumerable<INode> TextNodes(bool onePerNode, INode[] nodes)
        {
            foreach (var n in nodes)
            {
                switch (Path.GetExtension(n.Name).ToLower())
                {
                    case ".xlsx":
                        {
                            string dir = App.CreateTempFolder();
                            if (onePerNode)
                            {
                                //Named after the workbook - the diff tool shows it as the side's title
                                var path = Path.Combine(dir, n.Name + ".txt");
                                File.WriteAllText(path, string.Join("\r\n", n.GetExcelSheets()
                                    .Select((txt, i) => $"=== Sheet {i + 1} ===\r\n{txt}")), Encoding.UTF8);
                                yield return new FileNode(path);
                            }
                            else foreach (var txt in n.GetExcelSheets())
                            {
                                var path = Path.Combine(dir, Path.GetRandomFileName());
                                File.WriteAllText(path, txt, Encoding.UTF8);
                                yield return new FileNode(path);
                            }
                        }
                        continue;
                }
                yield return n;
            }
        }

        private ReadOnlyMemory<byte> ConvertSearchTextToBytes(string searchText, string encoding)
        {
            return encoding switch
            {
                "UTF-8" => Encoding.UTF8.GetBytes(searchText).AsMemory(),
                "UTF-16" => Encoding.Unicode.GetBytes(searchText).AsMemory(),
                "HEX" => ConvertHexStringToBytes(searchText),
                _ => Encoding.UTF8.GetBytes(searchText).AsMemory() // Default to UTF-8
            };
        }

        private ReadOnlyMemory<byte> ConvertHexStringToBytes(string hexText)
        {
            try
            {
                // Parse hex string (space-separated bytes)
                string[] hexBytes = hexText.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (hexBytes.Length == 0)
                    throw new ArgumentException("No hex bytes found");

                byte[] bytes = hexBytes.Select(hex => Convert.ToByte(hex, 16)).ToArray();
                return bytes.AsMemory();
            }
            catch (Exception ex)
            {
                throw new ArgumentException(search.L.Text("InvalidHex"), ex);
            }
        }
    }

    /// <summary>
    /// ObservableCollection with cheap bulk Add raising a single Reset notification
    /// </summary>
    class RangeObservableCollection<T> : ObservableCollection<T>
    {
        public void AddRange(IEnumerable<T> items)
        {
            foreach (var x in items) Items.Add(x);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        public void ReplaceRange(IEnumerable<T> replacements)
        {
            Items.Clear();
            foreach (var x in replacements) Items.Add(x);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    /// <summary>
    /// A content search: the text, whether ASCII case was ignored, and the encoding (UTF-8, UTF-16 or HEX)
    /// </summary>
    record FindQuery(string Text, bool CaseInsensitive, string Encoding);
}
