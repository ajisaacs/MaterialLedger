-- docs/schema/material-permissions-v13.sql
-- MaterialLedger — least-privilege grants for the `materialledger_app` login, vendor contacts.
--
-- The vendor list and details pages read contacts; the add vendor dialog and the details page add
-- them; the details page edits and removes them (VendorService), so all four rights are needed.
--
-- Run against the real `MaterialLedger` database after material-permissions-v12.sql and only after
-- the AddVendorContacts EF migration has been applied, using an account with GRANT rights. Run both
-- before starting the build that has vendor contacts: without them its vendor pages fail. This is a
-- manual administrative step; the application never applies its own schema or permission changes. The
-- GRANT statement is idempotent.

USE MaterialLedger;
GO

GRANT SELECT, INSERT, UPDATE, DELETE ON material.VendorContacts TO materialledger_app;
GO
