BEGIN;

-- Expand allowed ServiceId values to cover all passi.cloud services and preserve
-- access for existing Passi administrators.
ALTER TABLE "UserServiceAccess"
    DROP CONSTRAINT IF EXISTS "CK_UserServiceAccess_ServiceId",
    ADD CONSTRAINT "CK_UserServiceAccess_ServiceId"
        CHECK ("ServiceId" IN ('passi', 'mailer', 'smarthome', 'finance', 'git', 'secrets', 'analytics', 'rdc', 'monitor'));

ALTER TABLE "UserAccessAudit"
    DROP CONSTRAINT IF EXISTS "CK_UserAccessAudit_ServiceId",
    ADD CONSTRAINT "CK_UserAccessAudit_ServiceId"
        CHECK (("ChangeType" = 'status' AND "ServiceId" IS NULL)
            OR ("ChangeType" = 'service' AND "ServiceId" IN ('passi', 'mailer', 'smarthome', 'finance', 'git', 'secrets', 'analytics', 'rdc', 'monitor')));

INSERT INTO "UserServiceAccess" ("UserId", "ServiceId", "IsEnabled", "ModifiedAt", "ModifiedBy")
SELECT u."Id", s.service_id, true, now(), 'system:migration'
FROM "Users" u
JOIN "Admins" a ON lower(a."Email") = lower(u."EmailHash")
CROSS JOIN (VALUES ('git'), ('secrets'), ('analytics'), ('rdc'), ('monitor')) AS s(service_id)
ON CONFLICT ("UserId", "ServiceId") DO NOTHING;

COMMIT;
