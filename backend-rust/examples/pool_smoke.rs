use passi_backend::observability;

#[allow(dead_code)]
#[path = "../src/pg_pool.rs"]
mod pg_pool;

use std::{collections::HashSet, sync::Arc};

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let url = std::env::args()
        .nth(1)
        .ok_or("usage: pool_smoke <postgres-url> [size]")?;
    let size = std::env::args()
        .nth(2)
        .unwrap_or_else(|| "3".into())
        .parse::<usize>()?;
    let pool = Arc::new(
        pg_pool::DbPool::connect(&url, size)
            .await
            .map_err(|error| error.to_string())?,
    );
    let mut tasks = Vec::new();
    for _ in 0..size {
        let pool = Arc::clone(&pool);
        tasks.push(tokio::spawn(async move {
            let guard = pool.lock().await;
            let row = guard
                .query_one("SELECT pg_backend_pid()", &[])
                .await
                .map_err(std::io::Error::other)?;
            Ok::<i32, std::io::Error>(row.get(0))
        }));
    }
    let mut pids = HashSet::new();
    for task in tasks {
        pids.insert(task.await??);
    }
    if pids.len() != size {
        return Err(format!("expected {size} distinct backends, got {pids:?}").into());
    }
    let mut ordered: Vec<i32> = pids.into_iter().collect();
    ordered.sort_unstable();
    println!("POOL_OK {:?}", ordered);
    Ok(())
}
