using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using search.Core;

namespace search.Models
{
    /// <summary>
    /// Parses a raw $MFT byte stream (delivered by MftSource) into INodes in a single
    /// pass over bounded chunks - the whole $MFT is never held in memory.
    /// All parsing lives here in the app - the service and broker only ship bytes.
    ///
    /// Extensions can hold the unnamed $DATA size and extra names. Every
    /// extension names its base record in its header, so we can resolve both
    /// after the final chunk without random access or $ATTRIBUTE_LIST parsing.
    /// </summary>
    static class MftDriveReader
    {
        readonly record struct FileLink(ulong Parent, string Name);
        const uint RootEntryNumber = 5;
        const uint ExtendEntryNumber = 11;
        const byte NameRankMask = 0x3f;
        const byte NoNameRank = NameRankMask;
        const byte NeedsSize = 0x40;
        const byte OwnSingleLink = 0x80;

        const uint AttributeStandardInformation = 0x10;
        const uint AttributeFileName = 0x30;
        const uint AttributeData = 0x80;
        const uint AttributeTerminator = 0xffffffff;
        const ulong FileReferenceMask = 0xffffffffffff;
        const ulong MaxFileTime = 2650467743999999999; // DateTime.MaxValue.ToFileTimeUtc()

        // A Win32 root listing omits the NTFS metadata files ($MFT through
        // $Extend). Their absence cannot establish deletion of them or their
        // descendants. Ordinary names starting with '$' still reconcile normally.
        internal static bool IsVolumeMetadata(INode node)
        {
            while (node.PathParent is MftDirectoryNode parent)
            {
                if (parent.EntryNumber == RootEntryNumber)
                    return (node.Frn & FileReferenceMask) <= ExtendEntryNumber && node.NameSpan is ['$', ..];
                node = parent;
            }
            return false;
        }

