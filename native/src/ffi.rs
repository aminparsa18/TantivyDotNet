//! Plumbing shared by every export: status codes, error conversion, panic containment, and
//! reading pointer + length arguments.

use std::io;
use std::panic::{catch_unwind, AssertUnwindSafe};

use tantivy::aggregation::AggregationError;
use tantivy::directory::error::{Incompatibility, LockError, OpenDirectoryError, OpenReadError, OpenWriteError};
use tantivy::{TantivyError, INDEX_FORMAT_OLDEST_SUPPORTED_VERSION, INDEX_FORMAT_VERSION};

use crate::TdnString;

/// Status codes returned by every fallible export. Mirrored by `TantivyErrorCode` in C#.
pub mod status {
    pub const OK: i32 = 0;
    pub const ERROR: i32 = 1;
    pub const INVALID_ARGUMENT: i32 = 2;
    pub const QUERY_PARSE: i32 = 3;
    pub const INDEX_ALREADY_EXISTS: i32 = 4;
    pub const IO: i32 = 5;
    pub const LOCK_BUSY: i32 = 6;
    pub const PANIC: i32 = 7;
    pub const INCOMPATIBLE_INDEX: i32 = 8;
    pub const CORRUPTED: i32 = 9;
    pub const DISK_FULL: i32 = 10;
    /// The caller cancelled the call through its cancellation flag (see `cancel`). Not in
    /// `TantivyErrorCode`: .NET throws `OperationCanceledException` for it.
    pub const CANCELLED: i32 = 11;
}

#[derive(Debug)]
pub struct FfiError {
    pub code: i32,
    pub message: String,
    /// What damaged files would explain this error; `integrity::diagnose` checks the index for
    /// them. Set from the Tantivy error, before it's turned into a code and text.
    pub suspect: Suspect,
}

/// Whether an error could come from damaged index files.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Suspect {
    /// No: a usage error, a full disk, a lock, aggregation limits and so on.
    No,
    /// A file of the index doesn't exist (an `IO` error): damage if the latest commit lists it,
    /// otherwise a merge just replaced it.
    MissingFile,
    /// Tantivy's catch-all errors for what went wrong inside it (a merge thread that panicked
    /// reading garbled data, an internal error), and panics.
    Internal,
}

impl FfiError {
    pub fn new(code: i32, message: impl Into<String>) -> Self {
        Self { code, message: message.into(), suspect: Suspect::No }
    }

    pub fn invalid(message: impl Into<String>) -> Self {
        Self::new(status::INVALID_ARGUMENT, message)
    }
}

