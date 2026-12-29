USE [UAT]
GO

SET ANSI_NULLS ON
GO

SET QUOTED_IDENTIFIER ON
GO

/*
Change Log
23/10/26 - Pallavi M - New procedure (PO Create, PMWeb Commitment -> SAP Z_PO_CREATE_SRV)
28/10/26 - Pallavi M - purch_org 9999; Reference (SAP PO number) + line Field10 (PO item) write-back
02/11/26 - Pallavi M - Account assignment checks before the SAP call; line WBS = CommitmentDetails.ProjectWBSId
03/11/26 - Pallavi M - WBS node with children rejected (Activity level only); doc_type = project's PO Document Type
05/11/26 - Pallavi M - PO items written to xx_sap_po_line_ref_tbl (used by Change Order)
19/11/26 - Pallavi M - Success = queue row P (pending SAP approval); SHK_INT_APPROVE_PO_IB_PRC finishes the workflow
24/11/26 - Pallavi M - Service PO: ItemCat 9, Network + Activity only, no schedule line, no cost center
30/11/26 - Pallavi M - Item quantity always 1, material group S000001 (SAP team payload)
17/12/26 - Pallavi M - PR integration dropped by the client (PO only)
*/

CREATE PROC [dbo].[SHK_INT_PURCHASEORDER_OB_PRC]
    @TRAN_ID BIGINT   -- dbo.CostManagement_Commitments.Id