        public static IEnumerable<INode> GetNodes(Stream mft, int bytesPerRecord, long length,
            string driveRoot, int chunkBytes = MftChunkReader.DefaultChunkBytes,
            CancellationToken cancellationToken = default, bool drainOnCancellation = true)
        {
            if (mft == null)
                return Enumerable.Empty<INode>();

            var phase = Stopwatch.StartNew();
            var rootName = driveRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var recordCount = checked((int)(length / bytesPerRecord));
            var records = new Records(recordCount);
            var nameRanks = new byte[recordCount];
            var baseHardLinks = new NonBlocking.ConcurrentDictionary<uint, FileLink[]>();
            // Key by the entire FRN. Two generations of one base record can
            // appear in a live stream and must never merge their link lists.
            var extensionSizes = new NonBlocking.ConcurrentDictionary<ulong, ulong>();
            var extensionLinks = new NonBlocking.ConcurrentDictionary<ulong, List<FileLink>>();
            var extensionNames = new NonBlocking.ConcurrentDictionary<ulong, (int Rank, string Name, ulong Parent)>();
            var parallelOptions = new ParallelOptions { CancellationToken = cancellationToken };

            MftNamePoolStats nameStats;
            using (var namePool = new MftNamePool(recordCount))
            {
                MftChunkReader.Read(mft, bytesPerRecord, length, (buffer, first, count) =>
                {
                    Parallel.ForEach(Partitioner.Create(0, count), parallelOptions, range =>
                    {
                        for (var i = range.Item1; i < range.Item2; i++)
                        {
                            var record = buffer.AsSpan(i * bytesPerRecord, bytesPerRecord);
                            if (!MftFixup.Apply(record))
                                continue;

                            var baseReference = U64(record[32..]);
                            if ((baseReference & FileReferenceMask) != 0)
                            {
                                // Only in-use extensions - a freed one may point at a base index
                                // that has since been reused by a different file
                                if ((U16(record[22..]) & 0x1) != 0 && (baseReference & FileReferenceMask) < (ulong)recordCount)
                                    ScanExtension(record, baseReference, extensionSizes, extensionLinks,
                                        extensionNames, namePool);
                                continue;
                            }

                            var index = first + i;
                            if (!ParseRecord(record, index, rootName, records, namePool,
                                out var nameRank, out var linkParents,
                                out var hasOwnSingleLink)) continue;
                            nameRanks[index] = (byte)(nameRank | (hasOwnSingleLink ? OwnSingleLink : 0));
                            if (linkParents != null) baseHardLinks[(uint)index] = linkParents;
                        }
                    });
                }, chunkBytes, cancellationToken, drainOnCancellation);
                nameStats = namePool.Stats;
            }
            var readParseMs = phase.ElapsedMilliseconds;
            phase.Restart();
            cancellationToken.ThrowIfCancellationRequested();

            if (recordCount == 0)
                return Enumerable.Empty<INode>();

            // Extension data may precede its base in the stream. Only merge
            // values which still refer to the same generation of that record.
            foreach (var (reference, size) in extensionSizes)
            {
                int index = (int)(reference & FileReferenceMask);
                if ((nameRanks[index] & NeedsSize) != 0 && records.Matches(index, (ushort)(reference >> 48)))
                    records.Raw(index).Size = size;
            }

            var displacedOwnLinks = new Dictionary<uint, FileLink>();
            foreach (var (reference, n) in extensionNames)
            {
                int index = (int)(reference & FileReferenceMask);
                if (index == RootEntryNumber || !records.Matches(index, (ushort)(reference >> 48))
                    || n.Rank >= (nameRanks[index] & NameRankMask)) continue;
                if ((nameRanks[index] & OwnSingleLink) != 0)
                    displacedOwnLinks.TryAdd((uint)index, new FileLink(records.Raw(index).PendingParent, records.Name(index)));
                records.SetName(index, n.Name);
                records.Raw(index).PendingParent = n.Parent;
                nameRanks[index] = (byte)((nameRanks[index] & OwnSingleLink) | n.Rank);
            }

            // Only directories can participate in a cycle. Resolve and prune
            // those first, then validate each leaf against the surviving tree.
            var directories = records.Directories;
            for (int i = 0; i < directories.Length; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (directories[i] is not { } dir) continue;
                if (dir.Name == null) directories[i] = null;
                else if (i != RootEntryNumber) dir.Parent = records.Parent(records.Raw(i).PendingParent);
            }
            DropOrphans(directories, cancellationToken);

            foreach (var (reference, contribution) in extensionLinks)
            {
                uint baseIndex = (uint)(reference & FileReferenceMask);
                int index = (int)baseIndex;
                if (directories[index] != null || !records.Matches(index, (ushort)(reference >> 48))) continue;
                var links = new List<FileLink>(1 + contribution.Count);
                if (baseHardLinks.TryGetValue(baseIndex, out var ownLinks)) links.AddRange(ownLinks);
                else if ((nameRanks[index] & OwnSingleLink) != 0)
                    links.Add(displacedOwnLinks.TryGetValue(baseIndex, out var displaced)
                        ? displaced : new FileLink(records.Raw(index).PendingParent, records.Name(index)));
                links.AddRange(contribution);
                baseHardLinks[baseIndex] = links.ToArray();
            }

            // A live alternative can rescue a file whose first parent was
            // removed or reused during the scan. Count each distinct name once.
            var hardLinks = new Dictionary<uint, FileLink[]>();
            foreach (var (entry, links) in baseHardLinks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int index = (int)entry;
                var live = links.Where(link => records.Parent(link.Parent) != null).Distinct().ToArray();
                if (live.Length == 0) continue;
                if (records.Parent(records.Raw(index).PendingParent) == null)
                {
                    records.SetName(index, live[0].Name);
                    records.Raw(index).PendingParent = live[0].Parent;
                }
                if (live.Length > 1) hardLinks.Add(entry, live);
            }

            var linkMs = phase.ElapsedMilliseconds;
            phase.Restart();
            records.AccumulateFiles(hardLinks, cancellationToken);
            FinalizeDirectories(directories, cancellationToken);
            var aggregateHashMs = phase.ElapsedMilliseconds;
            phase.Restart();
            var slots = records.Compact(parallelOptions);

            // USN resolves the canonical entry. Search also sees other names,
            // in deterministic order after the base records.
            var aliases = new List<FileNode>();
            var extra = new PackedRows.Builder();
            foreach (var (entry, links) in hardLinks.OrderBy(pair => pair.Key))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var node = records.PageAt((int)entry).Get(slots[entry] - 1);
                foreach (var link in links)
                {
                    var parent = records.Parent(link.Parent);
                    if (parent == node.PathParent && link.Name == node.Name) continue;
                    var alias = new FrnFileNode(link.Name, NodeMetadataSnapshot.From(node), node.Frn);
                    alias.LinkLeafTo(parent);
                    aliases.Add(alias);
                    extra.AddAlias(alias);
                }
            }
            extra.Seal();
            var dense = new PackedRows(records.Pages.Where(page => page != null).Concat(extra.Pages));
            var hardLinkSets = hardLinks.OrderBy(pair => pair.Key)
                .Select(pair => (Entry: pair.Key, Parents: pair.Value.Select(link => link.Parent).ToArray())).ToList();
            var hardLinkedEntries = new uint[hardLinkSets.Count];
            var hardLinkOffsets = new int[hardLinkSets.Count + 1];
            var hardLinkParents = new ulong[hardLinkSets.Sum(x => x.Parents.Length)];
            var hardLinkAt = 0;
            for (var i = 0; i < hardLinkSets.Count; i++)
            {
                hardLinkedEntries[i] = hardLinkSets[i].Entry;
                hardLinkOffsets[i] = hardLinkAt;
                hardLinkSets[i].Parents.CopyTo(hardLinkParents, hardLinkAt);
                hardLinkAt += hardLinkSets[i].Parents.Length;
            }
            hardLinkOffsets[hardLinkSets.Count] = hardLinkAt;
            return new MftNodeCollection(records.Pages, slots, dense, hardLinkedEntries,
                hardLinkOffsets, hardLinkParents, aliases,
                new MftLoadTiming(readParseMs, linkMs, aggregateHashMs, phase.ElapsedMilliseconds,
                    nameStats.NamesSeen, nameStats.UniqueNames, nameStats.SavedBytes));
        }

