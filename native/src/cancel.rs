//! Cancellation requested by the caller while an export runs (a .NET `CancellationToken`).
//!
//! The caller passes a pointer to a `u32` it owns (null = not cancellable) and sets it to non-zero,
//! from any thread, to ask the call to stop. The native side only reads it, at points where
//! stopping is safe: before each segment of a search, between the hits whose documents it loads,
//! and before each merge of a forced merge. Work already started at such a point (searching one
//! segment, one merge) runs to its end. A call that stops returns `status::CANCELLED`.

use std::sync::atomic::{AtomicU32, Ordering};

use tantivy::collector::{Collector, SegmentCollector};
use tantivy::query::Weight;
use tantivy::schema::Schema;
use tantivy::{SegmentOrdinal, SegmentReader, TantivyError};

use crate::ffi::{status, FfiError, FfiResult};

/// Text of the error a cancelled Tantivy call returns, so `FfiError::from` can tell it apart.
const MESSAGE: &str = "the operation was cancelled";

/// The caller's cancellation flag, if it passed one.
#[derive(Clone, Copy, Default)]
pub struct Cancel<'a>(Option<&'a AtomicU32>);

impl<'a> Cancel<'a> {
    pub const NONE: Cancel<'static> = Cancel(None);

    /// # Safety
    /// `flag` is null, or points to a `u32` that stays valid for `'a` and that others only write
    /// atomically (as .NET's `Volatile.Write` does).
    pub unsafe fn from_ptr(flag: *const u32) -> Self {
        // `AtomicU32` has the same size and alignment as `u32`.
        Self(flag.cast::<AtomicU32>().as_ref())
    }

    pub fn is_requested(&self) -> bool {
        self.0.is_some_and(|flag| flag.load(Ordering::Relaxed) != 0)
    }

    pub fn check(&self) -> FfiResult<()> {
        if self.is_requested() {
            return Err(error());
        }
        Ok(())
    }

    fn check_tantivy(&self) -> tantivy::Result<()> {
        if self.is_requested() {
            return Err(TantivyError::InternalError(MESSAGE.to_string()));
        }
        Ok(())
    }

    /// `collector`, checking for cancellation before each segment.
    pub fn wrap<C: Collector>(self, collector: &'a C) -> Cancellable<'a, C> {
        Cancellable { inner: collector, cancel: self }
    }
}

pub fn error() -> FfiError {
    FfiError::new(status::CANCELLED, MESSAGE)
}

/// Whether a Tantivy error is the one a cancelled [`Cancellable`] returned.
pub fn is_cancelled(e: &TantivyError) -> bool {
    matches!(e, TantivyError::InternalError(text) if text == MESSAGE)
}

/// A collector that checks for cancellation before each segment, then forwards to `inner`.
/// `collect_segment` is forwarded too, so the inner collector's own segment loop (Block-WAND for
/// `TopDocs`, posting list lengths for `Count`) is kept.
pub struct Cancellable<'a, C> {
    inner: &'a C,
    cancel: Cancel<'a>,
}

impl<C: Collector> Collector for Cancellable<'_, C> {
    type Fruit = C::Fruit;
    type Child = C::Child;

    fn check_schema(&self, schema: &Schema) -> tantivy::Result<()> {
        self.inner.check_schema(schema)
    }

    fn for_segment(&self, segment_ord: SegmentOrdinal, segment: &SegmentReader) -> tantivy::Result<Self::Child> {
        self.cancel.check_tantivy()?;
        self.inner.for_segment(segment_ord, segment)
    }

    fn requires_scoring(&self) -> bool {
        self.inner.requires_scoring()
    }

    fn merge_fruits(&self, fruits: Vec<<Self::Child as SegmentCollector>::Fruit>) -> tantivy::Result<Self::Fruit> {
        self.inner.merge_fruits(fruits)
    }

    fn collect_segment(
        &self,
        weight: &dyn Weight,
        segment_ord: u32,
        reader: &SegmentReader,
    ) -> tantivy::Result<<Self::Child as SegmentCollector>::Fruit> {
        self.cancel.check_tantivy()?;
        self.inner.collect_segment(weight, segment_ord, reader)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::testing::Fixture;

    const SCHEMA: &str = r#"{"fields":[{"name":"t","type":"text","stored":true}]}"#;
    const REQUEST: &str = r#"{"query":{"type":"all"},"limit":10}"#;

    fn fixture() -> Fixture {
        // Three commits, three segments (merging is off in the fixture).
        Fixture::new(SCHEMA, &[&[r#"{"t":"a"}"#], &[r#"{"t":"b"}"#], &[r#"{"t":"c"}"#]])
    }

    #[test]
    fn an_unset_flag_changes_nothing() {
        let f = fixture();
        let flag = AtomicU32::new(0);
        let cancel = unsafe { Cancel::from_ptr(flag.as_ptr()) };
        let json = crate::search::run_cancellable(&f.searcher, &f.index, REQUEST, cancel).unwrap();
        let result: serde_json::Value = serde_json::from_str(&json).unwrap();
        assert_eq!(result["count"], 3);
        assert!(!unsafe { Cancel::from_ptr(std::ptr::null()) }.is_requested());
    }

    #[test]
    fn a_set_flag_cancels_a_search() {
        let f = fixture();
        let flag = AtomicU32::new(1);
        let cancel = unsafe { Cancel::from_ptr(flag.as_ptr()) };
        for request in [
            REQUEST,
            r#"{"query":{"type":"all"},"limit":0}"#,
            r#"{"query":{"type":"all"},"limit":10,"facets":[]}"#,
            r#"{"query":{"type":"all"},"limit":10,"sort":[{"type":"score"}]}"#,
        ] {
            let e = crate::search::run_cancellable(&f.searcher, &f.index, request, cancel).unwrap_err();
            assert_eq!(e.code, status::CANCELLED, "{request}");
        }
    }

    #[test]
    fn segments_are_checked_one_by_one() {
        let f = fixture();
        assert_eq!(f.searcher.segment_readers().len(), 3);
        let flag = AtomicU32::new(0);
        let cancel = unsafe { Cancel::from_ptr(flag.as_ptr()) };
        // Sets the flag while collecting the first segment: the second is never started.
        struct SetFlag<'f>(&'f AtomicU32);
        impl Collector for SetFlag<'_> {
            type Fruit = ();
            type Child = Noop;
            fn for_segment(&self, _: SegmentOrdinal, _: &SegmentReader) -> tantivy::Result<Noop> {
                self.0.store(1, Ordering::Relaxed);
                Ok(Noop)
            }
            fn requires_scoring(&self) -> bool {
                false
            }
            fn merge_fruits(&self, _: Vec<()>) -> tantivy::Result<()> {
                Ok(())
            }
        }
        struct Noop;
        impl SegmentCollector for Noop {
            type Fruit = ();
            fn collect(&mut self, _: tantivy::DocId, _: tantivy::Score) {}
            fn harvest(self) {}
        }
        let collector = SetFlag(&flag);
        let e = f.searcher.search(&tantivy::query::AllQuery, &cancel.wrap(&collector)).unwrap_err();
        assert!(is_cancelled(&e));
        assert_eq!(FfiError::from(e).code, status::CANCELLED);
    }
}