AS
BEGIN
    SET XACT_ABORT ON
    SET NOCOUNT ON

    DECLARE @ERROR_DESC VARCHAR(MAX) = '';
    DECLARE @rc INT = -1;                   -- return code of the SendBack exit: -1 rejected, -2 SAP call failed
    DECLARE @mark_staging BIT = 0;          -- 1 = SendBack also sets the staged header + lines to E
    DECLARE @hdr_record_id BIGINT = 0;
    DECLARE @URL NVARCHAR(500);
    DECLARE @MSG VARCHAR(MAX);
    DECLARE @API_STATUS VARCHAR(1);
    DECLARE @sap_po_id VARCHAR(20);
    DECLARE @con_error VARCHAR(MAX);
    DECLARE @NL CHAR(2) = CHAR(13) + CHAR(10);
    DECLARE @po_doc_type NVARCHAR(200);
    DECLARE @tax_code NVARCHAR(200);
    DECLARE @existing_po NVARCHAR(100);
    DECLARE @bad_lines VARCHAR(MAX);

    DECLARE @sent_count INT;                -- sends of this Commitment that reached SAP (staged header with a SAP PO number)
    DECLARE @rejected_count INT;            -- SAP rejections of this Commitment (queue rows with erp_approval_status 'Rejected')
    DECLARE @txn_type VARCHAR(30) = 'Commitments';   -- = tran_type written by SHK_INT_START_INTEGRATION
    DECLARE @DocumentId BIGINT;
    DECLARE @CurrStepId BIGINT;
    DECLARE @PrevStepId BIGINT;
    DECLARE @queue_record_id INT;

    DECLARE @ErrorMessage NVARCHAR(4000);
    DECLARE @ErrorDesc NVARCHAR(4000);

    DECLARE @BASE_URL NVARCHAR(200) = 'http://Shaker.pmweb.local:8081/SHKRIntegration/api/Outbound/purchaseorder';

    BEGIN TRY

        -- 1. Remove earlier failed staging rows of this Commitment (a header with a SAP PO number is kept)
        DELETE FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob
        WHERE record_id IN (
            SELECT h.record_id
            FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob h
            JOIN dbo.xx_purchaseorder_line_stg_tbl_ob l ON l.hdr_record_id = h.record_id
            WHERE h.commitment_id = @TRAN_ID
              AND h.process_status <> 'S'
              AND NULLIF(LTRIM(RTRIM(h.sap_po_id)), '') IS NULL
        );

        DELETE FROM dbo.xx_purchaseorder_line_stg_tbl_ob
        WHERE hdr_record_id NOT IN (SELECT record_id FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob);

        -- 2. This run's queue row (latest N/I) and the workflow step to send the document back to
        SELECT TOP 1 @queue_record_id = record_id, @CurrStepId = wf_curr_step_id, @DocumentId = wf_document_id
        FROM dbo.xx_integration_tbl
        WHERE tran_id = @TRAN_ID
          AND tran_type = @txn_type
          AND status IN ('N', 'I')
        ORDER BY record_id DESC;

        IF @DocumentId IS NOT NULL
        BEGIN
            SELECT @PrevStepId = ReturnToStepId
            FROM dbo.Workflow_DocumentSteps
            WHERE DocumentId = @DocumentId AND Id = @CurrStepId;

            IF @PrevStepId IS NULL
                SELECT @PrevStepId = Id
                FROM dbo.Workflow_DocumentSteps
                WHERE DocumentId = @DocumentId AND StepNumber = 0;
        END

        -- 3. The Commitment must have lines
        IF NOT EXISTS (SELECT 1 FROM dbo.CostManagement_CommitmentDetails WHERE CommitmentId = @TRAN_ID)
        BEGIN
            SET @ERROR_DESC = 'CostManagement_Commitments ' + CAST(@TRAN_ID AS VARCHAR(20)) + ' has no CostManagement_CommitmentDetails lines.';
            GOTO SendBack;
        END

        -- 4. Duplicate guard: SAP has no duplicate protection, a second send would create a second PO
        SELECT @existing_po = NULLIF(LTRIM(RTRIM(Reference)), '')
        FROM dbo.CostManagement_Commitments
        WHERE Id = @TRAN_ID;

        IF @existing_po IS NULL
            SELECT TOP 1 @existing_po = LTRIM(RTRIM(h.sap_po_id))
            FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob h
            WHERE h.commitment_id = @TRAN_ID
              AND NULLIF(LTRIM(RTRIM(h.sap_po_id)), '') IS NOT NULL
            ORDER BY h.record_id DESC;

        -- The PO was rejected in SAP (and PMWeb recorded the reject) and has not been sent to SAP again since:
        -- it may be resent, SAP then creates a new PO. SAP's answer is on the PO's queue row
        -- (written by SHK_INT_APPROVE_PO_IB_PRC, kept by SHK_INT_START_INTEGRATION).
        -- "Not sent again since" = every send that reached SAP got a SAP rejection (more sends than rejections =
        -- a send is still waiting, approved or was interrupted, so no resend).
        IF @existing_po IS NOT NULL
           AND EXISTS (SELECT 1 FROM dbo.xx_integration_tbl
                       WHERE tran_type = @txn_type
                         AND tran_id = @TRAN_ID
                         AND status = 'E'
                         AND erp_approval_status = 'Rejected'
                         AND LTRIM(RTRIM(erp_txn_number)) = @existing_po)
        BEGIN
            SELECT @sent_count = COUNT(*)
            FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob
            WHERE commitment_id = @TRAN_ID
              AND NULLIF(LTRIM(RTRIM(sap_po_id)), '') IS NOT NULL;

            SELECT @rejected_count = COUNT(*)
            FROM dbo.xx_integration_tbl
            WHERE tran_type = @txn_type
              AND tran_id = @TRAN_ID
              AND erp_approval_status = 'Rejected';

            IF @sent_count <= @rejected_count
                SET @existing_po = NULL;
        END

        -- PO pending SAP approval: only this run's queue row is closed, the workflow stays where it is
        IF @existing_po IS NOT NULL
           AND EXISTS (SELECT 1 FROM dbo.xx_integration_tbl
                       WHERE tran_id = @TRAN_ID AND tran_type = @txn_type AND status = 'P')
        BEGIN
            SET @ERROR_DESC = 'SAP PO ' + @existing_po + ' already created for this Commitment and is Pending SAP approval - not sent again.';

            UPDATE dbo.xx_integration_tbl
            SET status = 'E', error_msg = @ERROR_DESC, last_update_date = GETDATE()
            WHERE record_id = @queue_record_id;

            SELECT @ERROR_DESC AS Message;
            RETURN -1;
        END

        IF @existing_po IS NOT NULL
        BEGIN
            SET @ERROR_DESC = 'SAP PO ' + @existing_po + ' already created for this Commitment - not sent again.';
            GOTO SendBack;
        END

        -- 5. Stage header + lines
        -- PO Document Type of the Commitment's project (Specifications template 48, EntityTypeId 1 = Projects)
        SELECT TOP 1 @po_doc_type = LTRIM(RTRIM(CAST(s.Measure AS NVARCHAR(200))))
        FROM dbo.CostManagement_Commitments h
        JOIN dbo.Specifications s
          ON s.EntityTypeId = 1
         AND s.SpecificationTemplateId = 48
         AND s.EntityId = h.ProjectId
        WHERE h.Id = @TRAN_ID
        ORDER BY s.Id DESC;

        -- SAP tax code = text before the first '-' of the Commitment SpecField1 (e.g. 'V2-SA Input VAT 5%'); only 2 characters is valid
        SELECT @tax_code = LTRIM(RTRIM(LEFT(SpecField1, CHARINDEX('-', SpecField1 + '-') - 1)))
        FROM dbo.CostManagement_Commitments
        WHERE Id = @TRAN_ID;

        IF LEN(@tax_code) <> 2
            SET @tax_code = NULL;

        BEGIN TRY

            INSERT INTO dbo.xx_purchaseorder_hdr_stg_tbl_ob
                (sap_po_id, commitment_id,
                 comp_code, doc_type, vendor, purch_org, pur_group, currency, doc_date,
                 process_status, operation_flag, creation_date, last_update_date)
            SELECT
                NULL,
                h.Id,
                '1000',                                -- comp_code
                NULLIF(@po_doc_type, ''),              -- doc_type (blank = rejected below)
                comp.CompanyCode,                      -- vendor: SAP vendor number from the vendor sync
                '9999',                                -- purch_org
                pgm.SpecField7,                        -- pur_group
                cur.Code,                              -- currency of the Commitment header
                CONVERT(VARCHAR(10), GETDATE(), 23) + 'T00:00:00',
                'N', 'I', GETDATE(), GETDATE()
            FROM dbo.CostManagement_Commitments h
            JOIN dbo.Projects proj ON proj.Id = h.ProjectId
            JOIN dbo.Programs pgm ON pgm.Id = proj.ProgramId
            LEFT JOIN dbo.Companies comp ON comp.Id = h.CompanyId
            LEFT JOIN dbo.Currencies cur ON cur.Id = h.CurrencyId
            WHERE h.Id = @TRAN_ID;

            -- No row when the project has no Program
            IF @@ROWCOUNT = 0
            BEGIN
                SET @ERROR_DESC = 'Could not stage header for CostManagement_Commitments ' + CAST(@TRAN_ID AS VARCHAR(20)) + '.';
                GOTO SendBack;
            END

            SET @hdr_record_id = SCOPE_IDENTITY();

            -- One service item per Commitment line. A line without a WBS selection (ProjectWBSId) gets the
            -- WBS element (CostCodes.Notes) and is rejected below.
            INSERT INTO dbo.xx_purchaseorder_line_stg_tbl_ob
                (hdr_record_id, po_item, short_text, mat_grp, plant, quantity, po_unit, net_price,
                 price_unit, tax_code, acctasscat, wbs_element, gl_account,
                 network, activity, delivery_date, commitment_detail_id, item_cat,
                 process_status, operation_flag, creation_date, last_update_date)
            SELECT
                @hdr_record_id,
                RIGHT('00000' + CAST(ROW_NUMBER() OVER (ORDER BY d.LineNumber) * 10 AS VARCHAR(5)), 5),
                LEFT(ISNULL(d.Description, ''), 40),
                'S000001',                             -- mat_grp
                pgm.SpecField1,                        -- plant
                1,                                     -- item quantity (limit PO)
                LTRIM(RTRIM(LEFT(uom.UOM, CHARINDEX(' - ', uom.UOM + ' - ') - 1))),
                d.ExtCost,                             -- = SAP item limit
                '1',                                   -- price_unit (not sent)
                @tax_code,
                'P',
                CASE WHEN NULLIF(d.ProjectWBSId, 0) IS NULL THEN ISNULL(cc.Notes, '') ELSE '' END,
                pgm.SpecField6,                        -- gl_account
                '',                                    -- network: filled below
                '',                                    -- activity: filled below
                CONVERT(VARCHAR(10), h.ScheduledDeliveryDate, 104),   -- reference only (not sent)
                d.Id,
                '9',                                   -- item_cat: service
                'N', 'I', GETDATE(), GETDATE()
            FROM dbo.CostManagement_CommitmentDetails d
            JOIN dbo.CostManagement_Commitments h ON h.Id = d.CommitmentId
            JOIN dbo.Projects proj ON proj.Id = h.ProjectId
            JOIN dbo.Programs pgm ON pgm.Id = proj.ProgramId
            LEFT JOIN dbo.UOM uom ON uom.Id = d.UOMId
            LEFT JOIN dbo.CostCodes cc ON cc.Id = d.CostCodeId
            WHERE d.CommitmentId = @TRAN_ID;

            -- Network + Activity from the WBS selection:
            --   an Activity is selected (digits only, not 12 long): Activity = it, Network = its parent
            --   a Network is selected (12 digits): Network = it, no Activity (rejected below)
            --   anything else: both stay empty (rejected below)
            UPDATE l
            SET l.activity = w.Code,
                l.network = ISNULL(p.Code, '')
            FROM dbo.xx_purchaseorder_line_stg_tbl_ob l
            JOIN dbo.CostManagement_CommitmentDetails d ON d.Id = l.commitment_detail_id
            JOIN dbo.WBS w ON w.Id = NULLIF(d.ProjectWBSId, 0)
            LEFT JOIN dbo.WBS p ON p.Id = w.ParentId
            WHERE l.hdr_record_id = @hdr_record_id
              AND w.Code NOT LIKE '%[^0-9]%'
              AND LEN(w.Code) <> 12;

            UPDATE l
            SET l.network = w.Code
            FROM dbo.xx_purchaseorder_line_stg_tbl_ob l
            JOIN dbo.CostManagement_CommitmentDetails d ON d.Id = l.commitment_detail_id
            JOIN dbo.WBS w ON w.Id = NULLIF(d.ProjectWBSId, 0)
            WHERE l.hdr_record_id = @hdr_record_id
              AND w.Code NOT LIKE '%[^0-9]%'
              AND LEN(w.Code) = 12;

        END TRY
        BEGIN CATCH
            SET @ErrorMessage = ERROR_MESSAGE();
            SET @ErrorDesc = 'Exception while staging header/line data';
            SET @ERROR_DESC = @ErrorDesc + ': ' + @ErrorMessage;

            INSERT INTO dbo.xx_int_ErrorLog (ErrorNumber, ErrorProcedure, ErrorLine, ErrorMessage, TranId, ErrorDate, ErrorDesc)
            VALUES (ERROR_NUMBER(), ERROR_PROCEDURE(), ERROR_LINE(), @ErrorMessage, CAST(@TRAN_ID AS VARCHAR(100)), GETDATE(), @ErrorDesc);

            GOTO SendBack;
        END CATCH

        -- From here a failed check also sets the staged header + lines to E
        SET @mark_staging = 1;

        -- 6. Mandatory fields: one line per failing field
        SET @ERROR_DESC = NULL;

        IF EXISTS (SELECT 1 FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob
                   WHERE record_id = @hdr_record_id AND ISNULL(LTRIM(RTRIM(doc_type)), '') = '')
            SET @ERROR_DESC = ISNULL(@ERROR_DESC + @NL, '') + 'PO Document Type is not set on the project (Project > PO Document Type, e.g. ZLOC).';

        IF EXISTS (SELECT 1 FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob
                   WHERE record_id = @hdr_record_id AND ISNULL(LTRIM(RTRIM(vendor)), '') = '')
            SET @ERROR_DESC = ISNULL(@ERROR_DESC + @NL, '') + 'Vendor missing - the Commitment has no vendor company, or the company has no SAP vendor number (Company Code).';

        IF EXISTS (SELECT 1 FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob
                   WHERE record_id = @hdr_record_id AND ISNULL(LTRIM(RTRIM(currency)), '') = '')
            SET @ERROR_DESC = ISNULL(@ERROR_DESC + @NL, '') + 'Currency missing on the Commitment header.';

        IF EXISTS (SELECT 1 FROM dbo.xx_purchaseorder_line_stg_tbl_ob
                   WHERE hdr_record_id = @hdr_record_id AND ISNULL(LTRIM(RTRIM(po_unit)), '') = '')
            SET @ERROR_DESC = ISNULL(@ERROR_DESC + @NL, '') + 'Unit of measure missing on one or more Commitment lines.';

        IF EXISTS (SELECT 1 FROM dbo.xx_purchaseorder_line_stg_tbl_ob
                   WHERE hdr_record_id = @hdr_record_id AND (net_price IS NULL OR net_price <= 0))
            SET @ERROR_DESC = ISNULL(@ERROR_DESC + @NL, '') + 'Line amount must be greater than zero on every Commitment line (sent to SAP as the PO item limit, rounded to 2 decimal places).';

        IF EXISTS (SELECT 1 FROM dbo.xx_purchaseorder_line_stg_tbl_ob
                   WHERE hdr_record_id = @hdr_record_id AND tax_code IS NULL)
            SET @ERROR_DESC = ISNULL(@ERROR_DESC + @NL, '') + 'Tax code missing or invalid (Commitment SpecField1 must start with a 2-character SAP tax code, e.g. ''V2-...'').';

        IF @ERROR_DESC IS NOT NULL
            GOTO SendBack;

        -- 7. Account assignment: every line on a Network + Activity (service PO)
        SET @bad_lines = NULL;

        SELECT @bad_lines = ISNULL(@bad_lines + ', ', '') + ISNULL(po_item, '?')
        FROM dbo.xx_purchaseorder_line_stg_tbl_ob
        WHERE hdr_record_id = @hdr_record_id
          AND ISNULL(LTRIM(RTRIM(wbs_element)), '') <> ''
        ORDER BY po_item;

        IF @bad_lines IS NOT NULL
        BEGIN
            SET @ERROR_DESC = 'Service PO lines must be on a Network and Activity. Please select an Activity in WBS on line(s): '
                + @bad_lines + '.';
            GOTO SendBack;
        END

        IF EXISTS (
            SELECT 1
            FROM dbo.CostManagement_CommitmentDetails d
            WHERE d.CommitmentId = @TRAN_ID
              AND NULLIF(d.ProjectWBSId, 0) IS NOT NULL
              AND EXISTS (SELECT 1 FROM dbo.WBS c WHERE c.ParentId = d.ProjectWBSId)
        )
        BEGIN
            SET @ERROR_DESC = 'PO can be created either at WBS level or at Activity level. Please select correct activity';
            GOTO SendBack;
        END

        -- Lines without both a Network and an Activity
        SET @bad_lines = NULL;

        SELECT @bad_lines = ISNULL(@bad_lines + ', ', '') + ISNULL(po_item, '?') + ' ('
               + CASE
                     WHEN ISNULL(LTRIM(RTRIM(network)), '') <> '' THEN 'Network ' + LTRIM(RTRIM(network)) + ' has no Activity'
                     WHEN ISNULL(LTRIM(RTRIM(activity)), '') <> '' THEN 'Activity ' + LTRIM(RTRIM(activity)) + ' is not under a Network'
                     ELSE 'no WBS element in Cost Code Notes and no valid Activity selected in WBS'
                 END + ')'
        FROM dbo.xx_purchaseorder_line_stg_tbl_ob
        WHERE hdr_record_id = @hdr_record_id
          AND (ISNULL(LTRIM(RTRIM(network)), '') = '' OR ISNULL(LTRIM(RTRIM(activity)), '') = '')
        ORDER BY po_item;

        IF @bad_lines IS NOT NULL
        BEGIN
            SET @ERROR_DESC = 'Invalid account assignment on line(s): ' + @bad_lines
                + '. Each line needs a WBS selection that is an Activity under a Network.';
            GOTO SendBack;
        END

        -- 8. Send to SAP through the Shaker API (it sets the staged header S + sap_po_id, or E)
        SELECT @URL = CONCAT(@BASE_URL, '?recordId=', @hdr_record_id);

        EXEC dbo.SHK_INT_APICALL_PRC @URL = @URL, @MSG = @MSG OUTPUT;

        SELECT @API_STATUS = process_status, @sap_po_id = sap_po_id, @con_error = error_msg
        FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob
        WHERE record_id = @hdr_record_id;

        IF @API_STATUS = 'S' AND @sap_po_id IS NOT NULL
        BEGIN
            -- P = pending SAP approval: the workflow stays at the Integration step
            UPDATE dbo.xx_integration_tbl
            SET status = 'P', erp_txn_number = @sap_po_id, error_msg = 'Purchase Order created in SAP, PO ' + @sap_po_id + ' - Pending SAP approval', last_update_date = GETDATE()
            WHERE record_id = @queue_record_id;

            UPDATE dbo.CostManagement_Commitments
            SET Reference = @sap_po_id
            WHERE Id = @TRAN_ID;

            UPDATE d
            SET d.Field10 = l.po_item
            FROM dbo.CostManagement_CommitmentDetails d
            JOIN dbo.xx_purchaseorder_line_stg_tbl_ob l ON l.commitment_detail_id = d.Id
            WHERE l.hdr_record_id = @hdr_record_id
              AND d.CommitmentId = @TRAN_ID;

            -- SAP PO item register, read by Change Order
            INSERT INTO dbo.xx_sap_po_line_ref_tbl
                (commitment_id, po_number, po_item, change_order_id, change_order_detail_id, creation_date)
            SELECT @TRAN_ID, @sap_po_id, l.po_item, NULL, NULL, GETDATE()
            FROM dbo.xx_purchaseorder_line_stg_tbl_ob l
            WHERE l.hdr_record_id = @hdr_record_id;

            SELECT 'Purchase Order created in SAP - Pending SAP approval' AS Message, @sap_po_id AS SapPoId, @hdr_record_id AS HdrRecordId;
            RETURN 0;
        END

        SET @ERROR_DESC = ISNULL(@con_error, 'Purchase Order API call did not return a success status.')
            + ' | Raw API response: ' + ISNULL(@MSG, '(empty)');
        SET @mark_staging = 0;   -- the API already wrote its own status on the staged rows
        SET @rc = -2;

        -- Send-back exit: queue row E, document back to the previous workflow step with the message