        static bool ParseRecord(ReadOnlySpan<byte> record, int index, string rootName,
            Records records, MftNamePool namePool,
            out byte nameRank, out FileLink[] hardLinks,
            out bool hasOwnSingleLink)
        {
            nameRank = NoNameRank;
            hardLinks = null;
            hasOwnSingleLink = false;
            var headerFlags = U16(record[22..]);
            if ((headerFlags & 0x1) == 0)
                return false;

            var isDirectory = (headerFlags & 0x2) != 0;
            var sequenceNumber = U16(record[16..]);

            // Names are decoded from the record only once their role is known: the chosen
            // name once per record, link names only for multi-link files. Most records
            // also carry a DOS 8.3 name that is never selected and never a link - it used
            // to be allocated, hashed and pooled for nothing on every scan.
            var bestNameRank = (int)NoNameRank;
            int bestNameOffset = -1, bestNameBytes = 0;
            ulong bestParentReference = 0, fileNameSize = 0;
            uint fileNameFlags = 0;
            // Every non-DOS $FILE_NAME is one directory entry (hard link). Folder sizes
            // must count the file once per link - that is what a directory walk and
            // Explorer's folder properties do. Allocated only for multi-link files.
            var linkCount = 0;
            ulong firstLinkParent = 0;
            int firstLinkOffset = 0, firstLinkBytes = 0;
            List<FileLink> linkParents = null;
            ulong fnModified = 0;
            var hasStandardInfo = false;
            ulong siModified = 0;
            uint? siFlags = null;
            var hasDataSize = false;
            ulong dataSize = 0;

            var offset = (int)U16(record[20..]);
            while (offset + 24 <= record.Length)
            {
                var type = U32(record[offset..]);
                if (type == AttributeTerminator)
                    break;

                var length = (int)U32(record[(offset + 4)..]);
                if (length < 24 || offset + length > record.Length)
                    break;

                var nonResident = record[offset + 8] != 0;
                var attributeNameLength = record[offset + 9];

                if (!nonResident)
                {
                    var valueLength = (int)U32(record[(offset + 16)..]);
                    var valueOffset = (int)U16(record[(offset + 20)..]);
                    if (valueOffset >= 0 && valueLength >= 0 && valueOffset + valueLength <= length)
                    {
                        var value = record.Slice(offset + valueOffset, valueLength);
                        switch (type)
                        {
                            case AttributeStandardInformation when valueLength >= 32:
                                siModified = U64(value[8..]);
                                hasStandardInfo = true;
                                if (valueLength >= 36) siFlags = U32(value[32..]);
                                break;

                            case AttributeFileName when valueLength >= 66:
                                var nameBytes = value[64] * 2;
                                var rank = value[65] switch { 1 => 0, 3 => 1, 0 => 2, _ => 3 }; // Win32, Win32+DOS, POSIX, DOS
                                if (66 + nameBytes > valueLength) break;
                                var nameOffset = offset + valueOffset + 66; // Within the record
                                if (!isDirectory && value[65] != 2) // A DOS name shadows its Win32 pair - not a separate link
                                {
                                    if (linkCount++ == 0)
                                    {
                                        firstLinkParent = U64(value);
                                        firstLinkOffset = nameOffset;
                                        firstLinkBytes = nameBytes;
                                    }
                                    else
                                    {
                                        linkParents ??= new List<FileLink>(4)
                                        {
                                            new FileLink(firstLinkParent,
                                                DecodeName(record, firstLinkOffset, firstLinkBytes, namePool))
                                        };
                                        linkParents.Add(new FileLink(U64(value),
                                            DecodeName(record, nameOffset, nameBytes, namePool)));
                                    }
                                }
                                if (rank < bestNameRank)
                                {
                                    bestNameRank = rank;
                                    bestNameOffset = nameOffset;
                                    bestNameBytes = nameBytes;
                                    bestParentReference = U64(value);
                                    fnModified = U64(value[16..]);
                                    fileNameSize = U64(value[48..]);
                                    fileNameFlags = U32(value[56..]);
                                }
                                break;

                            case AttributeData when attributeNameLength == 0 && !hasDataSize:
                                dataSize = (ulong)valueLength;
                                hasDataSize = true;
                                break;
                        }
                    }
                }
                else if (type == AttributeData && attributeNameLength == 0 && !hasDataSize && length >= 64 && U64(record[(offset + 16)..]) == 0)
                {
                    dataSize = U64(record[(offset + 48)..]);
                    hasDataSize = true;
                }

                offset += length;
            }

            // No usable $FILE_NAME in the base record - keep the node anyway: the name may
            // live in an extension record and is merged in after the last chunk. A node
            // still nameless then is dropped before the parent pass.
            string name = null;
            if (bestNameOffset >= 0)
            {
                var chars = MemoryMarshal.Cast<byte, char>(record.Slice(bestNameOffset, bestNameBytes));
                name = index == RootEntryNumber ? new string(chars) : namePool.Canonicalize(chars);
            }
            if (!isDirectory && !hasDataSize)
                dataSize = fileNameSize;

            // Mask to standard FILE_ATTRIBUTE_* bits - $FILE_NAME flags carry 0x10000000 for directories,
            // which must not leak into FileAttributes (the header flag below is authoritative)
            //The $FILE_NAME copy can lag attribute-only changes until a name is updated.
            //Use the same authoritative standard information as the displayed timestamp.
            var attributes = (FileAttributes)((siFlags ?? fileNameFlags) & 0x00FFFFFF)
                & ~FileAttributes.Directory;
            if (isDirectory)
                attributes |= FileAttributes.Directory;

            nameRank = (byte)bestNameRank;
            hardLinks = linkParents?.ToArray();
            hasOwnSingleLink = linkCount == 1;
            var frn = ((ulong)sequenceNumber << 48) | (uint)index;
            var selectedName = index == RootEntryNumber ? rootName : name;
            var modified = Time(hasStandardInfo ? siModified : fnModified);
            var page = records.ForWrite(index);
            ref var entry = ref page.Entries[index % PackedRows.Capacity];
            if (isDirectory)
            {
                records.Directories[index] = new MftDirectoryNode(frn, selectedName, attributes, modified);
            }
            else
            {
                int slot = index % PackedRows.Capacity;
                page.MftNames[slot] = selectedName;
                entry = new PackedRows.Entry
                {
                    Start = (sequenceNumber << 16) | (slot + 1),
                    Attributes = attributes, Size = dataSize, Modified = modified
                };
                if (!hasDataSize) nameRank |= NeedsSize;
            }
            entry.PendingParent = bestParentReference;
            return true;
        }

