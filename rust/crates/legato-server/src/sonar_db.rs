//! Reads SteelSeries Sonar's `configs` table (BEHAVIOUR.md 9). The original is never opened: the file and its -wal/-shm
//! journal are copied to a private temp folder, the copy is opened read-only, and the folder is deleted afterwards.

use crate::problem::{ApiError, ApiResult};
use rusqlite::{Connection, OpenFlags};
use std::path::{Path, PathBuf};

pub struct Row {
    pub id: String,
    pub name: String,
    pub role: i64,
    pub data: String,
    pub is_preset: bool,
}

/// `C:\ProgramData\SteelSeries\GG\apps\sonar\db\database.db`.
pub fn default_path() -> PathBuf {
    let base = std::env::var_os("ProgramData").map(PathBuf::from).unwrap_or_else(|| PathBuf::from(r"C:\ProgramData"));
    base.join("SteelSeries").join("GG").join("apps").join("sonar").join("db").join("database.db")
}

struct TempDir(PathBuf);

impl Drop for TempDir {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

/// Missing file: 404 not_found. Unreadable: 409 conflict.
pub fn read_configs(db: &Path) -> ApiResult<Vec<Row>> {
    if !db.is_file() {
        return Err(ApiError::not_found("SteelSeries Sonar database not found."));
    }
    let dir = TempDir(std::env::temp_dir().join(format!("audiomixer-sonar-{}", legato_core::random_hex(32))));
    let conflict = |e: String| ApiError::conflict(format!("Could not read the Sonar database: {e}"));
    std::fs::create_dir_all(&dir.0).map_err(|e| conflict(e.to_string()))?;
    let copy = dir.0.join("database.db");
    std::fs::copy(db, &copy).map_err(|e| conflict(e.to_string()))?;
    for suffix in ["-wal", "-shm"] {
        let mut src = db.as_os_str().to_os_string();
        src.push(suffix);
        let src = PathBuf::from(src);
        if src.is_file() {
            let mut dst = copy.as_os_str().to_os_string();
            dst.push(suffix);
            std::fs::copy(&src, PathBuf::from(dst)).map_err(|e| conflict(e.to_string()))?;
        }
    }
    let rows = (|| -> rusqlite::Result<Vec<Row>> {
        let conn = Connection::open_with_flags(&copy, OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NO_MUTEX)?;
        let mut stmt = conn.prepare("SELECT id, name, vad, data, is_preset FROM configs ORDER BY vad, is_preset, name")?;
        let it = stmt.query_map([], |r| {
            Ok(Row { id: r.get(0)?, name: r.get(1)?, role: r.get(2)?, data: r.get(3)?, is_preset: r.get::<_, i64>(4)? != 0 })
        })?;
        it.collect()
    })();
    rows.map_err(|e| conflict(e.to_string()))
}
