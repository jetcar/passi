-- Speeds up /passiapi/api/Admin/Users filtering by status and sorting by email / last session.
CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Sessions_UserId_CreationTime"
    ON "Sessions" ("UserId", "CreationTime" DESC, "Guid" DESC);

CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Invitations_UserId_CreationTime"
    ON "Invitations" ("UserId", "CreationTime" DESC, "Id" DESC);

CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_Users_Lower_EmailHash"
    ON "Users" (lower("EmailHash"));