        static string DecodeName(ReadOnlySpan<byte> record, int offset, int bytes, MftNamePool namePool)
            => namePool.Canonicalize(MemoryMarshal.Cast<byte, char>(record.Slice(offset, bytes)));

        /// <summary>
        /// Collect what an extension record contributes to its base: the unnamed $DATA
        /// size (resident, or the non-resident instance starting at VCN 0), the parents
        /// of any non-DOS $FILE_NAME (hard-link names overflowed from the base), and the
        /// best-ranked name itself - the base may have kept only its DOS 8.3 name
        /// </summary>
        static void ScanExtension(ReadOnlySpan<byte> record, ulong baseReference,
            NonBlocking.ConcurrentDictionary<ulong, ulong> sizes,
            NonBlocking.ConcurrentDictionary<ulong, List<FileLink>> links,
            NonBlocking.ConcurrentDictionary<ulong, (int Rank, string Name, ulong Parent)> names,
            MftNamePool namePool)
        {
            List<FileLink> parents = null;
            int bestNameOffset = -1, bestNameBytes = 0;
            var bestRank = int.MaxValue;
            ulong bestParent = 0;
            var offset = (int)U16(record[20..]);
            while (offset + 24 <= record.Length)
            {
                var type = U32(record[offset..]);
                if (type == AttributeTerminator)
                    break;

                var length = (int)U32(record[(offset + 4)..]);
                if (length < 24 || offset + length > record.Length)
                    break;

                if (type == AttributeData && record[offset + 9] == 0)
                {
                    if (record[offset + 8] == 0)
                        sizes[baseReference] = U32(record[(offset + 16)..]);
                    else if (length >= 64 && U64(record[(offset + 16)..]) == 0)
                        sizes[baseReference] = U64(record[(offset + 48)..]);
                }
                else if (type == AttributeFileName && record[offset + 8] == 0)
                {
                    var valueLength = (int)U32(record[(offset + 16)..]);
                    var valueOffset = (int)U16(record[(offset + 20)..]);
                    if (valueLength >= 66 && valueOffset + valueLength <= length)
                    {
                        var value = record.Slice(offset + valueOffset, valueLength);
                        var nameBytes = value[64] * 2;
                        if (66 + nameBytes > valueLength) { offset += length; continue; }
                        var nameOffset = offset + valueOffset + 66;
                        if (value[65] != 2) // A DOS name shadows its Win32 pair - not a separate link
                            (parents ??= new List<FileLink>(2)).Add(new FileLink(U64(value),
                                DecodeName(record, nameOffset, nameBytes, namePool)));
                        var rank = value[65] switch { 1 => 0, 3 => 1, 0 => 2, _ => 3 }; // Win32, Win32+DOS, POSIX, DOS
                        if (rank < bestRank)
                        {
                            bestRank = rank;
                            bestNameOffset = nameOffset;
                            bestNameBytes = nameBytes;
                            bestParent = U64(value);
                        }
                    }
                }

                offset += length;
            }

            if (parents != null)
                links.AddOrUpdate(baseReference, parents,
                    (_, old) =>
                    {
                        var merged = new List<FileLink>(old.Count + parents.Count);
                        merged.AddRange(old);
                        merged.AddRange(parents);
                        return merged;
                    });

            if (bestNameOffset >= 0)
            {
                var bestName = DecodeName(record, bestNameOffset, bestNameBytes, namePool);
                names.AddOrUpdate(baseReference, (bestRank, bestName, bestParent),
                    (_, old) => old.Rank <= bestRank ? old : (bestRank, bestName, bestParent));
            }
        }

