//! Automatic, production-safe PostgreSQL schema and index migration runner.
//!
//! Coordinates concurrent startups via a session-level PostgreSQL advisory lock,
//! tracks applied migrations in `"RustSchemaMigrations"`, executes transactional
//! DDL atomically, and runs `CREATE INDEX CONCURRENTLY` migrations statement by
//! statement outside a transaction with automatic `INVALID`-index recovery.

use serde_json::json;
use sha2::{Digest, Sha256};
use std::{
    collections::HashMap,
    time::{Duration, Instant},
};
use tokio_postgres::{Client, Config, NoTls};

/// Session-level advisory lock key ("PASSI_MG" in ASCII).
const MIGRATION_LOCK_KEY: i64 = 0x5041_5353_495F_4D47;
const CONNECT_TIMEOUT: Duration = Duration::from_secs(10);

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ExecutionMode {
    Transactional,
    NonTransactional,
}

#[derive(Clone, Copy, Debug)]
pub struct Migration {
    pub id: &'static str,
    pub mode: ExecutionMode,
    pub sql: &'static str,
}

pub const MIGRATIONS: &[Migration] = &[
    Migration {
        id: "20261211_user_service_access",
        mode: ExecutionMode::Transactional,
        sql: include_str!("../migrations/20261211_user_service_access.sql"),
    },
    Migration {
        id: "20261214_admin_users_indexes",
        mode: ExecutionMode::NonTransactional,
        sql: include_str!("../migrations/20261214_admin_users_indexes.sql"),
    },
    Migration {
        id: "20261231_admin_users_pagination_indexes",
        mode: ExecutionMode::NonTransactional,
        sql: include_str!("../migrations/20261231_admin_users_pagination_indexes.sql"),
    },
    Migration {
        id: "20261231_expand_user_service_access",
        mode: ExecutionMode::Transactional,
        sql: include_str!("../migrations/20261231_expand_user_service_access.sql"),
    },
];

/// Connects to PostgreSQL on a dedicated connection and applies all pending migrations.
pub async fn run_for_url(postgres_url: &str) -> Result<usize, String> {
    let config: Config = postgres_url
        .parse()
        .map_err(|err| format!("invalid PostgreSQL URL: {err}"))?;
    let (mut client, connection) = tokio::time::timeout(CONNECT_TIMEOUT, config.connect(NoTls))
        .await
        .map_err(|_| "timed out connecting to PostgreSQL for migrations".to_owned())?
        .map_err(|err| format!("failed to connect to PostgreSQL for migrations: {err}"))?;
    tokio::spawn(async move {
        if let Err(err) = connection.await {
            crate::observability::event_warning(
                "db_migration_connection_error",
                json!({"error": err.to_string()}),
            );
        }
    });
    run_with_client(&mut client).await
}

/// Applies all pending migrations using an existing PostgreSQL client under an advisory lock.
pub async fn run_with_client(client: &mut Client) -> Result<usize, String> {
    client
        .execute("SELECT pg_advisory_lock($1)", &[&MIGRATION_LOCK_KEY])
        .await
        .map_err(|err| format!("failed to acquire migration advisory lock: {err}"))?;

    let result = apply_all(client).await;
    let _ = client
        .execute("SELECT pg_advisory_unlock($1)", &[&MIGRATION_LOCK_KEY])
        .await;
    result
}