impl From<TantivyError> for FfiError {
    fn from(e: TantivyError) -> Self {
        if crate::cancel::is_cancelled(&e) {
            return crate::cancel::error();
        }
        // An index (segment) format this Tantivy can't read: Tantivy's own message tells Rust users
        // to change their tantivy dependency, which a .NET user can't act on.
        if let TantivyError::IncompatibleIndex(inc)
        | TantivyError::OpenReadError(OpenReadError::IncompatibleIndex(inc)) = &e
        {
            return Self::new(status::INCOMPATIBLE_INDEX, incompatible_message(inc));
        }
        if let Some(io) = io_error_of(&e) {
            if is_disk_full(io) {
                return Self::new(status::DISK_FULL, e.to_string());
            }
            // Tantivy reports a file whose footer is cut short or garbled ("File corrupted",
            // "Footer magic byte mismatch") as an io::Error of one of these kinds. Nothing else that
            // reaches here produces them: our own JSON inputs have their own errors.
            if matches!(io.kind(), io::ErrorKind::InvalidData | io::ErrorKind::UnexpectedEof) {
                return Self::new(status::CORRUPTED, corrupted_message(&e.to_string()));
            }
        }
        // Tantivy turns some IO errors into text (the doc store and other segment components
        // report them as `InternalError(e.to_string())`). The OS error's text still says which.
        if let TantivyError::InternalError(text) | TantivyError::ErrorInThread(text) | TantivyError::SystemError(text) =
            &e
        {
            if is_disk_full_text(text) {
                return Self::new(status::DISK_FULL, e.to_string());
            }
        }
        let code = match &e {
            // `.managed.json` only lists the files garbage collection may delete; without it the
            // index opens and works, but files not listed are never cleaned up
            // (CorruptionTests.Deleting_a_damaged_managed_json_recovers_the_index).
            TantivyError::DataCorruption(_) if e.to_string().contains("`\".managed.json\"`") => {
                return Self::new(
                    status::CORRUPTED,
                    format!(
                        "the index's list of files to clean up is damaged: {e}. The index itself isn't affected: \
                         delete .managed.json from the index directory to open it. The files there at that \
                         point are then never deleted automatically, even after merges replace them"
                    ),
                )
            }
            TantivyError::DataCorruption(_) => return Self::new(status::CORRUPTED, corrupted_message(&e.to_string())),
            TantivyError::IndexAlreadyExists => status::INDEX_ALREADY_EXISTS,
            TantivyError::LockFailure(..) => status::LOCK_BUSY,
            TantivyError::OpenDirectoryError(_)
            | TantivyError::OpenReadError(_)
            | TantivyError::OpenWriteError(_)
            | TantivyError::IoError(_) => status::IO,
            TantivyError::FieldNotFound(_)
            | TantivyError::InvalidArgument(_)
            | TantivyError::SchemaError(_)
            | TantivyError::AggregationError(
                AggregationError::InvalidRequest(_) | AggregationError::DateHistogramParseError(_),
            ) => status::INVALID_ARGUMENT,
            _ => status::ERROR,
        };
        let mut error = Self::new(code, e.to_string());
        error.suspect = match e {
            TantivyError::OpenReadError(OpenReadError::FileDoesNotExist(_)) => Suspect::MissingFile,
            TantivyError::SystemError(_) | TantivyError::ErrorInThread(_) | TantivyError::InternalError(_) => {
                Suspect::Internal
            }
            _ => Suspect::No,
        };
        error
    }
}

/// The OS error under a Tantivy error, if there is one. Tantivy's error types don't expose it
/// through `Error::source`, so each wrapper is unpacked here.
fn io_error_of(e: &TantivyError) -> Option<&io::Error> {
    match e {
        TantivyError::IoError(io) => Some(io),
        TantivyError::OpenReadError(OpenReadError::IoError { io_error, .. })
        | TantivyError::OpenWriteError(OpenWriteError::IoError { io_error, .. })
        | TantivyError::OpenDirectoryError(OpenDirectoryError::IoError { io_error, .. }) => Some(io_error),
        TantivyError::LockFailure(LockError::IoError(io), _) => Some(io),
        _ => None,
    }
}

/// ENOSPC / ERROR_DISK_FULL, or a disk quota: Rust maps all of them to these kinds. Some writers
/// wrap the OS error in a new `io::Error` of kind `Other` (a real ENOSPC reached us as
/// "An IO error occurred: 'No space left on device (os error 28)'"), so its text is checked too.
pub fn is_disk_full(io: &io::Error) -> bool {
    matches!(io.kind(), io::ErrorKind::StorageFull | io::ErrorKind::QuotaExceeded)
        || is_disk_full_text(&io.to_string())
        || is_disk_full_text(&format!("{io:?}"))
}

/// OS error codes of a full disk or a used-up quota.
#[cfg(windows)]
pub const DISK_FULL_OS_ERRORS: [i32; 2] = [112, 39]; // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
#[cfg(target_os = "linux")]
pub const DISK_FULL_OS_ERRORS: [i32; 2] = [28, 122]; // ENOSPC, EDQUOT
#[cfg(not(any(windows, target_os = "linux")))]
pub const DISK_FULL_OS_ERRORS: [i32; 2] = [28, 69]; // ENOSPC, EDQUOT (macOS, BSDs)