SendBack:
        IF @mark_staging = 1
        BEGIN
            UPDATE dbo.xx_purchaseorder_hdr_stg_tbl_ob
            SET process_status = 'E', error_msg = LEFT(@ERROR_DESC, 2000), last_update_date = GETDATE()
            WHERE record_id = @hdr_record_id;

            UPDATE dbo.xx_purchaseorder_line_stg_tbl_ob
            SET process_status = 'E', error_msg = LEFT(@ERROR_DESC, 2000), last_update_date = GETDATE()
            WHERE hdr_record_id = @hdr_record_id;
        END

        UPDATE dbo.xx_integration_tbl
        SET status = 'E', error_msg = @ERROR_DESC, last_update_date = GETDATE()
        WHERE record_id = @queue_record_id;

        IF @DocumentId IS NOT NULL
        BEGIN
            EXEC dbo.Workflow_ExecuteDocumentAction
                @StepActionGUID = '00000000-0000-0000-0000-000000000000'
                ,@ActionTypeId = 3
                ,@DeliveredToStepId = @PrevStepId
                ,@DelegateToIds = N'0'
                ,@TeamInputIds = N'0'
                ,@DocumentId = @DocumentId
                ,@ActionComment = @ERROR_DESC
                ,@UserId = 5
                ,@TeamInputCanEditRecord = 0
                ,@TeamInputCanEditNotes = 0
                ,@TeamInputCanEditAttachments = 0
                ,@ActionSource = N'Website';

            EXEC dbo.Workflow_CalculateCurrentPendingStepId @DocumentId = @DocumentId;
            EXEC dbo.Workflow_UpdateDocumentCurrentPendingStepId @DocumentId = @DocumentId, @CurrentPendingStepId = @PrevStepId;
            EXEC dbo.Workflow_RecalculateDueDate @DocumentId = @DocumentId;
        END

        IF @rc = -2
            SELECT @ERROR_DESC AS Message, @hdr_record_id AS HdrRecordId;
        ELSE
            SELECT @ERROR_DESC AS Message;

        RETURN @rc;

    END TRY
    BEGIN CATCH
        SET @ErrorMessage = ERROR_MESSAGE();
        SET @ErrorDesc = 'Unexpected exception in PO procedure';
        SET @ERROR_DESC = @ErrorDesc + ': ' + @ErrorMessage;

        INSERT INTO dbo.xx_int_ErrorLog (ErrorNumber, ErrorProcedure, ErrorLine, ErrorMessage, TranId, ErrorDate, ErrorDesc)
        VALUES (ERROR_NUMBER(), ERROR_PROCEDURE(), ERROR_LINE(), @ErrorMessage, CAST(@TRAN_ID AS VARCHAR(100)), GETDATE(), @ErrorDesc);

        -- Re-read from staging: the error may have happened after SAP created the PO
        IF @hdr_record_id > 0
            SELECT @sap_po_id = NULLIF(LTRIM(RTRIM(sap_po_id)), '')
            FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob
            WHERE record_id = @hdr_record_id;

        IF @sap_po_id IS NULL
        BEGIN
            -- No PO in SAP: back to the submitter
            IF @hdr_record_id > 0
            BEGIN
                UPDATE dbo.xx_purchaseorder_hdr_stg_tbl_ob
                SET process_status = 'E', error_msg = LEFT(@ERROR_DESC, 2000), last_update_date = GETDATE()
                WHERE record_id = @hdr_record_id;

                UPDATE dbo.xx_purchaseorder_line_stg_tbl_ob
                SET process_status = 'E', error_msg = LEFT(@ERROR_DESC, 2000), last_update_date = GETDATE()
                WHERE hdr_record_id = @hdr_record_id;
            END

            UPDATE dbo.xx_integration_tbl
            SET status = 'E', error_msg = @ERROR_DESC, last_update_date = GETDATE()
            WHERE record_id = @queue_record_id;

            IF @DocumentId IS NOT NULL AND @PrevStepId IS NOT NULL
            BEGIN
                EXEC dbo.Workflow_ExecuteDocumentAction
                    @StepActionGUID = '00000000-0000-0000-0000-000000000000'
                    ,@ActionTypeId = 3
                    ,@DeliveredToStepId = @PrevStepId
                    ,@DelegateToIds = N'0'
                    ,@TeamInputIds = N'0'
                    ,@DocumentId = @DocumentId
                    ,@ActionComment = @ERROR_DESC
                    ,@UserId = 5
                    ,@TeamInputCanEditRecord = 0
                    ,@TeamInputCanEditNotes = 0
                    ,@TeamInputCanEditAttachments = 0
                    ,@ActionSource = N'Website';

                EXEC dbo.Workflow_CalculateCurrentPendingStepId @DocumentId = @DocumentId;
                EXEC dbo.Workflow_UpdateDocumentCurrentPendingStepId @DocumentId = @DocumentId, @CurrentPendingStepId = @PrevStepId;
                EXEC dbo.Workflow_RecalculateDueDate @DocumentId = @DocumentId;
            END

            SELECT @ERROR_DESC AS Message;
            RETURN -2;
        END

        -- PO already created in SAP: finish the write-back, then wait for SAP approval
        -- (never send it back - a resubmit would create a second PO in SAP)
        BEGIN TRY
            UPDATE dbo.xx_integration_tbl
            SET status = 'P', erp_txn_number = @sap_po_id, error_msg = 'Purchase Order created in SAP, PO ' + @sap_po_id
                + ' - Pending SAP approval (write-back completed after error: ' + @ErrorMessage + ')', last_update_date = GETDATE()
            WHERE record_id = @queue_record_id;

            UPDATE dbo.CostManagement_Commitments
            SET Reference = @sap_po_id
            WHERE Id = @TRAN_ID;

            UPDATE d
            SET d.Field10 = l.po_item
            FROM dbo.CostManagement_CommitmentDetails d
            JOIN dbo.xx_purchaseorder_line_stg_tbl_ob l ON l.commitment_detail_id = d.Id
            WHERE l.hdr_record_id = @hdr_record_id
              AND d.CommitmentId = @TRAN_ID;

            INSERT INTO dbo.xx_sap_po_line_ref_tbl
                (commitment_id, po_number, po_item, change_order_id, change_order_detail_id, creation_date)
            SELECT @TRAN_ID, @sap_po_id, l.po_item, NULL, NULL, GETDATE()
            FROM dbo.xx_purchaseorder_line_stg_tbl_ob l
            WHERE l.hdr_record_id = @hdr_record_id
              AND NOT EXISTS (SELECT 1 FROM dbo.xx_sap_po_line_ref_tbl r
                              WHERE r.commitment_id = @TRAN_ID AND r.po_item = l.po_item);

            SELECT 'Purchase Order created in SAP - Pending SAP approval (write-back completed after error: ' + @ErrorMessage + ')' AS Message,
                   @sap_po_id AS SapPoId, @hdr_record_id AS HdrRecordId;
            RETURN -2;
        END TRY
        BEGIN CATCH
            SET @ErrorMessage = ERROR_MESSAGE();
            SET @ErrorDesc = 'PO ' + @sap_po_id + ' created in SAP but the write-back failed - complete it manually, do not re-send';

            INSERT INTO dbo.xx_int_ErrorLog (ErrorNumber, ErrorProcedure, ErrorLine, ErrorMessage, TranId, ErrorDate, ErrorDesc)
            VALUES (ERROR_NUMBER(), ERROR_PROCEDURE(), ERROR_LINE(), @ErrorMessage, CAST(@TRAN_ID AS VARCHAR(100)), GETDATE(), @ErrorDesc);

            UPDATE dbo.xx_integration_tbl
            SET error_msg = @ErrorDesc + ': ' + @ErrorMessage, last_update_date = GETDATE()
            WHERE record_id = @queue_record_id;

            SELECT @ErrorDesc + ': ' + @ErrorMessage AS Message, @sap_po_id AS SapPoId, @hdr_record_id AS HdrRecordId;
            RETURN -2;
        END CATCH
    END CATCH
END
GO