async fn apply_all(client: &mut Client) -> Result<usize, String> {
    client
        .execute(
            r#"CREATE TABLE IF NOT EXISTS "RustSchemaMigrations" (
                "Id" text PRIMARY KEY,
                "Checksum" text NOT NULL,
                "AppliedAt" timestamp with time zone NOT NULL DEFAULT now()
            )"#,
            &[],
        )
        .await
        .map_err(|err| format!("failed to ensure RustSchemaMigrations table: {err}"))?;

    let rows = client
        .query(
            r#"SELECT "Id", "Checksum" FROM "RustSchemaMigrations""#,
            &[],
        )
        .await
        .map_err(|err| format!("failed to read RustSchemaMigrations: {err}"))?;
    let existing: HashMap<String, String> = rows
        .into_iter()
        .map(|row| (row.get::<_, String>(0), row.get::<_, String>(1)))
        .collect();

    let mut applied = 0usize;
    for migration in MIGRATIONS {
        let checksum = checksum_hex(migration.sql);
        if let Some(stored) = existing.get(migration.id) {
            if stored != &checksum {
                crate::observability::event_warning(
                    "db_migration_checksum_mismatch",
                    json!({"id": migration.id}),
                );
            }
            continue;
        }

        let started = Instant::now();
        let statements = split_sql_statements(migration.sql);
        match migration.mode {
            ExecutionMode::Transactional => {
                let tx = client
                    .transaction()
                    .await
                    .map_err(|err| format!("migration {} begin failed: {err}", migration.id))?;
                for stmt in statements
                    .into_iter()
                    .filter(|stmt| !is_transaction_control(stmt))
                {
                    tx.execute(&stmt, &[]).await.map_err(|err| {
                        format!("migration {} statement failed: {err}", migration.id)
                    })?;
                }
                tx.execute(
                    r#"INSERT INTO "RustSchemaMigrations" ("Id", "Checksum") VALUES ($1, $2)"#,
                    &[&migration.id, &checksum],
                )
                .await
                .map_err(|err| format!("migration {} record failed: {err}", migration.id))?;
                tx.commit()
                    .await
                    .map_err(|err| format!("migration {} commit failed: {err}", migration.id))?;
            }
            ExecutionMode::NonTransactional => {
                for stmt in statements {
                    if let Some(index_name) = concurrent_index_name(&stmt) {
                        drop_invalid_index_if_present(client, migration.id, &index_name).await?;
                    }
                    client.execute(&stmt, &[]).await.map_err(|err| {
                        format!("migration {} statement failed: {err}", migration.id)
                    })?;
                }
                client
                    .execute(
                        r#"INSERT INTO "RustSchemaMigrations" ("Id", "Checksum") VALUES ($1, $2)"#,
                        &[&migration.id, &checksum],
                    )
                    .await
                    .map_err(|err| format!("migration {} record failed: {err}", migration.id))?;
            }
        }

        crate::observability::event(
            "db_migration_applied",
            json!({
                "id": migration.id,
                "duration_ms": started.elapsed().as_millis() as u64,
            }),
        );
        applied += 1;
    }

    Ok(applied)
}

async fn drop_invalid_index_if_present(
    client: &Client,
    migration_id: &str,
    index_name: &str,
) -> Result<(), String> {
    let invalid = client
        .query_one(
            r#"SELECT EXISTS (
                SELECT 1
                FROM pg_class c
                JOIN pg_index i ON i.indexrelid = c.oid
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = current_schema()
                  AND c.relname = $1
                  AND NOT i.indisvalid
            )"#,
            &[&index_name],
        )
        .await
        .map_err(|err| {
            format!("migration {migration_id} invalid-index check for {index_name} failed: {err}")
        })?
        .get::<_, bool>(0);

    if invalid {
        crate::observability::event_warning(
            "db_migration_dropping_invalid_index",
            json!({"id": migration_id, "index": index_name}),
        );
        let escaped = index_name.replace('"', "\"\"");
        let drop_sql = format!(r#"DROP INDEX CONCURRENTLY IF EXISTS "{escaped}""#);
        client.execute(&drop_sql, &[]).await.map_err(|err| {
            format!("migration {migration_id} drop invalid index {index_name} failed: {err}")
        })?;
    }
    Ok(())
}

fn checksum_hex(sql: &str) -> String {
    let digest = Sha256::digest(sql.as_bytes());
    let mut out = String::with_capacity(digest.len() * 2);
    for byte in digest {
        use std::fmt::Write as _;
        let _ = write!(&mut out, "{byte:02x}");
    }
    out
}

fn is_transaction_control(stmt: &str) -> bool {
    let normalized = stmt
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .to_ascii_lowercase();
    matches!(
        normalized.as_str(),
        "begin" | "begin transaction" | "start transaction" | "commit" | "commit transaction"
    )
}

