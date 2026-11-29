//! Commit and rollback for a writer, without half-applied states.
//!
//! Tantivy marks a commit's segments as committed in memory before it writes meta.json. When that
//! write fails (an IO error; on Windows "Access is denied" while another handle has the file
//! open), the writer's memory and the disk disagree, and the next merge to finish writes
//! meta.json from memory: it publishes the failed commit, minus the deletes that landed on the
//! merged segments. So a failed commit rolls the writer back to the last successful commit,
//! which also stops merges that are running from publishing anything (they belong to the old,
//! killed segment updater).

use tantivy::IndexWriter;

use crate::ffi::{FfiError, FfiResult};
use crate::merging::MergePolicySpec;

/// Commits; on failure rolls back to the last successful commit and returns the commit's error.
pub fn commit(writer: &mut IndexWriter, policy: &MergePolicySpec) -> FfiResult<()> {
    let Err(error) = writer.commit() else { return Ok(()) };
    Err(roll_back_after(writer, policy, FfiError::from(error)))
}

/// Adds documents with `add`. Indexing threads write segment files (the doc store) while
/// documents come in, not only on commit. If one of them fails, on a full disk for instance, it
/// stops the writer: this add and every later one fail with Tantivy's "An index writer was
/// killed", which hides the cause, and only a rollback makes the writer usable again. So the
/// thread's own error is fetched (`prepare_commit` joins the threads and returns it), the writer
/// is rolled back, and that error is returned, as for a failed commit.
pub fn add(
    writer: &mut IndexWriter,
    policy: &MergePolicySpec,
    add: impl FnOnce(&IndexWriter) -> tantivy::Result<()>,
) -> FfiResult<()> {
    let Err(killed) = add(writer) else { return Ok(()) };
    let cause = match writer.prepare_commit() {
        Err(cause) => FfiError::from(cause),
        // No thread reported an error (not expected): don't commit, report what add saw.
        Ok(prepared) => {
            let _ = prepared.abort();
            FfiError::from(killed)
        }
    };
    Err(roll_back_after(writer, policy, cause))
}

/// Rolls back after `error`, and says in its message what happened to the writer.
fn roll_back_after(writer: &mut IndexWriter, policy: &MergePolicySpec, mut error: FfiError) -> FfiError {
    match rollback(writer, policy) {
        Ok(()) => error.message.push_str(" (the writer was rolled back: changes since the last commit were discarded)"),
        Err(e) => error
            .message
            .push_str(&format!(" (rolling back failed too: {}; dispose the writer and create a new one)", e.message)),
    }
    error
}

