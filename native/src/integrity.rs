//! Integrity check of an index's committed files: each file of each committed segment must exist,
//! and its content must match the CRC32 that Tantivy wrote in its footer.
//!
//! Tantivy's own `Index::validate_checksum` only looks at files that are both listed in
//! `.managed.json` and present, so a deleted segment file (or a lost `.managed.json`) reads as
//! "no damage". Here every expected file is checked whether or not it's listed.

use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::PathBuf;

use serde::Serialize;
use tantivy::directory::error::OpenReadError;
use tantivy::index::{SegmentComponent, SegmentMeta};
use tantivy::{Directory, Index};

use crate::ffi::{self, status, FfiError, FfiResult, Suspect};

/// Components every segment has. The delete bitset exists only once a segment has deletes; the
/// temp store only while a segment is being written (never in a committed one).
const COMPONENTS: [SegmentComponent; 6] = [
    SegmentComponent::Postings,
    SegmentComponent::Positions,
    SegmentComponent::FastFields,
    SegmentComponent::FieldNorms,
    SegmentComponent::Terms,
    SegmentComponent::Store,
];

#[derive(Serialize, Debug, PartialEq)]
#[serde(rename_all = "lowercase")]
pub enum ProblemKind {
    /// The file doesn't exist.
    Missing,
    /// The file exists, but its footer can't be read or its checksum doesn't match.
    Damaged,
}

#[derive(Serialize, Debug)]
pub struct Problem {
    pub file: String,
    pub kind: ProblemKind,
    pub message: String,
}

/// Checks the files of the last commit: that they exist, and with `checksums` that their content
/// is intact (which reads all of them). Fails (with `DataCorruption`, so the `Corrupted` status)
/// only when `meta.json` itself can't be read, as then there is no list of files to check.
pub fn verify(index: &Index, checksums: bool) -> FfiResult<Vec<Problem>> {
    let metas = index.load_metas()?;
    let directory = index.directory();
    let mut problems = Vec::new();
    for segment in &metas.segments {
        for path in segment_files(segment) {
            let file = path.to_string_lossy().into_owned();
            if !directory.exists(&path).unwrap_or(false) {
                problems.push(Problem { file, kind: ProblemKind::Missing, message: "the file doesn't exist".into() });
                continue;
            }
            if !checksums {
                continue;
            }
            match directory.validate_checksum(&path) {
                Ok(true) => {}
                Ok(false) => problems.push(Problem {
                    file,
                    kind: ProblemKind::Damaged,
                    message: "the content doesn't match the checksum written with it".into(),
                }),
                // Deleted since `exists`: a merge replaced the commit being checked.
                Err(OpenReadError::FileDoesNotExist(_)) => problems.push(Problem {
                    file,
                    kind: ProblemKind::Missing,
                    message: "the file doesn't exist".into(),
                }),
                Err(e) => problems.push(Problem { file, kind: ProblemKind::Damaged, message: e.to_string() }),
            }
        }
    }
    Ok(problems)
}

/// Runs `f`, an operation that reads `index`'s files, and tells damage apart from other failures.
///
/// Tantivy doesn't checksum files as it reads them (that would mean reading the whole index), so
/// damaged content surfaces as whatever the code reading it runs into: a panic, an unclassified
/// error, or, for a deleted file, `FileDoesNotExist`. A missing file can also be a race, not
/// damage: another process's writer deleted the files of a commit that a merge replaced. So when
/// `f` fails that way, the latest commit is checked; if its files are missing or damaged, the
/// error becomes `CORRUPTED` and names them. Otherwise the original error is returned.
pub fn diagnose<T>(index: &Index, f: impl FnOnce() -> FfiResult<T>) -> FfiResult<T> {
    let error = match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(value)) => return Ok(value),
        Ok(Err(e)) if e.suspect == Suspect::No => return Err(e),
        Ok(Err(e)) => e,
        Err(payload) => ffi::panic_error(payload),
    };
    // A missing file only needs the cheap check: do the commit's files exist?
    let checksums = error.suspect != Suspect::MissingFile;
    match verify(index, checksums) {
        Ok(problems) if !problems.is_empty() => {
            Err(FfiError::new(status::CORRUPTED, damage_message(&problems, &error)))
        }
        Err(e) if e.code == status::CORRUPTED => Err(e),
        _ => Err(error),
    }
}

fn damage_message(problems: &[Problem], error: &FfiError) -> String {
    const LISTED: usize = 5;
    let mut files: Vec<String> = problems.iter().take(LISTED).map(|p| format!("{} ({:?})", p.file, p.kind)).collect();
    if problems.len() > LISTED {
        files.push(format!("and {} more", problems.len() - LISTED));
    }
    ffi::corrupted_message(&format!(
        "{} file(s) of the latest commit are missing or damaged: {} (the operation failed with: {})",
        problems.len(),
        files.join(", "),
        error.message
    ))
}

fn segment_files(segment: &SegmentMeta) -> impl Iterator<Item = PathBuf> + '_ {
    let delete = segment.has_deletes().then_some(SegmentComponent::Delete);
    COMPONENTS.into_iter().chain(delete).map(|c| segment.relative_path(c))
}