/// Splits a PostgreSQL script into individual statements, respecting line/block
/// comments, single-quoted strings, double-quoted identifiers, and dollar quotes.
fn split_sql_statements(sql: &str) -> Vec<String> {
    let bytes = sql.as_bytes();
    let len = bytes.len();
    let mut statements = Vec::new();
    let mut current = String::new();
    let mut i = 0usize;

    while i < len {
        // Line comment: -- ...\n
        if bytes[i] == b'-' && i + 1 < len && bytes[i + 1] == b'-' {
            i += 2;
            while i < len && bytes[i] != b'\n' {
                i += 1;
            }
            if !current.is_empty() && !current.ends_with('\n') {
                current.push('\n');
            }
            continue;
        }

        // Block comment: /* ... */ (supports nesting)
        if bytes[i] == b'/' && i + 1 < len && bytes[i + 1] == b'*' {
            let mut depth = 1usize;
            i += 2;
            while i < len && depth > 0 {
                if bytes[i] == b'/' && i + 1 < len && bytes[i + 1] == b'*' {
                    depth += 1;
                    i += 2;
                } else if bytes[i] == b'*' && i + 1 < len && bytes[i + 1] == b'/' {
                    depth -= 1;
                    i += 2;
                } else {
                    i += 1;
                }
            }
            if !current.is_empty() && !current.ends_with(' ') {
                current.push(' ');
            }
            continue;
        }

        // Single-quoted string literal: '...' with '' escape
        if bytes[i] == b'\'' {
            let start = i;
            i += 1;
            while i < len {
                if bytes[i] == b'\'' {
                    i += 1;
                    if i < len && bytes[i] == b'\'' {
                        i += 1;
                    } else {
                        break;
                    }
                } else {
                    i += 1;
                }
            }
            current.push_str(&sql[start..i]);
            continue;
        }

        // Double-quoted identifier: "..." with "" escape
        if bytes[i] == b'"' {
            let start = i;
            i += 1;
            while i < len {
                if bytes[i] == b'"' {
                    i += 1;
                    if i < len && bytes[i] == b'"' {
                        i += 1;
                    } else {
                        break;
                    }
                } else {
                    i += 1;
                }
            }
            current.push_str(&sql[start..i]);
            continue;
        }

        // Dollar-quoted string: $tag$...$tag$
        if bytes[i] == b'$'
            && let Some(tag_len) = parse_dollar_tag(&bytes[i..])
        {
            let tag = &bytes[i..i + tag_len];
            let start = i;
            i += tag_len;
            while i < len {
                if bytes[i..].starts_with(tag) {
                    i += tag_len;
                    break;
                }
                i += 1;
            }
            current.push_str(&sql[start..i]);
            continue;
        }

        // Statement terminator
        if bytes[i] == b';' {
            let trimmed = current.trim();
            if !trimmed.is_empty() {
                statements.push(trimmed.to_owned());
            }
            current.clear();
            i += 1;
            continue;
        }

        let ch = sql[i..].chars().next().expect("valid UTF-8 char");
        current.push(ch);
        i += ch.len_utf8();
    }

    let trimmed = current.trim();
    if !trimmed.is_empty() {
        statements.push(trimmed.to_owned());
    }
    statements
}

fn parse_dollar_tag(bytes: &[u8]) -> Option<usize> {
    if bytes.first() != Some(&b'$') {
        return None;
    }
    if bytes.get(1) == Some(&b'$') {
        return Some(2);
    }
    let first = *bytes.get(1)?;
    if !(first.is_ascii_alphabetic() || first == b'_') {
        return None;
    }
    let mut idx = 2usize;
    while idx < bytes.len() {
        let b = bytes[idx];
        if b == b'$' {
            return Some(idx + 1);
        }
        if !(b.is_ascii_alphanumeric() || b == b'_') {
            return None;
        }
        idx += 1;
    }
    None
}

