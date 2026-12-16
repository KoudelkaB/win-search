# Packed file index experiment

This .NET 11 console project benchmarks the application's NTFS reader (`--mft` and `--mft-scattered`). It can also compare the original `FileNode` index with the Linux storage (`--pages`) or the earlier immutable prototype (default). It runs in its own process, creates data in memory and leaves the application and its service settings alone.

## Reproduce

Run from the repository root in Release mode. The two arguments set the number of directories and the number of timed query repetitions. Defaults are 200,000 and 7. Start with a small run if memory is tight. All modes except `--pages-live` build a temporary second index.

```sh
dotnet run -c Release --project tools/IndexPrototype -- --mft 4000 3
dotnet run -c Release --project tools/IndexPrototype -- --mft 200000 9
dotnet run -c Release --project tools/IndexPrototype -- --mft-scattered 200000 9
dotnet run -c Release --project tools/IndexPrototype -- --pages 4000 3
DOTNET_PROCESSOR_COUNT=8 dotnet run -c Release --project tools/IndexPrototype -- --pages-live 200000 80
dotnet run -c Release --project tools/IndexPrototype -- --pages 200000 7
DOTNET_PROCESSOR_COUNT=8 dotnet run -c Release --project tools/IndexPrototype -- --pages 200000 7
dotnet run -c Release --project tools/IndexPrototype -- 4000 3
dotnet run -c Release --project tools/IndexPrototype -- 200000 11
DOTNET_PROCESSOR_COUNT=8 dotnet run -c Release --project tools/IndexPrototype -- 200000 11
```

The last command changes the CPU count reported to .NET. It does not impose a CPU quota. Use the same computer, build, dataset size and background load when comparing runs.

## NTFS records

The MFT modes exercise the current build on any host. They generate 1 KiB FILE records as the reader requests them, using the test project's update sequence arrays and attribute builders. The input has 24 files per folder, including 16 repeated names and one executable. The two layouts put siblings next to each other (`--mft`) or distribute them across the table (`--mft-scattered`). The latter includes parents encountered after their children. No drive access or elevation is required.

Build time includes input generation, parsing, linking, aggregation, compaction and path indexing. The two build lines represent consecutive loads. The managed heap figures are deltas after full collection, first with one index and then with both. Peak RSS covers the process through the second build. The query lines report median times, managed heap with the executable list and current result alive, and an order-dependent FRN checksum. The executable list is sorted for verification outside its timed scan. Validation checks totals, filtering, order, and agreement between lookups by path and by full file reference.

On Windows, run these same commands to exercise Windows path semantics. For end-to-end testing also use a real NTFS scan, repeat F12 with a selection, and check renames, deletes and hard-link changes during the scan. The benchmark excludes volume I/O, service transport, live journal delivery and Avalonia rendering.

### MFT sample

Linux x64, .NET 11.0.0, cs-CZ, `DOTNET_PROCESSOR_COUNT=8`, 200,000 folders (5,000,001 entries), 9 timed repetitions. The baseline used the application assembly from `ed15231` with its original executable filter. Each implementation ran in a separate process. Both returned matching checksums for every operation in each layout. Build times are single measurements and include the synthetic stream. Timing varies with host load and file placement.

| Metric | Adjacent, original | Adjacent, pages | Scattered, original | Scattered, pages |
|---|---:|---:|---:|---:|
| One index, MiB | 512.3 | 377.2 | 512.3 | 400.9 |
| Two live indexes, MiB | 1024.6 | 742.8 | 1036.6 | 802.3 |
| Process peak through second build, MiB | 1219.4 | 935.1 | 1261.5 | 998.3 |
| Live managed heap with programs and newest rows, MiB | 514.6 | 442.5 | 514.6 | 478.3 |
| First build, ms | 2034 | 1655 | 2570 | 1957 |
| Second build, ms | 1659 | 1290 | 2509 | 1608 |
| Executable scan, ms | 14.0 | 11.8 | 14.3 | 13.8 |
| Newest first, ms | 29.9 | 19.4 | 32.0 | 19.2 |
| Folder, ms | 127.9 | 58.9 | 163.2 | 154.9 |
| Name filter and newest first, ms | 32.2 | 22.0 | 33.0 | 21.3 |

The program list holds 200,000 executable paths in this corpus. The grid query holds 104,096 rows including the reserve. Managed heap deltas include live query buffers and can vary as the runtime trims its pools.

