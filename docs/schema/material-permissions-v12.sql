-- docs/schema/material-permissions-v12.sql
-- MaterialLedger — least-privilege grants for the `materialledger_app` login, deleting OpenNest
-- material acceptance rules.
--
-- The OpenNest material rules page deletes a whole rule (OpenNestAcceptanceRuleService.DeleteAsync),
-- so rules now need DELETE as well; v11 granted it on entries only. No schema change.
--
-- Run against the real `MaterialLedger` database after material-permissions-v11.sql, using an
-- account with GRANT rights. This is a manual administrative step; the application never applies
-- its own schema or permission changes. The GRANT statement is idempotent.

USE MaterialLedger;
GO

GRANT DELETE ON material.OpenNestAcceptanceRules TO materialledger_app;
GO
