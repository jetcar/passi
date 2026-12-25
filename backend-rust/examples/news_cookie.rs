#[allow(dead_code)]
#[path = "../src/os_rng.rs"]
mod os_rng;

#[allow(dead_code)]
#[path = "../src/admin_cookie.rs"]
mod admin_cookie;

use chrono::Utc;
use std::collections::BTreeMap;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let path = std::env::args()
        .nth(1)
        .ok_or("usage: news_cookie <key.xml>")?;
    let xml = std::fs::read_to_string(path)?;
    let keys = admin_cookie::AdminCookieKeys::from_database_records(&[xml], Utc::now())
        .map_err(|error| error.to_string())?;
    let claims = vec![
        (
            "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier".to_owned(),
            "user-1".to_owned(),
        ),
        (
            "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name".to_owned(),
            "Admin".to_owned(),
        ),
        (
            "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress".to_owned(),
            "admin@example.test".to_owned(),
        ),
    ];
    let cookie = keys
        .issue_web_cookie(claims, BTreeMap::new())
        .ok_or("cookie issue failed")?;
    println!("{cookie}");
    Ok(())
}
