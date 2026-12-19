//! The store's SQLite connections.
//!
//! By default every use of the store opens its own connection and closes it afterwards. In
//! single-connection mode (`cfg(single_connection)`, see build.rs) the store keeps one connection
//! and lends it out, because the web core's OPFS VFS allows one connection per database: an open
//! while the connection is lent to the same thread is a nested-connection error, never a second
//! connection, and an open from another thread (native tests only; the web has one thread) waits
//! for the connection to come back.

use std::ops::{Deref, DerefMut};
use std::path::{Path, PathBuf};
#[cfg(single_connection)]
use std::sync::{Condvar, Mutex, PoisonError};
#[cfg(single_connection)]
use std::thread::ThreadId;

use rusqlite::Connection;

use crate::persistence::StoreError;

/// Where the store's connections come from.
#[derive(Debug)]
pub(crate) struct Connections {
    path: PathBuf,
    /// The one connection, while it is not lent, and the thread it is lent to.
    #[cfg(single_connection)]
    slot: Mutex<Slot>,
    /// Signalled when the connection comes back.
    #[cfg(single_connection)]
    returned: Condvar,
}

#[cfg(single_connection)]
#[derive(Debug, Default)]
struct Slot {
    connection: Option<Connection>,
    lent_to: Option<ThreadId>,
}

impl Connections {
    pub(crate) fn new(path: PathBuf) -> Self {
        Self {
            path,
            #[cfg(single_connection)]
            slot: Mutex::default(),
            #[cfg(single_connection)]
            returned: Condvar::new(),
        }
    }

    /// A new connection, closed when the returned one is dropped.
    #[cfg(not(single_connection))]
    pub(crate) fn lend(&self) -> Result<Lent<'_>, StoreError> {
        Ok(Lent {
            connection: Some(open(&self.path)?),
            connections: self,
        })
    }

    /// The one connection, opened on first use and given back when the returned one is dropped.
    #[cfg(single_connection)]
    pub(crate) fn lend(&self) -> Result<Lent<'_>, StoreError> {
        let current = std::thread::current().id();
        let mut slot = self.slot.lock().unwrap_or_else(PoisonError::into_inner);
        while let Some(holder) = slot.lent_to {
            if holder == current {
                return Err(StoreError::nested_connection());
            }
            slot = self
                .returned
                .wait(slot)
                .unwrap_or_else(PoisonError::into_inner);
        }
        let connection = match slot.connection.take() {
            Some(connection) => connection,
            None => open(&self.path)?,
        };
        slot.lent_to = Some(current);
        Ok(Lent {
            connection: Some(connection),
            connections: self,
        })
    }

    #[cfg(not(single_connection))]
    fn give_back(&self, connection: Connection) {
        drop(connection);
    }

    #[cfg(single_connection)]
    fn give_back(&self, connection: Connection) {
        let mut slot = self.slot.lock().unwrap_or_else(PoisonError::into_inner);
        slot.connection = Some(connection);
        slot.lent_to = None;
        drop(slot);
        self.returned.notify_one();
    }
}

/// A connection lent by [`Connections::lend`], given back when dropped.
pub(crate) struct Lent<'a> {
    /// `Some` until dropped.
    connection: Option<Connection>,
    connections: &'a Connections,
}

impl Deref for Lent<'_> {
    type Target = Connection;

    fn deref(&self) -> &Connection {
        self.connection.as_ref().expect("lent until dropped")
    }
}

impl DerefMut for Lent<'_> {
    fn deref_mut(&mut self) -> &mut Connection {
        self.connection.as_mut().expect("lent until dropped")
    }
}

impl Drop for Lent<'_> {
    fn drop(&mut self) {
        if let Some(connection) = self.connection.take() {
            self.connections.give_back(connection);
        }
    }
}

fn open(path: &Path) -> Result<Connection, StoreError> {
    let connection = Connection::open(path).map_err(|_| StoreError)?;
    connection
        .busy_timeout(std::time::Duration::from_secs(5))
        .map_err(|_| StoreError)?;
    connection
        .pragma_update(None, "foreign_keys", "ON")
        .map_err(|_| StoreError)?;
    Ok(connection)
}