/// Extracts the index name from a `CREATE [UNIQUE] INDEX CONCURRENTLY [IF NOT EXISTS] "<name>"`
/// statement so the runner can drop any pre-existing `INVALID` index before retrying.
fn concurrent_index_name(stmt: &str) -> Option<String> {
    let mut rest = stmt.trim_start();
    rest = strip_keyword(rest, "create")?;
    if let Some(after_unique) = strip_keyword(rest, "unique") {
        rest = after_unique;
    }
    rest = strip_keyword(rest, "index")?;
    rest = strip_keyword(rest, "concurrently")?;
    if let Some(after_if) = strip_keyword(rest, "if") {
        let after_not = strip_keyword(after_if, "not")?;
        rest = strip_keyword(after_not, "exists")?;
    }
    let rest = rest.trim_start();
    if let Some(quoted) = rest.strip_prefix('"') {
        let mut name = String::new();
        let mut chars = quoted.chars().peekable();
        while let Some(ch) = chars.next() {
            if ch == '"' {
                if chars.peek() == Some(&'"') {
                    chars.next();
                    name.push('"');
                } else {
                    return (!name.is_empty()).then_some(name);
                }
            } else {
                name.push(ch);
            }
        }
        None
    } else {
        let ident: String = rest
            .chars()
            .take_while(|c| c.is_ascii_alphanumeric() || *c == '_')
            .collect();
        (!ident.is_empty()).then_some(ident.to_ascii_lowercase())
    }
}