## Linux pages

`--pages` feeds the same UTF-8 corpus directly into the application's `PackedRows.Builder`, `DriveNodeIndex` and `TryPackedWindow`. It links parents during the build since the synthetic input arrives in tree order. The Linux client can also resolve out-of-order batches. Disk enumeration, service framing, transport, watcher updates and rendering are outside this benchmark.

The two memory columns measure the extra live managed heap after full collection for one and two indexes, before any grid queries. The input is excluded. The process also needs space for temporary buffers, visible results and the runtime. Building the second index models the overlap of a reload. Each query reports median milliseconds and allocated MiB, alternating execution order. The current result stays alive during repeated refreshes. The filter timings include selecting the newest matching rows. The benchmark checks the whole published window against `FileNode` for order, paths, metadata, counts, hashes and lookup identity.

Each page holds up to 1,024 entries. Directory objects and their aggregates are shared. Files keep metadata and a slice of a name buffer in the page. A retained file view keeps that page and its parents alive. The grid sorts integer IDs and obtains stable objects for its result window. The application tests in `search.tests/PackedRowsTests.cs` cover mutations, cancellation, mixed drives and retaining a selection across replacement.

On Linux, pages with entirely ASCII file names use one byte per character. The regular `--pages` corpus includes non-ASCII names throughout, exercising the UTF-16 fallback. The `--pages-live` corpus keeps the same directory names and substitutes equal-length ASCII leaves. This measures the favorable case for storage. Actual savings depend on how often each page mixes the two.

`--pages-live` builds one index, then repeatedly replaces one live file and verifies that the newest-first window contains its latest identity at the top. It reports managed memory after collection relative to the input corpus, and allocations per refresh across all threads. The first window warms up the buffers. The timed loop runs without forced collections and excludes filesystem notifications and UI rendering. For comparisons use the same machine and CPU count. In the Linux application the RAM indicator shows process RSS, which also includes resident runtime, UI and shared library pages.

### Live refresh sample

Linux x64, .NET 11, 8 reported CPUs, 200,000 folders (5,000,001 entries), 80 updates each. Both versions ran the same harness in separate processes, twice each. This mode links file rows after sealing pages as in the Linux service client. Times exclude input generation, transport and disk I/O.

| Metric | d636532 | Compact ASCII pages and reusable sort buffers |
|---|---:|---:|
| Index, MiB | 418.8 | 320.1 |
| With first result window, MiB | 469.8 | 375.0 |
| With window after 80 updates, MiB | 469.8 | 375.0 |
| Allocations per update, MiB | 5.96 | 1.28–1.29 |
| Build, ms | 708–754 | 589–599 |
| Median refresh, ms | 16.0–16.4 | 15.1–15.8 |

### Linux pages sample

Linux x64, .NET 11.0.0, cs-CZ, 5,000,001 entries and 104,096 result rows including the reserve. The following runs used 200,000 folders and 9 rounds. Times depend on host load, which varied during testing. The build figures are single measurements. Compare the two columns within the same run.

| Metric | FileNode, 32 CPUs | Pages, 32 CPUs | FileNode, 8 reported CPUs | Pages, 8 reported CPUs |
|---|---:|---:|---:|---:|
| One index, MiB | 668.7 | 418.8 | 668.7 | 418.8 |
| Two live indexes, MiB | 1336.2 | 837.5 | 1336.2 | 837.5 |
| Build, ms | 2801.3 | 1171.9 | 2662.9 | 1389.1 |
| Newest first, ms | 47.5 | 33.0 | 82.7 | 66.4 |
| Folder, ms | 221.7 | 129.3 | 392.7 | 226.8 |
| Name filter and newest first, ms | 48.7 | 29.6 | 98.0 | 89.1 |
| Ancestor filter and newest first, ms | 110.6 | 35.1 | 201.9 | 88.5 |

In the 32 CPU run, the median managed allocations for folder order were 50.9 and 31.1 MiB. For date order they were 14.2 and 15.9 MiB. These allocations include temporary work buffers. They differ from retained heap and process peak memory.

The advantage shrinks when the entire index fits in the result window. With 100,001 entries and 11 rounds, date order took 30.4 vs 31.0 ms on 32 CPUs and 24.8 vs 28.0 ms on 8 reported CPUs. Name filtering with date order took 4.6 vs 5.6 ms and 8.7 vs 6.9 ms, respectively. Folder order improved in both runs.