/// Whether `text` contains an OS disk-full error turned into text. Compared with the OS's own
/// message for those codes in this process, so it also works where the messages are localized.
/// Also recognizes the `Debug` form (`Os { code: 28, kind: StorageFull, .. }`).
fn is_disk_full_text(text: &str) -> bool {
    text.contains("kind: StorageFull")
        || text.contains("kind: QuotaExceeded")
        || DISK_FULL_OS_ERRORS.iter().any(|&code| text.contains(&io::Error::from_raw_os_error(code).to_string()))
}

pub fn corrupted_message(detail: &str) -> String {
    format!(
        "the index is damaged: {detail}. SearchIndex.VerifyIntegrity lists the damaged files; restore the index \
         from a backup or rebuild it from the source data"
    )
}

fn incompatible_message(inc: &Incompatibility) -> String {
    let library = tantivy::version();
    match inc {
        Incompatibility::IndexMismatch { index_version, .. } => format!(
            "the index was written by {index_version}, which this TantivyDotNet ({library}) can't read: it reads \
             index formats {INDEX_FORMAT_OLDEST_SUPPORTED_VERSION} to {INDEX_FORMAT_VERSION}. Reindex the data, \
             or read it with the TantivyDotNet release that wrote it"
        ),
        Incompatibility::CompressionMismatch { index_compression_format, .. } => format!(
            "the index's doc store uses {index_compression_format} compression, which this TantivyDotNet \
             ({library}) doesn't support. Reindex the data, or read it with the TantivyDotNet release that wrote it"
        ),
    }
}

pub type FfiResult<T> = Result<T, FfiError>;

/// Runs `f`, converting both errors and panics into a status code, and writes the error message
/// (if any) to `err_out`. No panic escapes this function.
pub fn guard(err_out: *mut TdnString, f: impl FnOnce() -> FfiResult<()>) -> i32 {
    let (code, message) = match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(())) => return status::OK,
        Ok(Err(e)) => (e.code, e.message),
        Err(payload) => {
            let e = panic_error(payload);
            (e.code, e.message)
        }
    };
    if !err_out.is_null() {
        // Writing a POD struct through a caller-provided pointer; cannot panic.
        unsafe { err_out.write(TdnString::from_string(message)) };
    }
    code
}

/// The `PANIC` error for a caught panic's payload.
pub fn panic_error(payload: Box<dyn std::any::Any + Send>) -> FfiError {
    let detail = payload
        .downcast_ref::<&str>()
        .map(|s| s.to_string())
        .or_else(|| payload.downcast_ref::<String>().cloned())
        .unwrap_or_else(|| "unknown panic payload".to_owned());
    let mut error = FfiError::new(status::PANIC, format!("native panic: {detail}"));
    error.suspect = Suspect::Internal;
    error
}

/// Borrows a UTF-8 argument passed as pointer + length. `len == 0` accepts a null pointer.
///
/// # Safety
/// `ptr` must point to `len` readable bytes that stay valid for the duration of the call.
pub unsafe fn str_arg<'a>(ptr: *const u8, len: usize, what: &str) -> FfiResult<&'a str> {
    if len == 0 {
        return Ok("");
    }
    if ptr.is_null() {
        return Err(FfiError::invalid(format!("{what}: null pointer with non-zero length")));
    }
    std::str::from_utf8(std::slice::from_raw_parts(ptr, len))
        .map_err(|e| FfiError::invalid(format!("{what}: invalid UTF-8 ({e})")))
}

/// Borrows a handle created by one of the `*_create`/`*_open` exports.
///
/// # Safety
/// `ptr` must be null or a live handle of type `T` produced by this library.
pub unsafe fn handle<'a, T>(ptr: *const T, what: &str) -> FfiResult<&'a T> {
    ptr.as_ref().ok_or_else(|| FfiError::invalid(format!("{what} handle is null")))
}