fn strip_keyword<'a>(input: &'a str, keyword: &str) -> Option<&'a str> {
    let trimmed = input.trim_start();
    if trimmed.len() < keyword.len() {
        return None;
    }
    let (head, tail) = trimmed.split_at(keyword.len());
    if !head.eq_ignore_ascii_case(keyword) {
        return None;
    }
    match tail.chars().next() {
        Some(ch) if ch.is_whitespace() => Some(tail),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::{
        ExecutionMode, MIGRATIONS, checksum_hex, concurrent_index_name, is_transaction_control,
        split_sql_statements,
    };
    use std::collections::HashSet;

    #[test]
    fn registry_is_sorted_unique_and_non_empty() {
        assert!(!MIGRATIONS.is_empty());
        let mut seen = HashSet::new();
        for pair in MIGRATIONS.windows(2) {
            assert!(
                pair[0].id < pair[1].id,
                "migrations must be strictly ascending: {} >= {}",
                pair[0].id,
                pair[1].id
            );
        }
        for migration in MIGRATIONS {
            assert!(seen.insert(migration.id), "duplicate id {}", migration.id);
            let statements = split_sql_statements(migration.sql);
            assert!(
                !statements.is_empty(),
                "migration {} has no SQL statements",
                migration.id
            );
            assert_eq!(checksum_hex(migration.sql).len(), 64);
        }
    }

    #[test]
    fn embedded_migrations_match_expected_modes_and_statements() {
        let access = MIGRATIONS
            .iter()
            .find(|m| m.id == "20261211_user_service_access")
            .expect("user_service_access migration");
        assert_eq!(access.mode, ExecutionMode::Transactional);
        let ddl: Vec<_> = split_sql_statements(access.sql)
            .into_iter()
            .filter(|s| !is_transaction_control(s))
            .collect();
        assert_eq!(ddl.len(), 4);
        assert!(ddl[0].starts_with("CREATE TABLE IF NOT EXISTS \"UserAccountAccess\""));
        assert!(ddl[1].starts_with("CREATE TABLE IF NOT EXISTS \"UserServiceAccess\""));
        assert!(ddl[2].starts_with("CREATE TABLE IF NOT EXISTS \"UserAccessAudit\""));
        assert!(
            ddl[3]
                .starts_with("CREATE INDEX IF NOT EXISTS \"IX_UserAccessAudit_UserId_CreatedAt\"")
        );

        let indexes_20261214 = MIGRATIONS
            .iter()
            .find(|m| m.id == "20261214_admin_users_indexes")
            .expect("admin_users_indexes migration");
        assert_eq!(indexes_20261214.mode, ExecutionMode::NonTransactional);
        let stmts_20261214 = split_sql_statements(indexes_20261214.sql);
        assert_eq!(stmts_20261214.len(), 3);
        let names_20261214: Vec<_> = stmts_20261214
            .iter()
            .map(|s| {
                assert!(!is_transaction_control(s));
                concurrent_index_name(s).expect("CONCURRENTLY index name")
            })
            .collect();
        assert_eq!(
            names_20261214,
            vec![
                "IX_Sessions_UserId_CreationTime",
                "IX_Invitations_UserId_CreationTime",
                "IX_Users_Lower_EmailHash",
            ]
        );

        let indexes_20261231 = MIGRATIONS
            .iter()
            .find(|m| m.id == "20261231_admin_users_pagination_indexes")
            .expect("admin_users_pagination_indexes migration");
        assert_eq!(indexes_20261231.mode, ExecutionMode::NonTransactional);
        let stmts_20261231 = split_sql_statements(indexes_20261231.sql);
        assert_eq!(stmts_20261231.len(), 4);
        let names_20261231: Vec<_> = stmts_20261231
            .iter()
            .map(|s| {
                assert!(!is_transaction_control(s));
                concurrent_index_name(s).expect("CONCURRENTLY index name")
            })
            .collect();
        assert_eq!(
            names_20261231,
            vec![
                "IX_Users_CreationTime_Id",
                "IX_Users_Lower_EmailHash_Id",
                "IX_UserAccountAccess_Suspended",
                "IX_Invitations_Unconfirmed_UserId",
            ]
        );

        let expand = MIGRATIONS
            .iter()
            .find(|m| m.id == "20261231_expand_user_service_access")
            .expect("expand_user_service_access migration");
        assert_eq!(expand.mode, ExecutionMode::Transactional);
        let expand_stmts: Vec<_> = split_sql_statements(expand.sql)
            .into_iter()
            .filter(|s| !is_transaction_control(s))
            .collect();
        assert_eq!(expand_stmts.len(), 3);
        assert!(expand_stmts[0].starts_with("ALTER TABLE \"UserServiceAccess\""));
        assert!(expand_stmts[1].starts_with("ALTER TABLE \"UserAccessAudit\""));
        assert!(expand_stmts[2].starts_with("INSERT INTO \"UserServiceAccess\""));
    }

    #[test]
    fn splitter_preserves_semicolons_in_strings_comments_and_dollar_quotes() {
        let sql = r#"
            -- comment with ; semicolon
            CREATE TABLE "a;b" (x text DEFAULT 'foo;bar''baz');
            /* block /* nested ; */ comment ; */
            DO $$ BEGIN PERFORM 1; PERFORM 2; END $$;
            SELECT $tag$hello;world$tag$;
        "#;
        let statements = split_sql_statements(sql);
        assert_eq!(statements.len(), 3);
        assert_eq!(
            statements[0],
            r#"CREATE TABLE "a;b" (x text DEFAULT 'foo;bar''baz')"#
        );
        assert_eq!(statements[1], "DO $$ BEGIN PERFORM 1; PERFORM 2; END $$");
        assert_eq!(statements[2], "SELECT $tag$hello;world$tag$");
    }

    #[test]
    fn concurrent_index_name_parses_variants() {
        assert_eq!(
            concurrent_index_name(
                r#"CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS "IX_Test" ON "Users" ("Id")"#
            ),
            Some("IX_Test".to_owned())
        );
        assert_eq!(
            concurrent_index_name(
                "create\n  index\tconcurrently\n  if not exists\n  \"IX_MultiLine\"\n  on \"Users\" (\"Id\")"
            ),
            Some("IX_MultiLine".to_owned())
        );
        assert_eq!(
            concurrent_index_name(r#"CREATE INDEX IF NOT EXISTS "IX_Blocking" ON "Users" ("Id")"#),
            None
        );
        assert_eq!(
            concurrent_index_name(r#"CREATE TABLE IF NOT EXISTS "Foo" ("Id" int)"#),
            None
        );
    }
}