/// Discards everything since the last commit. Tantivy's rollback replaces the writer with a new
/// one, which has the default merge policy, so ours is set again.
pub fn rollback(writer: &mut IndexWriter, policy: &MergePolicySpec) -> FfiResult<()> {
    writer.rollback()?;
    if !matches!(policy, MergePolicySpec::Default) {
        writer.set_merge_policy(policy.build());
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use std::sync::atomic::Ordering;

    use tantivy::indexer::NoMergePolicy;
    use tantivy::schema::{Schema, FAST, INDEXED, STORED};
    use tantivy::{doc, Index, IndexWriter, ReloadPolicy, Term};

    use crate::merging::MergePolicySpec;
    use crate::testing::FailingDirectory;

    const NONE: MergePolicySpec = MergePolicySpec::None;

    /// Tantivy marks a commit's segments committed in memory before writing meta.json. If that
    /// write fails and a merge then finishes, the merge publishes the failed commit's new segments
    /// but not its deletes on the merged segments: a document count no commit had (step 9.5).
    #[test]
    fn a_failed_commit_never_becomes_visible() {
        let mut builder = Schema::builder();
        let id = builder.add_u64_field("id", INDEXED | STORED | FAST);
        let dir = FailingDirectory::default();
        let index = Index::create(dir.clone(), builder.build(), Default::default()).unwrap();
        let reader = index.reader_builder().reload_policy(ReloadPolicy::Manual).try_into().unwrap();
        let mut writer: IndexWriter = index.writer_with_num_threads(1, 15_000_000).unwrap();
        writer.set_merge_policy(Box::new(NoMergePolicy));
        let add = |w: &IndexWriter, ids: std::ops::Range<u64>| {
            for i in ids {
                w.add_document(doc!(id => i)).unwrap();
            }
        };
        add(&writer, 0..10);
        super::commit(&mut writer, &NONE).unwrap();
        add(&writer, 10..20);
        super::commit(&mut writer, &NONE).unwrap();
        reader.reload().unwrap();
        assert_eq!(reader.searcher().num_docs(), 20);
        let committed: Vec<_> = reader.searcher().segment_readers().iter().map(|s| s.segment_id()).collect();

        // 10 more documents and one delete; meta.json can't be written.
        add(&writer, 20..30);
        writer.delete_term(Term::from_field_u64(id, 0));
        dir.fail_meta.store(true, Ordering::SeqCst);
        let error = super::commit(&mut writer, &NONE).unwrap_err();
        assert!(error.message.contains("Access is denied (test)"), "{}", error.message);
        assert!(error.message.contains("rolled back"), "{}", error.message);
        dir.fail_meta.store(false, Ordering::SeqCst);
        // The rollback kept our merge policy (Tantivy's new writer has the default one).
        assert_eq!(format!("{:?}", writer.get_merge_policy()), "NoMergePolicy");

        // A merge of the two committed segments rewrites meta.json.
        writer.merge(&committed).wait().unwrap();
        reader.reload().unwrap();
        // 20 = the last successful commit. Plain Tantivy shows 29 here: the failed commit,
        // published by the merge.
        assert_eq!(reader.searcher().num_docs(), 20, "a merge published the failed commit");

        // The writer still works: a new commit publishes only what was added after the failure.
        add(&writer, 30..35);
        super::commit(&mut writer, &NONE).unwrap();
        reader.reload().unwrap();
        assert_eq!(reader.searcher().num_docs(), 25);
    }

    /// An index of `committed` documents in a directory with unlimited space, and its writer.
    fn disk_index(committed: u64) -> (FailingDirectory, Index, IndexWriter, tantivy::schema::Field) {
        let mut builder = Schema::builder();
        let id = builder.add_u64_field("id", INDEXED | STORED | FAST);
        let body = builder.add_text_field("body", tantivy::schema::TEXT | STORED);
        let dir = FailingDirectory::default();
        let index = Index::create(dir.clone(), builder.build(), Default::default()).unwrap();
        let mut writer: IndexWriter = index.writer_with_num_threads(1, 15_000_000).unwrap();
        writer.set_merge_policy(Box::new(NoMergePolicy));
        for i in 0..committed {
            writer.add_document(doc!(id => i, body => format!("document {i} lorem ipsum"))).unwrap();
            if i % 100 == 99 {
                super::commit(&mut writer, &NONE).unwrap();
            }
        }
        super::commit(&mut writer, &NONE).unwrap();
        (dir, index, writer, body)
    }

    fn live_docs(index: &Index) -> u64 {
        index
            .reader_builder()
            .reload_policy(ReloadPolicy::Manual)
            .try_into()
            .map(|r: tantivy::IndexReader| r.searcher().num_docs())
            .unwrap()
    }

    /// The disk fills up while documents are added or committed: wherever that happens (the doc
    /// store an indexing thread streams to, another segment file, `.managed.json`, `meta.json`),
    /// the add or the commit fails with `DISK_FULL` and rolls the writer back, the index stays at
    /// the last commit, and once there's space again the writer commits normally.
    #[test]
    fn adds_and_commits_on_a_full_disk_fail_cleanly() {
        for space in [0, 100, 1_000, 3_000, 10_000, 30_000, 60_000] {
            let (dir, index, mut writer, body) = disk_index(300);
            dir.space.store(space, Ordering::SeqCst);
            let mut result = Ok(());
            for i in 0..2_000 {
                let doc = doc!(body => format!("uncommitted {i} with some more text to write, so that the doc store fills a block"));
                result = super::add(&mut writer, &NONE, |w| w.add_document(doc).map(drop));
                if result.is_err() {
                    break;
                }
            }
            let error = result.and_then(|()| super::commit(&mut writer, &NONE)).unwrap_err();
            assert_eq!(error.code, crate::ffi::status::DISK_FULL, "space {space}: {}", error.message);
            assert!(error.message.contains("rolled back"), "{}", error.message);
            assert_eq!(live_docs(&index), 300, "space {space}");
            assert!(crate::integrity::verify(&index, true).unwrap().is_empty(), "space {space}");

            dir.space.store(u64::MAX, Ordering::SeqCst);
            writer.add_document(doc!(body => "after")).unwrap();
            super::commit(&mut writer, &NONE).unwrap();
            assert_eq!(live_docs(&index), 301, "space {space}");
        }
        // Whether an add or the commit sees the failure depends on when the indexing thread
        // dies; the next test makes sure of the add.
    }

    /// An indexing thread ran out of space and stopped the writer: the next add reports the
    /// thread's `DISK_FULL`, not Tantivy's "An index writer was killed", and rolls back.
    #[test]
    fn an_add_after_an_indexing_thread_ran_out_of_space_reports_disk_full() {
        let (dir, index, mut writer, body) = disk_index(300);
        dir.space.store(0, Ordering::SeqCst);
        let started = std::time::Instant::now();
        let error = loop {
            let doc = doc!(body => "a document for an indexing thread that has no space to write it");
            if let Err(e) = super::add(&mut writer, &NONE, |w| w.add_document(doc).map(drop)) {
                break e;
            }
            assert!(started.elapsed() < std::time::Duration::from_secs(30), "adds kept succeeding on a full disk");
        };
        assert_eq!(error.code, crate::ffi::status::DISK_FULL, "{}", error.message);
        assert!(error.message.contains("rolled back"), "{}", error.message);
        assert_eq!(live_docs(&index), 300);

        dir.space.store(u64::MAX, Ordering::SeqCst);
        writer.add_document(doc!(body => "after")).unwrap();
        super::commit(&mut writer, &NONE).unwrap();
        assert_eq!(live_docs(&index), 301);
    }

    /// The disk fills up while a merge writes the merged segment: the merge fails with
    /// `DISK_FULL` without retrying, and the index keeps its segments and documents.
    #[test]
    fn a_merge_on_a_full_disk_fails_cleanly() {
        for space in [0, 1_000, 10_000] {
            let (dir, index, mut writer, _) = disk_index(500);
            let segments = index.searchable_segment_metas().unwrap().len();
            assert!(segments >= 5);
            dir.space.store(space, Ordering::SeqCst);
            let started = std::time::Instant::now();
            let error =
                crate::merging::force_merge(&mut writer, &index, &NONE, 1, crate::cancel::Cancel::NONE).unwrap_err();
            assert_eq!(error.code, crate::ffi::status::DISK_FULL, "space {space}: {}", error.message);
            // No retry rounds (they sleep 20 ms, 40 ms, ...).
            assert!(started.elapsed() < std::time::Duration::from_millis(500), "{:?}", started.elapsed());
            assert_eq!(index.searchable_segment_metas().unwrap().len(), segments);
            assert_eq!(live_docs(&index), 500);
            assert!(crate::integrity::verify(&index, true).unwrap().is_empty());

            dir.space.store(u64::MAX, Ordering::SeqCst);
            crate::merging::force_merge(&mut writer, &index, &NONE, 1, crate::cancel::Cancel::NONE).unwrap();
            assert_eq!(index.searchable_segment_metas().unwrap().len(), 1);
            assert_eq!(live_docs(&index), 500);
        }
    }
}