        /// <summary>
        /// A file reference is current only when its embedded sequence number matches the
        /// record's - a mismatch means the record was freed and reused while the $MFT
        /// streamed by. Zero acts as a wildcard (references written without a sequence).
        /// </summary>
        static bool SequencesMatch(ushort reference, ushort record)
            => reference == 0 || record == 0 || reference == record;

        /// <summary>
        /// Remove nodes whose parent chain does not reach the drive root. Their parent was
        /// deleted or its record reused while the $MFT streamed by (NTFS only deletes empty
        /// directories, so such a file is normally deleted too), or the records are corrupt
        /// or cyclic. Either way the real path is unknowable - a made-up one would collide
        /// with the drive root and break every file operation. Anything that still exists
        /// is re-delivered by the change watcher or the next rescan.
        /// </summary>
        static void DropOrphans(MftDirectoryNode[] nodes, CancellationToken cancellationToken)
        {
            if (nodes.Length <= RootEntryNumber || nodes[RootEntryNumber] == null)
            {
                //Without the root no canonical path can be constructed. Returning nodes
                //under invented paths is more dangerous than retrying on the next scan.
                Array.Clear(nodes);
                return;
            }

            const byte Keep = 1, Drop = 2, Visiting = 3;
            var state = new byte[nodes.Length];
            var chain = new List<MftDirectoryNode>(64);
            var checkedNodes = 0;
            foreach (var start in nodes)
            {
                if ((checkedNodes++ & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (start == null) continue;
                var node = start;
                byte verdict = 0;
                while (verdict == 0)
                {
                    var seen = state[node.EntryNumber];
                    if (seen == Keep || seen == Drop) verdict = seen;
                    else if (seen == Visiting) verdict = Drop; // Parent cycle
                    else if (node.EntryNumber == RootEntryNumber) verdict = Keep;
                    else if (node.Parent == null) verdict = Drop;
                    else
                    {
                        state[node.EntryNumber] = Visiting;
                        chain.Add(node);
                        node = node.Parent;
                    }
                }
                if (state[node.EntryNumber] == 0) state[node.EntryNumber] = verdict; // The deciding node itself
                foreach (var visited in chain) state[visited.EntryNumber] = verdict;
                chain.Clear();
            }

            for (var i = 0; i < nodes.Length; i++)
                if (nodes[i] != null && state[i] == Drop) nodes[i] = null;
        }

        static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        static ulong U64(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt64LittleEndian(bytes);

        // Local time, not UTC: FileNode (watcher/walk) reports FileSystemInfo local times
        // and the grid binds the values directly - UTC here showed MFT rows shifted by the
        // whole UTC offset against the same file re-indexed by the watcher
        static DateTime Time(ulong fileTime)
            => fileTime == 0 || fileTime > MaxFileTime ? DateTime.MinValue : DateTime.FromFileTime((long)fileTime);

        // Parsed files live directly in their final pages. Before compaction
        // their position is the record's slot in the on-disk MFT. Directory
        // references and extension fixups are needed only until publication.
        sealed class Records
        {
            const int Capacity = PackedRows.Capacity;
            internal readonly PackedRows.Page[] Pages;
            internal readonly MftDirectoryNode[] Directories;

            internal Records(int count)
            {
                Pages = new PackedRows.Page[(int)(((long)count + Capacity - 1) / Capacity)];
                Directories = new MftDirectoryNode[count];
            }

            internal PackedRows.Page PageAt(int index) => Pages[index / Capacity];
            internal ref PackedRows.Entry Raw(int index) => ref PageAt(index).Entries[index % Capacity];

            internal PackedRows.Page ForWrite(int index)
            {
                // Chunk and worker boundaries need not align with page boundaries.
                // A free span skipped by MftChunkReader never allocates a page.
                int p = index / Capacity;
                if (Volatile.Read(ref Pages[p]) is { } page) return page;
                var created = new PackedRows.Page(p * Capacity);
                return Interlocked.CompareExchange(ref Pages[p], created, null) ?? created;
            }

            internal bool Matches(int index, ushort sequence)
            {
                if (Directories[index] is { } dir) return SequencesMatch(sequence, dir.SequenceNumber);
                var page = PageAt(index);
                if (page == null) return false;
                int id = page.Entries[index % Capacity].Start;
                return id != 0 && SequencesMatch(sequence, (ushort)((uint)id >> 16));
            }

            internal string Name(int index) => Directories[index]?.Name ?? PageAt(index).MftNames[index % Capacity];

            internal void SetName(int index, string name)
            {
                if (Directories[index] is { } dir) dir.SetName(name);
                else PageAt(index).MftNames[index % Capacity] = name;
            }

            internal MftDirectoryNode Parent(ulong reference)
            {
                ulong entry = reference & FileReferenceMask;
                if (entry >= (ulong)Directories.Length) return null;
                var dir = Directories[(int)entry];
                return dir != null && SequencesMatch((ushort)(reference >> 48), dir.SequenceNumber) ? dir : null;
            }

            internal void AccumulateFiles(Dictionary<uint, FileLink[]> hardLinks, CancellationToken token)
            {
                for (int p = 0; p < Pages.Length; p++)
                {
                    token.ThrowIfCancellationRequested();
                    var page = Pages[p];
                    if (page == null) continue;
                    int first = p * Capacity;
                    int length = Math.Min(Capacity, Directories.Length - first);
                    for (int i = 0; i < length; i++)
                    {
                        if (page.MftNames[i] == null) continue;
                        int index = first + i;
                        ref var file = ref page.Entries[i];
                        var parent = Parent(file.PendingParent);
                        if (parent == null)
                        {
                            page.MftNames[i] = null;
                            continue;
                        }
                        // The validated entry number already occupies file.Parent.
                        if (hardLinks.Count != 0 && hardLinks.TryGetValue((uint)index, out var links))
                        {
                            foreach (var link in links) Parent(link.Parent).Include(file.Size, 1);
                        }
                        else parent.Include(file.Size, 1);
                    }
                }
            }

            // The original record determines the page even after compaction.
            // A 16-bit slot + 1 suffices for O(1) FRN lookup. Zero means absent.
            internal ushort[] Compact(ParallelOptions options)
            {
                var slots = new ushort[Directories.Length];
                Parallel.For(0, Pages.Length, options, p =>
                {
                    var page = Pages[p];
                    if (page == null) return;
                    int first = p * Capacity;
                    int length = Math.Min(Capacity, Directories.Length - first);
                    for (int i = 0; i < length; i++)
                    {
                        if (Directories[first + i] is { } directory) page.AddNode(directory);
                        else if (page.MftNames[i] != null) page.CompactFile(i, Directories[page.Entries[i].Parent]);
                        else continue;
                        slots[first + i] = (ushort)page.Count;
                    }
                    if (page.Count == 0) Pages[p] = null;
                    else page.Seal();
                });
                return slots;
            }
        }

        // Every remaining chain reaches the root. Use the prefix length field
        // for depth until the top-down linking pass fills the real lengths.
        static void FinalizeDirectories(MftDirectoryNode[] nodes, CancellationToken token)
        {
            if (nodes.Length <= RootEntryNumber || nodes[RootEntryNumber] is not { } root) return;
            root.LinkedPrefixLength = 1;
            var chain = new List<MftDirectoryNode>(64);
            var levels = new List<List<MftDirectoryNode>> { new(), new() };
            for (int i = 0; i < nodes.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (nodes[i] is not { } directory) continue;
                var current = directory;
                while (current.LinkedPrefixLength == 0)
                {
                    chain.Add(current);
                    current = current.Parent;
                }
                int depth = current.LinkedPrefixLength;
                for (int j = chain.Count - 1; j >= 0; j--) chain[j].LinkedPrefixLength = ++depth;
                chain.Clear();
                while (levels.Count <= depth) levels.Add(new());
                levels[depth].Add(directory);
            }

            for (int depth = levels.Count - 1; depth > 1; depth--)
            {
                token.ThrowIfCancellationRequested();
                foreach (var dir in levels[depth]) dir.Parent.Include(dir.Size, dir.Count + 1L);
            }

            root.LinkedPrefixLength = root.PathLength;
            for (int depth = 2; depth < levels.Count; depth++)
            {
                token.ThrowIfCancellationRequested();
                foreach (var dir in levels[depth]) dir.LinkLeafTo(dir.Parent);
            }
        }

        sealed class MftDirectoryNode : DirectoryFileNode
        {
            public override ulong Frn { get; }
            public uint EntryNumber => (uint)Frn;
            public ushort SequenceNumber => (ushort)(Frn >> 48);
            public MftDirectoryNode Parent { get => (MftDirectoryNode)parent; set => parent = value; }

            internal MftDirectoryNode(ulong frn, string name, FileAttributes attributes, DateTime modified)
                : base((uint)frn == RootEntryNumber ? name + PathText.Sep : name,
                    new NodeMetadataSnapshot(attributes, 0, modified)) => Frn = frn;

            // MFT exposes "C:" as the name of the path-terminal "C:\".
            public override string Name => EntryNumber == RootEntryNumber ? path[..^1] : path;
            internal override ReadOnlySpan<char> NameSpan => EntryNumber == RootEntryNumber ? path.AsSpan(..^1) : path;
            internal void SetName(string name) => path = name;

            internal void Include(ulong bytes, long count)
            {
                AddSize(bytes);
                AddCountDelta(count);
            }
        }

        sealed class MftNodeCollection : IFrnNodeSource
        {
            readonly PackedRows.Page[] pages;
            readonly ushort[] slots;
            readonly PackedRows dense;
            readonly uint[] hardLinkedEntries;
            readonly int[] hardLinkOffsets;
            readonly ulong[] hardLinkParents;
            readonly Dictionary<ulong, INode[]> fileLinks;

            public MftNodeCollection(PackedRows.Page[] pages, ushort[] slots, PackedRows dense,
                uint[] hardLinkedEntries, int[] hardLinkOffsets, ulong[] hardLinkParents,
                List<FileNode> aliases, MftLoadTiming loadTiming)
            {
                this.pages = pages;
                this.slots = slots;
                this.dense = dense;
                this.hardLinkedEntries = hardLinkedEntries;
                this.hardLinkOffsets = hardLinkOffsets;
                this.hardLinkParents = hardLinkParents;
                fileLinks = aliases.Cast<INode>().GroupBy(node => node.Frn).ToDictionary(group => group.Key,
                    group => group.Prepend(BaseNode(group.Key & FileReferenceMask)).ToArray());
                LoadTiming = loadTiming;
            }

            public int Count => dense.Count;
            public IReadOnlyList<INode> DenseNodes => dense;
            public MftLoadTiming LoadTiming { get; }

            INode BaseNode(ulong entry)
            {
                if (entry >= (ulong)slots.Length) return null;
                int slot = slots[(int)entry];
                return slot == 0 ? null : pages[(int)entry / PackedRows.Capacity].Get(slot - 1);
            }

            public IReadOnlyList<INode> GetFileLinks(ulong frn)
                => fileLinks.TryGetValue(frn, out var links) ? links
                    : TryGetByFrn(frn, out var node) ? new[] { node } : Array.Empty<INode>();

            public bool TryGetByFrn(ulong frn, out INode node)
            {
                var found = BaseNode(frn & FileReferenceMask);
                if (found != null && found.Frn == frn)
                {
                    node = found;
                    return true;
                }
                node = null;
                return false;
            }

            public bool HasMultipleLinks(ulong frn)
            {
                var entry = frn & FileReferenceMask;
                var found = BaseNode(entry);
                return found != null
                    && found.Frn == frn
                    && Array.BinarySearch(hardLinkedEntries, (uint)entry) >= 0;
            }

            public bool TryGetLinkParents(ulong frn, out ReadOnlyMemory<ulong> parents)
            {
                parents = default;
                var entry = frn & FileReferenceMask;
                var found = BaseNode(entry);
                if (found == null || found.Frn != frn)
                    return false;
                var at = Array.BinarySearch(hardLinkedEntries, (uint)entry);
                if (at < 0) return false;
                parents = new ReadOnlyMemory<ulong>(hardLinkParents,
                    hardLinkOffsets[at], hardLinkOffsets[at + 1] - hardLinkOffsets[at]);
                return true;
            }

            public IEnumerator<INode> GetEnumerator() => ((IEnumerable<INode>)dense).GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => dense.GetEnumerator();
        }
    }
}
