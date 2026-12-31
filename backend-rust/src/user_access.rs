//! Read-only service-access policy shared by OIDC code exchange and refresh.
//!
//! The user directory is the Passi database; registered OIDC clients remain in
//! the separate OpenIDC database. Production OIDC must be explicitly configured
//! with a least-privilege connection to the Passi database.

use crate::pg_pool::ReconnectingClient;

pub const ALL_SERVICE_IDS: [&str; 9] = [
    "passi",
    "mailer",
    "smarthome",
    "finance",
    "git",
    "secrets",
    "analytics",
    "rdc",
    "monitor",
];

pub const FINANCE_RESOURCE: &str = "https://finance.passi.cloud/mcp";
pub const MAILER_RESOURCE: &str = "https://mail.passi.cloud";
pub const GIT_RESOURCE: &str = "https://git.passi.cloud";
pub const SECRETS_RESOURCE: &str = "https://secrets.passi.cloud";
pub const ANALYTICS_RESOURCE: &str = "https://passi.cloud/analytics";
pub const RDC_RESOURCE: &str = "https://passi.cloud/rdc";
pub const MONITOR_RESOURCE: &str = "https://monitor.passi.cloud/mcp";

pub struct UserAccessPolicy {
    database: ReconnectingClient,
}

#[derive(Debug)]
pub struct UserAccessError;

impl UserAccessPolicy {
    pub async fn from_environment(
        contract_run: Option<&str>,
        required: bool,
    ) -> Result<Option<Self>, &'static str> {
        let configured = |name: &str| std::env::var(name).ok().filter(|value| !value.is_empty());
        match contract_run {
            Some(run) => {
                let connection = configured("PASSI_CONTRACT_USER_ACCESS_DATABASE_URL");
                let run_config = configured("PASSI_CONTRACT_USER_ACCESS_RUN_ID");
                match (connection, run_config) {
                    (None, None) if !required => Ok(None),
                    (Some(connection), Some(configured_run)) if configured_run == run => {
                        validate_contract_connection(&connection, run)?;
                        let (database, connection_task) =
                            crate::pg_pool::connect(&connection, tokio_postgres::NoTls)
                                .await
                                .map_err(|_| "Cannot connect to isolated user-access database")?;
                        tokio::spawn(async move {
                            let _ = connection_task.await;
                        });
                        Ok(Some(Self { database }))
                    }
                    _ => Err("User-access contract database requires a matching isolated run"),
                }
            }
            None => match configured("PASSI_USER_ACCESS_DATABASE_URL") {
                Some(connection) => Self::connect(&connection).await.map(Some),
                None if required => Err("User-access database configuration is required"),
                None => Ok(None),
            },
        }
    }

    pub async fn connect(connection: &str) -> Result<Self, &'static str> {
        let url = url::Url::parse(connection).map_err(|_| "Invalid user-access PostgreSQL URL")?;
        let database_name = url.path().trim_start_matches('/');
        if url.scheme() != "postgresql"
            || url.host_str().is_none_or(str::is_empty)
            || database_name.is_empty()
            || url.username().is_empty()
            || url.password().is_none_or(str::is_empty)
            || url.query().is_some()
            || url.fragment().is_some()
        {
            return Err("Invalid user-access PostgreSQL URL");
        }
        if url.username() == "passi_contract"
            || database_name.starts_with("passi_user_access_contract_")
        {
            return Err("User-access production config cannot use a synthetic database");
        }
        let (database, connection_task) =
            crate::pg_pool::connect(connection, tokio_postgres::NoTls)
                .await
                .map_err(|_| "Cannot connect to user-access database")?;
        tokio::spawn(async move {
            if connection_task.await.is_err() {
                eprintln!("User-access database connection closed with an error");
            }
        });
        Ok(Self { database })
    }

    /// Missing service rows default to enabled for `passi` and `finance`, and
    /// disabled for `mailer` and `smarthome`; missing accounts, ambiguous
    /// identity matches, unknown resources, or DB errors fail closed.
    pub async fn allows(
        &self,
        subject: &str,
        resource: Option<&str>,
    ) -> Result<bool, UserAccessError> {
        let Some(service) = service_id(resource) else {
            return Ok(false);
        };
        let default_enabled = default_service_enabled(service);
        let row = self
            .database
            .query_one(
                r#"SELECT COALESCE(COUNT(DISTINCT u."Id") = 1 AND BOOL_AND(
                    NOT COALESCE(a."IsSuspended", false)
                    AND COALESCE((SELECT i."IsConfirmed" FROM "Invitations" i
                        WHERE i."UserId"=u."Id" ORDER BY i."CreationTime" DESC, i."Id" DESC LIMIT 1), true)
                    AND COALESCE(g."IsEnabled", $3)
                ), false)
                FROM "Users" u
                LEFT JOIN "UserAccountAccess" a ON a."UserId"=u."Id"
                LEFT JOIN "UserServiceAccess" g ON g."UserId"=u."Id" AND g."ServiceId"=$2
                WHERE lower(u."EmailHash")=lower($1)"#,
                &[&subject, &service, &default_enabled],
            )
            .await
            .map_err(|_| UserAccessError)?;
        Ok(row.get(0))
    }
}

