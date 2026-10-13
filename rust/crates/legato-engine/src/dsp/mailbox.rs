//! "Latest value" mailbox from the control side to one audio thread: a lock-free triple buffer. The writer fills its private
//! slot and swaps it into the middle; the reader swaps the middle slot out when it is newer. Neither side ever waits, and
//! values are `Copy`, so nothing allocates after construction.

use std::cell::UnsafeCell;
use std::sync::atomic::{AtomicU8, Ordering};
use std::sync::Arc;

const INDEX: u8 = 0b011;
const FRESH: u8 = 0b100;

struct Shared<T> {
    slots: [UnsafeCell<T>; 3],
    /// Index of the middle slot, plus FRESH when the writer put a value there the reader has not taken yet.
    middle: AtomicU8,
}

// SAFETY: each slot is accessed by at most one side at a time: the writer only touches its own slot, the reader only its own,
// and ownership of a slot changes hands through the atomic swap of `middle` (AcqRel), which orders the accesses.
unsafe impl<T: Send> Sync for Shared<T> {}

pub struct Writer<T> {
    s: Arc<Shared<T>>,
    mine: u8,
}

pub struct Reader<T> {
    s: Arc<Shared<T>>,
    mine: u8,
}

/// A mailbox holding `init` (the reader sees it without a "new value" signal).
pub fn mailbox<T: Copy + Send>(init: T) -> (Writer<T>, Reader<T>) {
    let s = Arc::new(Shared { slots: [UnsafeCell::new(init), UnsafeCell::new(init), UnsafeCell::new(init)], middle: AtomicU8::new(1) });
    (Writer { s: s.clone(), mine: 0 }, Reader { s, mine: 2 })
}

impl<T: Copy + Send> Writer<T> {
    /// Publishes `value`; the reader gets it at its next [`Reader::fetch`].
    pub fn publish(&mut self, value: T) {
        // SAFETY: slot `mine` belongs to the writer (see `Shared`), so no one else reads or writes it now.
        unsafe { *self.s.slots[usize::from(self.mine)].get() = value };
        let old = self.s.middle.swap(self.mine | FRESH, Ordering::AcqRel);
        self.mine = old & INDEX;
    }
}

impl<T: Copy + Send> Reader<T> {
    /// The newest value, and whether it is new since the last call.
    pub fn fetch(&mut self) -> (T, bool) {
        let mut fresh = false;
        if self.s.middle.load(Ordering::Relaxed) & FRESH != 0 {
            let old = self.s.middle.swap(self.mine, Ordering::AcqRel);
            self.mine = old & INDEX;
            fresh = true;
        }
        // SAFETY: slot `mine` belongs to the reader (see `Shared`).
        (unsafe { *self.s.slots[usize::from(self.mine)].get() }, fresh)
    }

    /// The newest value only when it is new since the last call (copies nothing otherwise; for large values).
    pub fn fetch_fresh(&mut self) -> Option<T> {
        if self.s.middle.load(Ordering::Relaxed) & FRESH == 0 {
            return None;
        }
        let old = self.s.middle.swap(self.mine, Ordering::AcqRel);
        self.mine = old & INDEX;
        // SAFETY: slot `mine` belongs to the reader (see `Shared`).
        Some(unsafe { *self.s.slots[usize::from(self.mine)].get() })
    }
}

// SAFETY: a Writer/Reader is the single owner of its side; moving it to another thread moves that ownership.
unsafe impl<T: Send> Send for Writer<T> {}
// SAFETY: as for Writer.
unsafe impl<T: Send> Send for Reader<T> {}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reader_sees_the_latest_value_once() {
        let (mut w, mut r) = mailbox(0u32);
        assert_eq!(r.fetch(), (0, false));
        w.publish(1);
        w.publish(2);
        assert_eq!(r.fetch(), (2, true));
        assert_eq!(r.fetch(), (2, false));
        w.publish(3);
        assert_eq!(r.fetch(), (3, true));
    }

    #[test]
    fn concurrent_publish_and_fetch_never_tear() {
        let (mut w, mut r) = mailbox([0u64; 8]);
        let t = std::thread::spawn(move || {
            for i in 1..200_000u64 {
                w.publish([i; 8]);
            }
        });
        let mut last = 0;
        for _ in 0..200_000 {
            let (v, _) = r.fetch();
            assert!(v.iter().all(|&x| x == v[0]), "torn value");
            assert!(v[0] >= last);
            last = v[0];
        }
        t.join().unwrap();
    }
}
