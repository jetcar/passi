-- Speeds up /passiapi/api/Admin/Users two-phase pagination and status filtering.
-- Apply together with 20261214_admin_users_indexes.sql.
CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Users_CreationTime_Id"
    ON "Users" ("CreationTime" DESC, "Id" DESC);

CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Users_Lower_EmailHash_Id"
    ON "Users" (lower("EmailHash"), "Id");

CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_UserAccountAccess_Suspended"
    ON "UserAccountAccess" ("UserId")
    WHERE "IsSuspended" IS TRUE;

CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Invitations_Unconfirmed_UserId"
    ON "Invitations" ("UserId")
    WHERE "IsConfirmed" IS FALSE;