pub fn default_service_enabled(service: &str) -> bool {
    matches!(service, "passi" | "finance")
}

fn validate_contract_connection(connection: &str, run: &str) -> Result<(), &'static str> {
    let url =
        url::Url::parse(connection).map_err(|_| "Invalid isolated user-access PostgreSQL URL")?;
    let valid_run = run.len() == 32
        && run
            .bytes()
            .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte));
    let hex32 = |value: &str| {
        value.len() == 32
            && value
                .bytes()
                .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
    };
    if !valid_run
        || url.scheme() != "postgresql"
        || url.host_str() != Some("127.0.0.1")
        || !url.port().is_some_and(|port| port > 1024 && port != 5432)
        || url.path() != format!("/passi_user_access_contract_{run}")
        || url.username() != "passi_contract"
        || !url.password().is_some_and(hex32)
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("User-access contract database must be isolated and run-bound");
    }
    Ok(())
}

pub fn service_id(resource: Option<&str>) -> Option<&'static str> {
    match resource {
        None => Some("passi"),
        Some(FINANCE_RESOURCE) => Some("finance"),
        Some(MAILER_RESOURCE) => Some("mailer"),
        Some(GIT_RESOURCE) => Some("git"),
        Some(SECRETS_RESOURCE) => Some("secrets"),
        Some(ANALYTICS_RESOURCE) => Some("analytics"),
        Some(RDC_RESOURCE) => Some("rdc"),
        Some(MONITOR_RESOURCE) => Some("monitor"),
        // Passi's SmartHome API and BFF are part of the Passi application and
        // check UserServiceAccess directly rather than using a separate OIDC audience.
        _ => None,
    }
}

/// RFC 8707 resource binding: omission inherits the original grant, while a
/// request cannot add a resource that was not present on the code/token.
pub fn resource_matches(granted: Option<&str>, requested: Option<&str>) -> bool {
    requested.is_none() || granted == requested
}

#[cfg(test)]
mod tests {
    use super::{
        ANALYTICS_RESOURCE, FINANCE_RESOURCE, GIT_RESOURCE, MAILER_RESOURCE, MONITOR_RESOURCE,
        RDC_RESOURCE, SECRETS_RESOURCE, resource_matches, service_id, validate_contract_connection,
    };

    #[test]
    fn maps_only_supported_service_resources() {
        assert_eq!(service_id(None), Some("passi"));
        assert_eq!(service_id(Some(FINANCE_RESOURCE)), Some("finance"));
        assert_eq!(service_id(Some(MAILER_RESOURCE)), Some("mailer"));
        assert_eq!(service_id(Some(GIT_RESOURCE)), Some("git"));
        assert_eq!(service_id(Some(SECRETS_RESOURCE)), Some("secrets"));
        assert_eq!(service_id(Some(ANALYTICS_RESOURCE)), Some("analytics"));
        assert_eq!(service_id(Some(RDC_RESOURCE)), Some("rdc"));
        assert_eq!(service_id(Some(MONITOR_RESOURCE)), Some("monitor"));
        assert_eq!(service_id(Some("https://other.invalid")), None);
        assert_eq!(service_id(Some("https://mail.passi.cloud/")), None);
        assert_eq!(service_id(Some("https://git.passi.cloud/extra")), None);
        assert_eq!(
            service_id(Some("https://monitor.passi.cloud/mcp/extra")),
            None
        );
    }

    #[test]
    fn default_service_access_enables_only_legacy_passi_and_finance() {
        assert!(super::default_service_enabled("passi"));
        assert!(super::default_service_enabled("finance"));
        for disabled in [
            "mailer",
            "smarthome",
            "git",
            "secrets",
            "analytics",
            "rdc",
            "monitor",
            "unknown",
        ] {
            assert!(
                !super::default_service_enabled(disabled),
                "{disabled} must default to disabled"
            );
        }
    }