#[cfg(test)]
mod tests {
    use tantivy::index::SegmentComponent;
    use tantivy::schema::{Schema, STORED, TEXT};
    use tantivy::{doc, Directory, Index, IndexWriter, Term};

    use super::{diagnose, verify, OpenReadError, ProblemKind};
    use crate::ffi::{status, FfiError, Suspect};

    fn index_with_deletes() -> Index {
        let mut builder = Schema::builder();
        let body = builder.add_text_field("body", TEXT | STORED);
        let index = Index::create_in_ram(builder.build());
        let mut writer: IndexWriter = index.writer_with_num_threads(1, 15_000_000).unwrap();
        writer.add_document(doc!(body => "one")).unwrap();
        writer.add_document(doc!(body => "two")).unwrap();
        writer.commit().unwrap();
        writer.delete_term(Term::from_field_text(body, "one"));
        writer.commit().unwrap();
        index
    }

    #[test]
    fn a_healthy_index_has_no_problems() {
        let index = index_with_deletes();
        assert!(verify(&index, true).unwrap().is_empty());
        // Every file checked exists, so the expected list matches what Tantivy writes.
        let metas = index.load_metas().unwrap();
        assert_eq!(super::segment_files(&metas.segments[0]).count(), 7);
    }

    #[test]
    fn missing_and_damaged_files_are_reported() {
        let index = index_with_deletes();
        let segment = index.load_metas().unwrap().segments[0].clone();
        let dir = index.directory();
        let store = segment.relative_path(tantivy::index::SegmentComponent::Store);
        let terms = segment.relative_path(tantivy::index::SegmentComponent::Terms);
        // Flip one byte in the middle of the doc store; drop the term dictionary.
        let mut bytes = dir.atomic_read(&store).unwrap();
        let middle = bytes.len() / 2;
        bytes[middle] ^= 0xff;
        dir.atomic_write(&store, &bytes).unwrap();
        dir.delete(&terms).unwrap();

        let mut problems = verify(&index, true).unwrap();
        problems.sort_by(|a, b| a.file.cmp(&b.file));
        let found: Vec<_> = problems.iter().map(|p| (p.file.rsplit('.').next().unwrap(), &p.kind)).collect();
        assert_eq!(found, [("store", &ProblemKind::Damaged), ("term", &ProblemKind::Missing)], "{problems:?}");
        // Without checksums, only the missing file.
        assert_eq!(verify(&index, false).unwrap().len(), 1);
    }

    fn damage_store(index: &Index) {
        let segment = index.load_metas().unwrap().segments[0].clone();
        let store = segment.relative_path(SegmentComponent::Store);
        let mut bytes = index.directory().atomic_read(&store).unwrap();
        let middle = bytes.len() / 2;
        bytes[middle] ^= 0xff;
        index.directory().atomic_write(&store, &bytes).unwrap();
    }

    fn missing_file_error() -> FfiError {
        FfiError::from(tantivy::TantivyError::from(OpenReadError::FileDoesNotExist("gone.idx".into())))
    }

    #[test]
    fn a_panic_over_damaged_files_becomes_corrupted() {
        let index = index_with_deletes();
        damage_store(&index);
        let e = diagnose::<()>(&index, || panic!("index out of bounds")).unwrap_err();
        assert_eq!(e.code, status::CORRUPTED, "{}", e.message);
        assert!(e.message.contains(".store (Damaged)"), "{}", e.message);
        assert!(e.message.contains("index out of bounds"), "{}", e.message);
    }

    #[test]
    fn a_panic_over_an_intact_index_stays_a_panic() {
        let index = index_with_deletes();
        let e = diagnose::<()>(&index, || panic!("a bug")).unwrap_err();
        assert_eq!(e.code, status::PANIC);
        assert_eq!(e.message, "native panic: a bug");
    }

    #[test]
    fn a_missing_file_the_commit_still_lists_is_corruption() {
        let index = index_with_deletes();
        let segment = index.load_metas().unwrap().segments[0].clone();
        index.directory().delete(&segment.relative_path(SegmentComponent::Postings)).unwrap();
        let e = diagnose::<()>(&index, || Err(missing_file_error())).unwrap_err();
        assert_eq!(e.code, status::CORRUPTED, "{}", e.message);
        assert!(e.message.contains(".idx (Missing)"), "{}", e.message);
    }

    #[test]
    fn a_missing_file_of_a_replaced_commit_stays_an_io_error() {
        // The file is gone, but the latest commit doesn't use it: a merge replaced it. Even with
        // a damaged store, which only the (skipped) checksum pass would find.
        let index = index_with_deletes();
        damage_store(&index);
        let e = diagnose::<()>(&index, || Err(missing_file_error())).unwrap_err();
        assert_eq!(e.code, status::IO);
        assert_eq!(e.suspect, Suspect::MissingFile);
    }

    #[test]
    fn usage_errors_pass_through_unchecked() {
        let index = index_with_deletes();
        damage_store(&index);
        let e = diagnose::<()>(&index, || Err(FfiError::invalid("no such field"))).unwrap_err();
        assert_eq!(e.code, status::INVALID_ARGUMENT);
        assert_eq!(diagnose(&index, || Ok(7)).unwrap(), 7);
    }
}
