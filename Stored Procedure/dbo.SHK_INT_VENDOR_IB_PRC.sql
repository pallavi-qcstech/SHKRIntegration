USE [PMWeb]
GO

/****** Object:  StoredProcedure [dbo].[SHK_INT_VENDOR_IB_PRC]    Script Date: 12/2/2026 6:43:10 AM ******/
SET ANSI_NULLS ON
GO

SET QUOTED_IDENTIFIER ON
GO





CREATE PROC [dbo].[SHK_INT_VENDOR_IB_PRC]
AS
SET NOCOUNT ON
SET XACT_ABORT ON

BEGIN
    DECLARE @ErrorDesc   VARCHAR(MAX) = '';
    DECLARE @ErrorStatus INT = 0;

    DECLARE @Now         DATETIME2 = GETDATE();

    BEGIN TRY

        DELETE a FROM dbo.xx_vendor_stg_tbl_ib a
        WHERE a.ProcessStatus = 'E'
          AND EXISTS (SELECT 1 FROM dbo.xx_vendor_stg_tbl_ib x WHERE x.ProcessStatus = 'N' AND x.VendorID = a.VendorID AND ISNULL(x.PartnerType, '') = ISNULL(a.PartnerType, ''));

        DELETE a FROM dbo.xx_vendor_address_stg_tbl_ib a
        WHERE a.ProcessStatus = 'E'
          AND EXISTS (SELECT 1 FROM dbo.xx_vendor_address_stg_tbl_ib x WHERE x.ProcessStatus = 'N' AND x.VendorID = a.VendorID AND ISNULL(x.PartnerType, '') = ISNULL(a.PartnerType, '') AND x.AddressId = a.AddressId);

        DELETE a FROM dbo.xx_vendor_contacts_stg_tbl_ib a
        WHERE a.ProcessStatus = 'E'
          AND EXISTS (SELECT 1 FROM dbo.xx_vendor_contacts_stg_tbl_ib x WHERE x.ProcessStatus = 'N' AND x.VendorID = a.VendorID AND ISNULL(x.PartnerType, '') = ISNULL(a.PartnerType, '') AND x.ContactId = a.ContactId);

        DELETE a FROM dbo.xx_vendor_company_map_stg_tbl_ib a
        WHERE a.ProcessStatus = 'E'
          AND EXISTS (SELECT 1 FROM dbo.xx_vendor_company_map_stg_tbl_ib x WHERE x.ProcessStatus = 'N' AND x.VendorID = a.VendorID AND ISNULL(x.PartnerType, '') = ISNULL(a.PartnerType, '') AND x.CompanyCode = a.CompanyCode AND x.ActiveFlag = a.ActiveFlag);

        UPDATE m
        SET ProcessStatus = 'E',
            ProcessError = 'Duplicate CompanyCode with conflicting ActiveFlag values for this vendor.',
            LastUpdateDate = @Now
        FROM dbo.xx_vendor_company_map_stg_tbl_ib m
        WHERE m.ProcessStatus = 'N'
          AND EXISTS (
              SELECT 1
              FROM dbo.xx_vendor_company_map_stg_tbl_ib d
              WHERE d.VendorID = m.VendorID
                AND ISNULL(d.PartnerType, '') = ISNULL(m.PartnerType, '')
                AND d.CompanyCode = m.CompanyCode
                AND ISNULL(d.hdr_record_id, -1) = ISNULL(m.hdr_record_id, -1)
                AND d.ProcessStatus = 'N'
              GROUP BY d.VendorID, ISNULL(d.PartnerType, ''), d.CompanyCode, ISNULL(d.hdr_record_id, -1)
              HAVING COUNT(*) > 1
          );


        DECLARE
            @VendorID      BIGINT,
            @VendorCode    VARCHAR(30),
            @VendorName    VARCHAR(250),
            @VendorType    VARCHAR(80),
            @Country       VARCHAR(80),
            @City          VARCHAR(150),
            @POBox         VARCHAR(150),
            @PostalCode    VARCHAR(150),
            @AddressLine1  VARCHAR(150),
            @AddressLine2  VARCHAR(150),
            @Street        VARCHAR(150),
            @Telephone1    VARCHAR(30),
            @Telephone2    VARCHAR(30),
            @Fax           VARCHAR(30),
            @EmailAddress  VARCHAR(150),
            @ActiveFlag    VARCHAR(1),
            @OperationFlag VARCHAR(1),
            @IsActive      BIT,
            @PartnerType   VARCHAR(1),
            @CompanyTypeId BIGINT,
            @CountryId     BIGINT,
            @NameId        BIGINT,
            @DestVendorId  BIGINT,
            @DestVendorAddressId BIGINT,
            @RecordId BIGINT;

        DECLARE vendor_cursor CURSOR LOCAL FAST_FORWARD FOR
            SELECT record_id, VendorID, VendorCode, VendorName, VendorType, Country, City, POBox, PostalCode,
                   AddressLine1, AddressLine2, Street, Telephone1, Telephone2, Fax, EmailAddress, ActiveFlag, PartnerType, OperationFlag
            FROM dbo.xx_vendor_stg_tbl_ib
            WHERE ProcessStatus = 'N'
            ORDER BY VendorID, PartnerType, record_id;

        OPEN vendor_cursor;
        FETCH NEXT FROM vendor_cursor INTO
            @RecordId, @VendorID, @VendorCode, @VendorName, @VendorType, @Country, @City, @POBox, @PostalCode,
            @AddressLine1, @AddressLine2, @Street, @Telephone1, @Telephone2, @Fax, @EmailAddress, @ActiveFlag, @PartnerType, @OperationFlag;

        WHILE @@FETCH_STATUS = 0
        BEGIN
            SET @ErrorStatus = 0;
            SET @ErrorDesc = '';
            SET @DestVendorId = NULL;
            SET @DestVendorAddressId = NULL;
            SET @CompanyTypeId = NULL;

            IF ISNULL(@PartnerType, '') NOT IN ('V', 'C')
                SELECT @ErrorStatus = 1, @ErrorDesc = @ErrorDesc + 'Unknown partner type ''' + ISNULL(@PartnerType, 'NULL') + '''. ';

            IF @ActiveFlag IS NULL OR UPPER(@ActiveFlag) NOT IN ('', 'X')
                SELECT @ErrorStatus = 1, @ErrorDesc = @ErrorDesc + 'Unknown ActiveFlag ''' + COALESCE(@ActiveFlag, 'NULL') + '''. ';

            IF @ErrorStatus = 0
            BEGIN
                SET @CompanyTypeId = (SELECT TOP 1 Id FROM dbo.CompanyTypes
                                      WHERE [Type] = CASE @PartnerType WHEN 'V' THEN N'03. Sub-Contractor'
                                                                       WHEN 'C' THEN N'05. Client / Customer' END);
                IF @CompanyTypeId IS NULL
                    SELECT @ErrorStatus = 1, @ErrorDesc = @ErrorDesc + 'Company type not found in dbo.CompanyTypes for partner type ''' + @PartnerType + '''. ';
            END

            SET @IsActive = CASE WHEN UPPER(@ActiveFlag) = 'X' THEN 0 ELSE 1 END;

            SET @DestVendorId = ISNULL((SELECT TOP 1 Id FROM dbo.Companies WHERE CompanyCode = @VendorCode), 0);

            SET @OperationFlag = CASE WHEN @DestVendorId <> 0 THEN 'U' ELSE 'I' END;

            IF @ErrorStatus = 0 AND @OperationFlag = 'I'
            BEGIN
                SET @NameId = ISNULL((SELECT TOP 1 Id FROM dbo.Companies WHERE CompanyName = @VendorName AND CompanyCode <> @VendorCode), 0);
                IF @NameId > 0
                    SELECT @ErrorStatus = 1, @ErrorDesc = @ErrorDesc + 'Duplicate vendor name. ';
            END

            SET @CountryId = ISNULL((SELECT TOP 1 Id FROM dbo.Countries WHERE Country = @Country), -1);
            IF @ErrorStatus = 0 AND @CountryId = -1
                SELECT @ErrorStatus = 1, @ErrorDesc = @ErrorDesc + 'Invalid country code. ';

            IF @ErrorStatus = 0
            BEGIN
                IF @OperationFlag IN ('U')
                BEGIN
                    UPDATE dbo.Companies
                    SET CompanyName    = @VendorName,
                        CountryId      = @CountryId,
                        IsActive       = @IsActive,
                        CompanyTypeId  = @CompanyTypeId,
                        Elevation      = @VendorType,
                        Reference      = CAST(@VendorID AS VARCHAR(20)),
                        LastUpdatedBy  = 5,
                        LastUpdateDate = GETDATE()
                    WHERE Id = @DestVendorId;
                END
                ELSE
                BEGIN
                    INSERT INTO dbo.Companies
                        (CompanyName, CompanyCode, CompanyTypeId, Elevation, IsActive, CreateDate, CreatedBy, CountryId, Reference)
                    VALUES
                        (@VendorName, @VendorCode, @CompanyTypeId, @VendorType, @IsActive, GETDATE(), 5, @CountryId, CAST(@VendorID AS VARCHAR(20)));

                    SET @DestVendorId = SCOPE_IDENTITY();
                END

                IF EXISTS (SELECT 1 FROM dbo.CompanyAddresses WHERE CompanyId = @DestVendorId AND AddressCode = @VendorCode)
                BEGIN
                    UPDATE dbo.CompanyAddresses
                    SET Address1 = @Street, Address2 = @AddressLine2, City = @City, Zip = @PostalCode,
                        CountryId = @CountryId, Phone = @Telephone1, AltPhone = @Telephone2, Fax = @Fax,
                        Email = @EmailAddress, IsActive = @IsActive
                    WHERE CompanyId = @DestVendorId AND AddressCode = @VendorCode;

                    SELECT @DestVendorAddressId = Id FROM dbo.CompanyAddresses WHERE CompanyId = @DestVendorId AND AddressCode = @VendorCode;
                END
                ELSE
                BEGIN
                    INSERT INTO dbo.CompanyAddresses
                        (CompanyId, AddressCode, Address1, Address2, City, Zip, CountryId, Phone, AltPhone, Fax, Email, IsActive, IsPrimary)
                    VALUES
                        (@DestVendorId, @VendorCode, @Street, @AddressLine2, @City, @PostalCode, @CountryId, @Telephone1, @Telephone2, @Fax, @EmailAddress, @IsActive, 1);

                    SET @DestVendorAddressId = SCOPE_IDENTITY();
                END

                UPDATE dbo.xx_vendor_stg_tbl_ib
                SET ProcessStatus = 'S', ProcessError = 'Vendor processed successfully', pmwebCompanyId = @DestVendorId, LastUpdateDate = @Now
                WHERE record_id = @RecordId;
            END
            ELSE
            BEGIN
                UPDATE dbo.xx_vendor_stg_tbl_ib
                SET ProcessStatus = 'E', ProcessError = @ErrorDesc, LastUpdateDate = @Now
                WHERE record_id = @RecordId;
            END

            DECLARE
                @AddrAddressId     BIGINT,
                @AddrLine1         VARCHAR(150),
                @AddrLine2         VARCHAR(150),
                @AddrStreet        VARCHAR(150),
                @AddrCity          VARCHAR(150),
                @AddrPOBox         VARCHAR(150),
                @AddrPostalCode    VARCHAR(150),
                @AddrCountry       VARCHAR(150),
                @AddrActiveFlag    VARCHAR(1),
                @AddrOperationFlag VARCHAR(1),
                @AddrIsActive      BIT,
                @AddrCountryId     BIGINT,
                @AddrErrorStatus   INT,
                @AddrErrorDesc     VARCHAR(MAX),
                @DestAddressId     BIGINT,
                @AddrRecordId      BIGINT;

            DECLARE address_cursor CURSOR LOCAL FAST_FORWARD FOR
                SELECT record_id, AddressId, AddressLine1, AddressLine2, Street, City, POBox, PostalCode, Country, ActiveFlag, OperationFlag
                FROM dbo.xx_vendor_address_stg_tbl_ib
                WHERE (hdr_record_id = @RecordId OR (hdr_record_id IS NULL AND VendorID = @VendorID AND ISNULL(PartnerType, '') = ISNULL(@PartnerType, ''))) AND ProcessStatus = 'N'
                ORDER BY AddressId, record_id;

            OPEN address_cursor;
            FETCH NEXT FROM address_cursor INTO
                @AddrRecordId, @AddrAddressId, @AddrLine1, @AddrLine2, @AddrStreet, @AddrCity, @AddrPOBox, @AddrPostalCode, @AddrCountry, @AddrActiveFlag, @AddrOperationFlag;

            WHILE @@FETCH_STATUS = 0
            BEGIN
                SET @AddrErrorStatus = 0;
                SET @AddrErrorDesc = '';
                SET @DestAddressId = NULL;

                IF @ErrorStatus = 0
                BEGIN
                    SET @AddrIsActive = CASE WHEN UPPER(@AddrActiveFlag) = 'X' THEN 0 ELSE 1 END;

                    IF @AddrActiveFlag IS NULL OR UPPER(@AddrActiveFlag) NOT IN ('', 'X')
                        SELECT @AddrErrorStatus = 1, @AddrErrorDesc = @AddrErrorDesc + 'Unknown ActiveFlag ''' + COALESCE(@AddrActiveFlag, 'NULL') + '''. ';

                    SET @AddrCountryId = ISNULL((SELECT TOP 1 Id FROM dbo.Countries WHERE Country = @AddrCountry), -1);
                    IF @AddrCountryId = -1
                        SELECT @AddrErrorStatus = 1, @AddrErrorDesc = @AddrErrorDesc + 'Invalid country code. ';

                    IF @AddrErrorStatus = 0
                    BEGIN
                        SET @DestAddressId = ISNULL((SELECT Id FROM dbo.CompanyAddresses WHERE CompanyId = @DestVendorId AND AddressCode = CAST(@AddrAddressId AS VARCHAR(30))), 0);

                        IF @DestAddressId <> 0
                        BEGIN
                            UPDATE dbo.CompanyAddresses
                            SET Address1 = @AddrStreet, Address2 = @AddrLine2, City = @AddrCity, Zip = @AddrPostalCode,
                                CountryId = @AddrCountryId, IsActive = @AddrIsActive
                            WHERE Id = @DestAddressId;
                        END
                        ELSE
                        BEGIN
                            INSERT INTO dbo.CompanyAddresses
                                (CompanyId, AddressCode, Address1, Address2, City, Zip, CountryId, IsActive, IsPrimary)
                            VALUES
                                (@DestVendorId, CAST(@AddrAddressId AS VARCHAR(30)), @AddrStreet, @AddrLine2, @AddrCity, @AddrPostalCode, @AddrCountryId, @AddrIsActive, 0);

                            SET @DestAddressId = SCOPE_IDENTITY();
                        END

                        UPDATE dbo.xx_vendor_address_stg_tbl_ib
                        SET ProcessStatus = 'S', ProcessError = 'Address processed successfully', pmwebAddressId = @DestAddressId, LastUpdateDate = @Now
                        WHERE record_id = @AddrRecordId;
                    END
                    ELSE
                    BEGIN
                        UPDATE dbo.xx_vendor_address_stg_tbl_ib
                        SET ProcessStatus = 'E', ProcessError = @AddrErrorDesc, LastUpdateDate = @Now
                        WHERE record_id = @AddrRecordId;
                    END
                END
                ELSE
                BEGIN
                    UPDATE dbo.xx_vendor_address_stg_tbl_ib
                    SET ProcessStatus = 'E', ProcessError = 'Parent vendor failed validation. ' + @ErrorDesc, LastUpdateDate = @Now
                    WHERE record_id = @AddrRecordId;
                END

                FETCH NEXT FROM address_cursor INTO
                    @AddrRecordId, @AddrAddressId, @AddrLine1, @AddrLine2, @AddrStreet, @AddrCity, @AddrPOBox, @AddrPostalCode, @AddrCountry, @AddrActiveFlag, @AddrOperationFlag;
            END
            CLOSE address_cursor;
            DEALLOCATE address_cursor;


            DECLARE
                @ContContactId     BIGINT,
                @ContFirstName     VARCHAR(150),
                @ContLastName      VARCHAR(150),
                @ContTitle         VARCHAR(150),
                @ContTelephone1    VARCHAR(30),
                @ContTelephone2    VARCHAR(30),
                @ContFax           VARCHAR(30),
                @ContEmail         VARCHAR(150),
                @ContActiveFlag    VARCHAR(1),
                @ContOperationFlag VARCHAR(1),
                @ContIsActive      BIT,
                @DestContactId     BIGINT,
                @ContRecordId      BIGINT;

            DECLARE contact_cursor CURSOR LOCAL FAST_FORWARD FOR
                SELECT record_id, ContactId, FirstName, LastName, Title, Telephone1, Telephone2, Fax, EmailAddress, ActiveFlag, OperationFlag
                FROM dbo.xx_vendor_contacts_stg_tbl_ib
                WHERE (hdr_record_id = @RecordId OR (hdr_record_id IS NULL AND VendorID = @VendorID AND ISNULL(PartnerType, '') = ISNULL(@PartnerType, ''))) AND ProcessStatus = 'N'
                ORDER BY ContactId, record_id;

            OPEN contact_cursor;
            FETCH NEXT FROM contact_cursor INTO
                @ContRecordId, @ContContactId, @ContFirstName, @ContLastName, @ContTitle, @ContTelephone1, @ContTelephone2, @ContFax, @ContEmail, @ContActiveFlag, @ContOperationFlag;

            WHILE @@FETCH_STATUS = 0
            BEGIN
                SET @DestContactId = NULL;

                IF @ErrorStatus = 0 AND @DestVendorAddressId IS NOT NULL AND @ContActiveFlag IS NOT NULL AND UPPER(@ContActiveFlag) IN ('', 'X')
                BEGIN
                    SET @ContIsActive = CASE WHEN UPPER(@ContActiveFlag) = 'X' THEN 0 ELSE 1 END;

                    SET @DestContactId = ISNULL((SELECT Id FROM dbo.CompanyAddressesContacts WHERE CompanyAdressId = @DestVendorAddressId AND Email = @ContEmail), 0);


                    IF @DestContactId <> 0
                    BEGIN
                        UPDATE dbo.CompanyAddressesContacts
                        SET FirstName = @ContFirstName, LastName = @ContLastName, Title = @ContTitle,
                            Phone = @ContTelephone1, AltPhone = @ContTelephone2, Fax = @ContFax,
                            Email = @ContEmail, IsActive = @ContIsActive
                        WHERE Id = @DestContactId;
                    END
                    ELSE
                    BEGIN
                        INSERT INTO dbo.CompanyAddressesContacts
                            (CompanyAdressId, UserName, FirstName, LastName, Title, Phone, AltPhone, Fax, Email, IsActive)
                        VALUES
                            (@DestVendorAddressId, @ContEmail, @ContFirstName, @ContLastName, @ContTitle, @ContTelephone1, @ContTelephone2, @ContFax, @ContEmail, @ContIsActive);

                        SET @DestContactId = SCOPE_IDENTITY();
                    END

                    UPDATE dbo.xx_vendor_contacts_stg_tbl_ib
                    SET ProcessStatus = 'S', ProcessError = 'Contact processed successfully', pmwebContactId = @DestContactId, LastUpdateDate = @Now
                    WHERE record_id = @ContRecordId;
                END
                ELSE
                BEGIN
                    UPDATE dbo.xx_vendor_contacts_stg_tbl_ib
                    SET ProcessStatus = 'E',
                        ProcessError = CASE WHEN @ErrorStatus <> 0 THEN 'Parent vendor failed validation. ' + @ErrorDesc
                                             WHEN @DestVendorAddressId IS NULL THEN 'No header address available to link this contact to. '
                                             ELSE 'Unknown ActiveFlag ''' + COALESCE(@ContActiveFlag, 'NULL') + '''. ' END,
                        LastUpdateDate = @Now
                    WHERE record_id = @ContRecordId;
                END

                FETCH NEXT FROM contact_cursor INTO
                    @ContRecordId, @ContContactId, @ContFirstName, @ContLastName, @ContTitle, @ContTelephone1, @ContTelephone2, @ContFax, @ContEmail, @ContActiveFlag, @ContOperationFlag;
            END
            CLOSE contact_cursor;
            DEALLOCATE contact_cursor;

            DECLARE
                @MapCompanyCode   VARCHAR(30),
                @MapActiveFlag    VARCHAR(1),
                @MapOperationFlag VARCHAR(1),
                @MapRecordId      BIGINT;

            DECLARE company_cursor CURSOR LOCAL FAST_FORWARD FOR
                SELECT record_id, CompanyCode, ActiveFlag, OperationFlag
                FROM dbo.xx_vendor_company_map_stg_tbl_ib
                WHERE (hdr_record_id = @RecordId OR (hdr_record_id IS NULL AND VendorID = @VendorID AND ISNULL(PartnerType, '') = ISNULL(@PartnerType, ''))) AND ProcessStatus = 'N'
                ORDER BY CompanyCode, ActiveFlag, record_id;

            OPEN company_cursor;
            FETCH NEXT FROM company_cursor INTO @MapRecordId, @MapCompanyCode, @MapActiveFlag, @MapOperationFlag;

            WHILE @@FETCH_STATUS = 0
            BEGIN
                UPDATE dbo.xx_vendor_company_map_stg_tbl_ib
                SET ProcessStatus = 'S', ProcessError = 'Staged only - no PMWeb destination table defined yet.', LastUpdateDate = @Now
                WHERE record_id = @MapRecordId;

                FETCH NEXT FROM company_cursor INTO @MapRecordId, @MapCompanyCode, @MapActiveFlag, @MapOperationFlag;
            END
            CLOSE company_cursor;
            DEALLOCATE company_cursor;

            FETCH NEXT FROM vendor_cursor INTO
                @RecordId, @VendorID, @VendorCode, @VendorName, @VendorType, @Country, @City, @POBox, @PostalCode,
                @AddressLine1, @AddressLine2, @Street, @Telephone1, @Telephone2, @Fax, @EmailAddress, @ActiveFlag, @PartnerType, @OperationFlag;
        END

        CLOSE vendor_cursor;
        DEALLOCATE vendor_cursor;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;

        THROW;
    END CATCH
END


GO