/// Writes `value` to an out-parameter, failing cleanly if the caller passed null.
///
/// # Safety
/// `out` must be null or valid for writes.
pub unsafe fn write_out<T>(out: *mut T, value: T, what: &str) -> FfiResult<()> {
    if out.is_null() {
        return Err(FfiError::invalid(format!("{what} out-parameter is null")));
    }
    out.write(value);
    Ok(())
}

/// Drops a handle created with `Box::into_raw`, swallowing any panic from its destructor.
///
/// # Safety
/// `ptr` must be null or a live handle of type `T` produced by this library, not freed before.
pub unsafe fn free_box<T>(ptr: *mut T) {
    if !ptr.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| drop(Box::from_raw(ptr))));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn incompatible_index_has_its_own_status() {
        let inc = || Incompatibility::CompressionMismatch {
            library_compression_format: "lz4".into(),
            index_compression_format: "snappy".into(),
        };
        for e in [
            TantivyError::IncompatibleIndex(inc()),
            TantivyError::OpenReadError(OpenReadError::IncompatibleIndex(inc())),
        ] {
            let ffi = FfiError::from(e);
            assert_eq!(ffi.code, status::INCOMPATIBLE_INDEX);
            assert!(ffi.message.contains("snappy compression"), "{}", ffi.message);
            assert!(ffi.message.contains("Reindex"), "{}", ffi.message);
        }
    }

    #[test]
    fn a_full_disk_has_its_own_status_however_tantivy_wraps_it() {
        let os = || io::Error::from_raw_os_error(DISK_FULL_OS_ERRORS[0]);
        let quota = || io::Error::from_raw_os_error(DISK_FULL_OS_ERRORS[1]);
        for e in [
            TantivyError::from(os()),
            TantivyError::from(quota()),
            // Wrapped in an error of another kind, as a real full disk reached us.
            TantivyError::from(io::Error::other(os())),
            TantivyError::OpenWriteError(OpenWriteError::wrap_io_error(os(), "a.idx".into())),
            // Turned into text by Tantivy, in Display and in Debug form.
            TantivyError::InternalError(os().to_string()),
            TantivyError::ErrorInThread(format!("merge failed: {:?}", os())),
        ] {
            let text = e.to_string();
            assert_eq!(FfiError::from(e).code, status::DISK_FULL, "{text}");
        }
        assert_eq!(FfiError::from(TantivyError::InternalError("something else".into())).code, status::ERROR);
        assert_eq!(
            FfiError::from(TantivyError::from(io::Error::from(io::ErrorKind::PermissionDenied))).code,
            status::IO
        );
    }

    #[test]
    fn damaged_files_have_their_own_status() {
        let footer = io::Error::new(io::ErrorKind::InvalidData, "Footer magic byte mismatch. File corrupted");
        for e in [
            TantivyError::DataCorruption(tantivy::error::DataCorruption::comment_only("bad")),
            TantivyError::OpenReadError(OpenReadError::wrap_io_error(footer, "a.idx".into())),
        ] {
            let ffi = FfiError::from(e);
            assert_eq!(ffi.code, status::CORRUPTED);
            assert!(ffi.message.starts_with("the index is damaged: "), "{}", ffi.message);
            assert!(ffi.message.contains("VerifyIntegrity"), "{}", ffi.message);
        }
        let missing = FfiError::from(TantivyError::from(OpenReadError::FileDoesNotExist("a.idx".into())));
        assert_eq!((missing.code, missing.suspect), (status::IO, Suspect::MissingFile));
        let merge = FfiError::from(TantivyError::SystemError("Merge thread panicked: mid > len".into()));
        assert_eq!((merge.code, merge.suspect), (status::ERROR, Suspect::Internal));
        // Not damage, so diagnose doesn't read the whole index for it.
        let limit = FfiError::from(TantivyError::AggregationError(AggregationError::BucketLimitExceeded {
            limit: 1,
            current: 2,
        }));
        assert_eq!((limit.code, limit.suspect), (status::ERROR, Suspect::No));
    }
}
