# Roadmap

Work planned or left open after the reliability work on `reliability/disk-full-and-corruption` (full-disk and corruption handling, `VerifyIntegrity`, crash tests during merges). Items are roughly in priority order within each section.

## Decisions needed before 1.0

### Merges abandoned by a rollback

Tantivy's `IndexWriter::rollback` marks the old segment updater as killed but doesn't wait for merges it's running. Those merges keep reading the index files in the background after the rollback, and even after `IndexWriter.Dispose()` returns. This library rolls the writer back after any failed add, update or commit, so it happens more often now. `Rollback` and `Dispose` document it.

Consequences seen so far:

- Unmounting the volume under such a merge crashes the process with SIGBUS on macOS. `DiskFullTests` ran into this. Its `SmallVolume` helper now waits until the volume is free before detaching it.
- On Windows, the index directory can't be deleted until the merge finishes.

Option: replace Tantivy's rollback with "wait for merges, release the writer lock, take it again". Trade-offs:

- Another process could take the lock in that window.
- A failed commit would wait for a long merge to finish.

Decide whether to do this, or keep it documented. If it's kept documented, consider raising it upstream (see below).

## Production reliability

- **Real full-disk test on Windows.** `DiskFullTests` uses a disk image on macOS and a tmpfs on Linux, and is skipped on Windows. There, full-disk handling is covered only by the injected errors in the Rust tests (`committing.rs`). A VHD created with `diskpart` on the CI runner, which runs as admin, would close the gap.
- **Upstream Tantivy issue: I/O errors turned into text.** Tantivy 0.27's segment plugins (`store/plugin.rs`, `inverted_index_plugin.rs`, `fastfield/plugin.rs`) wrap I/O errors as `InternalError(e.to_string())`, which loses the error kind. `ffi.rs` recognizes a full disk by comparing the text with the OS's own messages. A fix upstream would let that matching go.

## Make the .NET API feel native

- **Finer-grained cancellation.** `Search`, `Count` and `ForceMerge` take a `CancellationToken`, checked per segment and per loaded hit during a search, and before each merge. Within a segment a search can't stop, so on an index merged into one segment it only stops while loading hits. Checking inside a segment would mean wrapping Tantivy's scorers without losing Block-WAND. A merge in progress can't stop either: that needs support in Tantivy's merger.
- **Streaming ingestion.** `AddDocuments` taking an `IEnumerable<T>` or `IAsyncEnumerable<T>`, plus loading NDJSON from a `Stream`. Async helps here because the documents usually come from async I/O. Its failure semantics should match `AddDocument`: a full disk rolls back to the last commit.
- **Exception types.** Errors are a `TantivyException` with a `Code`, plus `QueryParseException`. Consider subclasses such as `IndexCorruptedException` and `IndexLockedException` for `catch` clauses. They could ship in a minor release, since `TantivyException` stays the base type.
- **Typed aggregations.** A typed request builder (terms, range, histogram, stats) and matching result types, replacing the raw JSON string and `JsonElement`. This is the largest design item. It can be added after 1.0 without breaking anything.
- **XML documentation review.** The build produces docs with 0 warnings. Remaining work: check that every public member that can throw has `<exception>` tags with the codes it can produce.
