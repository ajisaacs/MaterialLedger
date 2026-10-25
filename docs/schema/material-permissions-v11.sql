-- docs/schema/material-permissions-v11.sql
-- MaterialLedger — least-privilege grants for the `materialledger_app` login, OpenNest material
-- acceptance rules.
--
-- OpenNestAcceptanceRuleService reads rules for GET /api/stock/opennest and saves them by
-- replacing a rule's entries, so entries need DELETE. Deleting whole rules came later (material-permissions-v12.sql).
--
-- Run against the real `MaterialLedger` database only after the AddOpenNestAcceptanceRules EF
-- migration has been applied, using an account with GRANT rights. This is a manual administrative
-- step; the application never applies its own schema or permission changes. The GRANT statements
-- are idempotent.

USE MaterialLedger;
GO

GRANT SELECT, INSERT, UPDATE ON material.OpenNestAcceptanceRules TO materialledger_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON material.OpenNestAcceptanceEntries TO materialledger_app;
GO