## Original immutable prototype

- Each implementation reads the same parent-first UTF-8 data with 24 files per directory and eight child directories per internal directory. The large case contains 5,000,001 entries including the root. Names include mixed case, non-ASCII text and repeated leaves. Folder names and unique modification times deliberately differ from traversal order.
- Build includes decoding, linking, subtree totals, path hashes and a lookup table. The control uses `DriveNodeIndex.PrepareDrive`. The prototype stores integer parent IDs, offsets and path hashes in a contiguous array, names in a character buffer, and metadata in typed arrays. Both tables use the same load factor and probing scheme.
- `one` and `both` report extra live managed MiB after full collection, excluding input buffers. `both` holds two completed indexes simultaneously to model part of F12. Actual process peaks also include temporary buffers, the runtime, native allocations and the UI. Disk enumeration, service transport, resolving out-of-order batches and Avalonia rendering are outside this experiment.
- Query values are medians after warm-up, alternating the execution order. Allocations cover all managed threads. Lookup runs up to 10,000 hits and as many misses against the single-drive tables. The name and ancestor tests return all matching references or IDs. Only these two filter forms are implemented. The ancestor test reuses the result for neighboring siblings, so its speed depends on input order.
- Date and folder times include selecting 100,000 rows plus the 4,096 reserve, creating an `INode[]` and reading the first 100 names and folders. The control uses `SearchModel.SelectTop`. The prototype performs sampled selection on IDs with a bounded heap fallback. Folder order uses the application's component and name comparisons under `cs-CZ`. These timings compare implementations, including their algorithms.
- The separate conversion samples take preselected IDs. A view row reads metadata and names from the index. A detached row copies its name, metadata and ancestors to ordinary `FileNode` objects. A single view row keeps the entire old snapshot alive. The harness checks with a weak reference that keeping just an independent selection allows collection and that the path resolves in the replacement.

The harness exits with an error on inconsistent lookup, filter membership, row order, metadata, counts, path, parent or hash. It compares both projections with the control over the entire selected window. The original prototype's row setters intentionally reject mutations.

### Original prototype sample results

Linux x64, .NET 11.0.0, 5,000,001 entries, 11 repetitions per query. Each build time is a single measurement. Host load varied between runs. Compare implementations within a run.

| Metric | FileNode, 32 CPUs | Packed, 32 CPUs | FileNode, 8 reported CPUs | Packed, 8 reported CPUs |
|---|---:|---:|---:|---:|
| One index, MiB | 668.7 | 416.9 | 668.7 | 416.9 |
| Two live indexes, MiB | 1337.3 | 833.8 | 1337.3 | 833.8 |
| Initial build, ms | 2659.4 | 890.9 | 2153.6 | 795.7 |
| Second build, ms | 2133.5 | 723.9 | 1939.6 | 677.8 |
| Path lookups, ms | 22.5 | 14.1 | 16.5 | 12.4 |
| Name filter, ms | 28.1 | 15.2 | 22.8 | 14.7 |
| Ancestor filter, ms | 86.7 | 35.2 | 98.1 | 41.9 |
| Newest first with rows, ms | 91.2 | 48.6 | 59.0 | 45.6 |
| Folder with rows, ms | 298.2 | 193.8 | 240.6 | 134.0 |

The view added 4.2 MiB to the packed index. In the 32 CPU run, converting the newest results to detached objects took 142.3 ms and retained 25.4 MiB. Creating the view took 7.0 ms. After detaching a single remaining selection the retired index released 416.9 MiB. The ancestor filter allocated more temporary memory in the prototype, 12.7 MiB versus 7.9 MiB for the control.

A repeat on 32 CPUs measured 217.7 vs 135.9 ms for folder order, 31.4 vs 15.4 ms for name filtering, and 85.2 vs 39.3 ms for the ancestor query. Newest-first varied the most, at 65.8 vs 67.1 ms in that run. There is no consistent speedup for date ordering.

With just 100,001 entries and 11 repetitions, sorting the complete result directly took 162.0 vs 67.1 ms for folder order and 25.2 vs 25.1 ms for date order. The projection then covers the entire dataset and costs about 4 MiB in addition to the 8.8 MiB packed index. Memory savings are most useful when the index greatly exceeds the published window.
