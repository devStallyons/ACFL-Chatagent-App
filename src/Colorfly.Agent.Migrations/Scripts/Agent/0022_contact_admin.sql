-- Contacts as E14 maintains them (section 3.8, section 6, section 8.2): a deleted contact keeps
-- its row with status Deleted and loses its address ciphertext; the verification keeps its
-- evidence and who recorded it. The E10 states Active and Inactive stay; E14 derives
-- Unverified, Active, OptedOut and Disabled from them and from the verified and opt-in times.
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_contact_status' AND parent_object_id = OBJECT_ID(N'app.contact')
    AND definition NOT LIKE N'%Deleted%')
    ALTER TABLE app.contact DROP CONSTRAINT CK_contact_status;
GO

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_contact_status' AND parent_object_id = OBJECT_ID(N'app.contact'))
    ALTER TABLE app.contact ADD CONSTRAINT CK_contact_status CHECK (status IN ('Active', 'Inactive', 'Deleted'));
GO

ALTER TABLE app.contact ALTER COLUMN address_enc varbinary(512) NULL;
GO

IF COL_LENGTH(N'app.contact', N'verify_evidence') IS NULL
    ALTER TABLE app.contact ADD verify_evidence nvarchar(500) NULL, verified_by nvarchar(128) NULL, deleted_at datetime2(3) NULL;
GO