    #[test]
    fn resource_omission_inherits_but_never_upgrades_a_grant() {
        assert!(resource_matches(Some(FINANCE_RESOURCE), None));
        assert!(resource_matches(None, None));
        assert!(resource_matches(
            Some(FINANCE_RESOURCE),
            Some(FINANCE_RESOURCE)
        ));
        assert!(!resource_matches(None, Some(FINANCE_RESOURCE)));
        assert!(!resource_matches(
            Some(FINANCE_RESOURCE),
            Some(MAILER_RESOURCE)
        ));
    }

    #[test]
    fn synthetic_database_is_bound_to_loopback_run_and_nonstandard_port() {
        let run = "0123456789abcdef0123456789abcdef";
        let valid = format!(
            "postgresql://passi_contract:{}@127.0.0.1:15432/passi_user_access_contract_{run}",
            "a".repeat(32)
        );
        assert!(validate_contract_connection(&valid, run).is_ok());
        for invalid in [
            format!(
                "postgresql://passi_contract:{}@127.0.0.1:5432/passi_user_access_contract_{run}",
                "a".repeat(32)
            ),
            format!(
                "postgresql://passi_contract:{}@localhost:15432/passi_user_access_contract_{run}",
                "a".repeat(32)
            ),
            format!(
                "postgresql://passi_contract:{}@127.0.0.1:15432/passi_user_access_contract_other",
                "a".repeat(32)
            ),
            format!(
                "postgresql://passi_contract:{}@127.0.0.1:15432/passi_user_access_contract_{run}?sslmode=disable",
                "a".repeat(32)
            ),
        ] {
            assert!(validate_contract_connection(&invalid, run).is_err());
        }
    }

    #[tokio::test]
    async fn database_policy_checks_confirmation_suspension_and_service_overrides() {
        let Some(run) = std::env::var("PASSI_CONTRACT_USER_ACCESS_RUN_ID")
            .ok()
            .filter(|value| !value.is_empty())
        else {
            return;
        };
        let policy = super::UserAccessPolicy::from_environment(Some(&run), true)
            .await
            .expect("isolated policy DB must connect")
            .expect("policy DB is required by this test");
        let now = chrono::Utc::now();
        for (id, email) in [
            (1_i64, "legacy@example.test"),
            (2, "mailer-disabled@example.test"),
            (3, "suspended@example.test"),
            (4, "pending@example.test"),
            (5, "confirmed-latest@example.test"),
        ] {
            policy
                .database
                .execute(
                    r#"INSERT INTO "Users" ("Id","EmailHash") VALUES ($1,$2)"#,
                    &[&id, &email],
                )
                .await
                .expect("fixture insert must succeed in the isolated contract DB");
        }
        policy
            .database
            .execute(
                r#"INSERT INTO "UserServiceAccess" ("UserId","ServiceId","IsEnabled") VALUES (2,'mailer',false),(3,'mailer',true)"#,
                &[],
            )
            .await
            .unwrap();
        policy
            .database
            .execute(
                r#"INSERT INTO "UserAccountAccess" ("UserId","IsSuspended") VALUES (3,true)"#,
                &[],
            )
            .await
            .unwrap();
        policy
            .database
            .execute(
                r#"INSERT INTO "Invitations" ("UserId","IsConfirmed","CreationTime") VALUES (4,false,$1)"#,
                &[&now],
            )
            .await
            .unwrap();
        policy
            .database
            .execute(
                r#"INSERT INTO "Invitations" ("UserId","IsConfirmed","CreationTime") VALUES (5,false,$1),(5,true,$1)"#,
                &[&now],
            )
            .await
            .unwrap();

        assert!(policy.allows("LEGACY@example.test", None).await.unwrap());
        assert!(
            policy
                .allows("legacy@example.test", Some(FINANCE_RESOURCE))
                .await
                .unwrap()
        );
        assert!(
            !policy
                .allows("legacy@example.test", Some(MAILER_RESOURCE))
                .await
                .unwrap()
        );
        assert!(
            !policy
                .allows("mailer-disabled@example.test", Some(MAILER_RESOURCE))
                .await
                .unwrap()
        );
        assert!(
            !policy
                .allows("suspended@example.test", Some(MAILER_RESOURCE))
                .await
                .unwrap()
        );
        assert!(!policy.allows("pending@example.test", None).await.unwrap());
        assert!(
            policy
                .allows("confirmed-latest@example.test", None)
                .await
                .unwrap()
        );
        assert!(!policy.allows("missing@example.test", None).await.unwrap());
        assert!(
            !policy
                .allows("legacy@example.test", Some("https://unknown.example"))
                .await
                .unwrap()
        );
    }
}
