USE [PMWeb]
GO

SET ANSI_NULLS ON
GO

SET QUOTED_IDENTIFIER ON
GO

CREATE PROC [dbo].[SHK_INT_POINVOICE_OB_PRC]
    @TRAN_ID  BIGINT,
    @TEST_RUN VARCHAR(1) = NULL
AS
BEGIN
    SET XACT_ABORT ON
    SET NOCOUNT ON

    DECLARE @ERROR_DESC VARCHAR(MAX) = '';
    DECLARE @NL CHAR(2) = CHAR(13) + CHAR(10);
    DECLARE @hdr_record_id BIGINT = 0;
    DECLARE @URL NVARCHAR(500);
    DECLARE @MSG VARCHAR(MAX);
    DECLARE @API_STATUS VARCHAR(1);
    DECLARE @api_error NVARCHAR(2000);
    DECLARE @is_test BIT = CASE WHEN @TEST_RUN = 'X' THEN 1 ELSE 0 END;

    DECLARE @commitment_id BIGINT;
    DECLARE @po_number VARCHAR(20);
    DECLARE @is_voided BIT;
    DECLARE @pi_number BIGINT;
    DECLARE @pi_date DATE;
    DECLARE @pi_text NVARCHAR(40);

    DECLARE @items_total INT;
    DECLARE @items_to_send INT;
    DECLARE @not_sent_lines VARCHAR(MAX);
    DECLARE @bad_lines VARCHAR(MAX);
    DECLARE @posted_list VARCHAR(MAX);
    DECLARE @w_list VARCHAR(MAX);
    DECLARE @done_msg VARCHAR(MAX);

    DECLARE @txn_type VARCHAR(30) = 'ProgressInvoices';
    DECLARE @DocumentId BIGINT;
    DECLARE @CurrStepId BIGINT;
    DECLARE @PrevStepId BIGINT;
    DECLARE @queue_record_id INT;

    DECLARE @ErrorNumber INT;
    DECLARE @ErrorProcedure NVARCHAR(200);
    DECLARE @ErrorLine INT;
    DECLARE @ErrorMessage NVARCHAR(4000);

    DECLARE @BASE_URL NVARCHAR(200) = 'http://Shaker.pmweb.local:8080/SHKRIntegration/api/Outbound/poinvoice';

    DECLARE @items TABLE (
        pi_line_id      BIGINT         NOT NULL,
        po_item         VARCHAR(5)     NULL,
        src             VARCHAR(5)     NULL,
        detail_id       BIGINT         NULL,
        co_detail_id    BIGINT         NULL,
        amount          DECIMAL(19, 5) NULL,
        gr_price        DECIMAL(19, 2) NULL,
        line_text       NVARCHAR(40)   NULL,
        already_posted  BIT            NULL
    );

    DECLARE @line_error_list VARCHAR(MAX);
    DECLARE @line_errors TABLE (po_item VARCHAR(5) NULL, process_status VARCHAR(1) NULL, error_msg NVARCHAR(2000) NULL);
    DECLARE @posted      TABLE (po_item VARCHAR(5) NULL, doc_no VARCHAR(10) NULL);
    DECLARE @sheet_only  TABLE (po_item VARCHAR(5) NULL, sheet_no VARCHAR(10) NULL);

    BEGIN TRY

        IF @is_test = 0
        BEGIN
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
        END

        DELETE l
        FROM dbo.xx_poinvoice_line_stg_tbl_ob l
        JOIN dbo.xx_poinvoice_hdr_stg_tbl_ob h ON h.record_id = l.hdr_record_id
        WHERE h.pmweb_document_id = @TRAN_ID
          AND NULLIF(LTRIM(RTRIM(l.sap_sheet_no)), '') IS NULL
          AND ISNULL(l.process_status, '') NOT IN ('S', 'W');

        DELETE h
        FROM dbo.xx_poinvoice_hdr_stg_tbl_ob h
        WHERE h.pmweb_document_id = @TRAN_ID
          AND NOT EXISTS (SELECT 1 FROM dbo.xx_poinvoice_line_stg_tbl_ob l WHERE l.hdr_record_id = h.record_id);

        SELECT @commitment_id = h.CommitmentId,
               @is_voided     = ISNULL(h.IsVoided, 0),
               @pi_number     = h.Number,
               @pi_date       = CAST(h.[Date] AS DATE),
               @pi_text       = NULLIF(LTRIM(RTRIM(LEFT(ISNULL(h.Description, ''), 40))), ''),
               @po_number     = NULLIF(LTRIM(RTRIM(c.Reference)), '')
        FROM dbo.CostManagement_ProgressInvoices h
        LEFT JOIN dbo.CostManagement_Commitments c ON c.Id = h.CommitmentId
        WHERE h.Id = @TRAN_ID;

        IF @commitment_id IS NULL
        BEGIN
            SET @ERROR_DESC = 'No CostManagement_ProgressInvoices row (with a Commitment) found for Id ' + CAST(@TRAN_ID AS VARCHAR(20)) + '.';
            GOTO fail_before_sap;
        END

        IF @is_voided = 1
        BEGIN
            SET @ERROR_DESC = 'The Progress Invoice is voided - it is not sent to SAP.';
            GOTO fail_before_sap;
        END

        IF @po_number IS NULL OR LEN(@po_number) > 10
        BEGIN
            SET @ERROR_DESC = 'SAP PO number missing on the Commitment (Reference) - the PO must be created in SAP before it can be invoiced.';
            GOTO fail_before_sap;
        END

        -- Lines NOT sent: adjustment lines, or lines without a Commitment / Change Order line
        SELECT @not_sent_lines = ISNULL(@not_sent_lines + ', ', '') + CAST(d.Id AS VARCHAR(20))
        FROM dbo.CostManagement_ProgressInvoiceDetails d
        LEFT JOIN dbo.CostManagement_CommitmentDetails cd ON cd.Id = NULLIF(d.CommitmentDetailId, 0)
        LEFT JOIN dbo.CostManagement_CommitmentCODetails cod ON cod.Id = NULLIF(d.CommitmentCODetailId, 0)
        WHERE d.ProgressInvoiceId = @TRAN_ID
          AND ISNULL(d.CurrentInvoice, 0) <> 0
          AND (   (cd.Id IS NULL AND cod.Id IS NULL)
               OR ISNULL(d.DocumentAdjustmentId, 0) > 0
               OR ISNULL(cd.DocumentAdjustmentId, 0) > 0
               OR ISNULL(cod.DocumentAdjustmentId, 0) > 0)
        ORDER BY d.Id;

        -- Lines to send: PO lines take the PO item from the Commitment line (Field10),
        -- Change Order lines from the Commitment line they belong to (updated below from xx_sap_po_line_ref_tbl)
        INSERT INTO @items (pi_line_id, po_item, src, detail_id, co_detail_id, amount, gr_price, line_text, already_posted)
        SELECT
            d.Id,
            CASE WHEN cd.Id IS NOT NULL THEN NULLIF(LTRIM(RTRIM(cd.Field10)), '')
                 ELSE NULLIF(LTRIM(RTRIM(cdo.Field10)), '') END,
            CASE WHEN cd.Id IS NOT NULL THEN 'PO' ELSE 'CO' END,
            CASE WHEN cd.Id IS NOT NULL THEN cd.Id ELSE cod.CommitmentDetailId END,
            cod.Id,
            CAST(d.CurrentInvoice AS DECIMAL(19, 5)),
            ROUND(CAST(d.CurrentInvoice AS DECIMAL(19, 5)), 2),
            NULLIF(RTRIM(LEFT(LTRIM(RTRIM(ISNULL(d.Description, ''))), 40)), ''),
            0
        FROM dbo.CostManagement_ProgressInvoiceDetails d
        LEFT JOIN dbo.CostManagement_CommitmentDetails cd
               ON cd.Id = NULLIF(d.CommitmentDetailId, 0) AND cd.CommitmentId = @commitment_id
        LEFT JOIN dbo.CostManagement_CommitmentCODetails cod
               ON cod.Id = NULLIF(d.CommitmentCODetailId, 0)
        LEFT JOIN dbo.CostManagement_CommitmentDetails cdo
               ON cdo.Id = NULLIF(cod.CommitmentDetailId, 0) AND cdo.CommitmentId = @commitment_id
        WHERE d.ProgressInvoiceId = @TRAN_ID
          AND ISNULL(d.CurrentInvoice, 0) <> 0
          AND (cd.Id IS NOT NULL OR cod.Id IS NOT NULL)
          AND ISNULL(d.DocumentAdjustmentId, 0) = 0
          AND ISNULL(cd.DocumentAdjustmentId, 0) = 0
          AND ISNULL(cod.DocumentAdjustmentId, 0) = 0;

        -- Change Order lines: the PO item SAP gave the Change Order line (newest row) wins, when it is filled
        UPDATE i
        SET po_item = LTRIM(RTRIM(r.po_item))
        FROM @items i
        JOIN dbo.xx_sap_po_line_ref_tbl r ON r.commitment_id = @commitment_id AND r.change_order_detail_id = i.co_detail_id
        WHERE i.src = 'CO'
          AND NULLIF(LTRIM(RTRIM(r.po_item)), '') IS NOT NULL
          AND r.record_id = (SELECT MAX(r2.record_id)
                             FROM dbo.xx_sap_po_line_ref_tbl r2
                             WHERE r2.commitment_id = @commitment_id
                               AND r2.change_order_detail_id = i.co_detail_id);

        SELECT @items_total = COUNT(*) FROM @items;

        IF @items_total = 0
        BEGIN
            SET @done_msg = 'Progress Invoice has no invoiced lines to send to SAP'
                + CASE WHEN @not_sent_lines IS NOT NULL THEN ' (not sent: adjustment lines or lines without a Commitment line, Progress Invoice line Id ' + @not_sent_lines + ')' ELSE '' END
                + '.';
            GOTO complete_workflow;
        END

        -- Check 1: every line needs a PO item
        SELECT @bad_lines = ISNULL(@bad_lines + @NL, '')
               + 'SAP PO item not found for Progress Invoice line ' + CAST(i.pi_line_id AS VARCHAR(20))
               + ' - the Commitment line has no PO item (Field10) or the Change Order line is not in xx_sap_po_line_ref_tbl.'
        FROM @items i
        WHERE i.po_item IS NULL
        ORDER BY i.pi_line_id;

        -- Check 2: no credit (negative amount)
        SELECT @bad_lines = ISNULL(@bad_lines + @NL, '')
               + 'PO item ' + i.po_item + ', Progress Invoice line ' + CAST(i.pi_line_id AS VARCHAR(20))
               + ': a credit (negative amount) cannot be sent as a service entry sheet.'
        FROM @items i
        WHERE i.po_item IS NOT NULL AND i.amount < 0
        ORDER BY i.pi_line_id;

        -- Check 3: amount must not be 0.00 after rounding
        SELECT @bad_lines = ISNULL(@bad_lines + @NL, '')
               + 'PO item ' + i.po_item + ', Progress Invoice line ' + CAST(i.pi_line_id AS VARCHAR(20))
               + ': the invoiced amount is 0.00 after rounding to 2 decimals.'
        FROM @items i
        WHERE i.po_item IS NOT NULL AND i.amount > 0 AND ISNULL(i.gr_price, 0) <= 0
        ORDER BY i.pi_line_id;

        IF @bad_lines IS NOT NULL
        BEGIN
            SET @ERROR_DESC = @bad_lines;
            GOTO fail_before_sap;
        END

        UPDATE i
        SET already_posted = 1
        FROM @items i
        WHERE EXISTS (
            SELECT 1
            FROM dbo.xx_poinvoice_line_stg_tbl_ob l
            JOIN dbo.xx_poinvoice_hdr_stg_tbl_ob h ON h.record_id = l.hdr_record_id
            WHERE h.pmweb_document_id = @TRAN_ID
              AND ISNULL(h.test_run, '') <> 'X'
              AND l.po_item = i.po_item
              AND (NULLIF(LTRIM(RTRIM(l.sap_sheet_no)), '') IS NOT NULL OR l.process_status IN ('S', 'W')));

        SELECT @items_to_send = COUNT(*) FROM @items WHERE already_posted = 0;

        IF @items_to_send = 0
        BEGIN
            IF @is_test = 1
            BEGIN
                SELECT 'Test run: every PO item of this Progress Invoice is already posted in SAP - nothing to check.' AS Message;
                RETURN 0;
            END
            SET @done_msg = 'Every PO item of this Progress Invoice is already posted in SAP.';
            GOTO complete_workflow;
        END

        INSERT INTO dbo.xx_poinvoice_hdr_stg_tbl_ob
            (pmweb_document_id, commitment_id, po_number, test_run, process_status, creation_date, last_update_date)
        VALUES
            (@TRAN_ID, @commitment_id, @po_number, CASE WHEN @is_test = 1 THEN 'X' END, 'N', GETDATE(), GETDATE());

        SET @hdr_record_id = SCOPE_IDENTITY();

        INSERT INTO dbo.xx_poinvoice_line_stg_tbl_ob
            (hdr_record_id, commitment_detail_id, po_item, short_text, line_short_text, gr_price, ext_line, quantity,
             post_date, doc_date, ref_date, begdate, enddate, ext_number, ref_doc_no,
             acceptance, auto_invoice, fin_entry, location, person_int, person_ext,
             process_status, creation_date, last_update_date,
             attribute1, attribute2, attribute3, attribute4)
        SELECT
            @hdr_record_id,
            i.detail_id,
            i.po_item,
            @pi_text,
            i.line_text,
            i.gr_price,
            NULL,
            NULL,
            NULL, @pi_date, NULL, NULL, NULL,
            CASE WHEN @pi_number IS NOT NULL THEN CAST(@pi_number AS VARCHAR(16)) END,
            NULL,
            NULL, NULL, NULL, NULL, NULL, NULL,
            'N', GETDATE(), GETDATE(),
            i.src,
            CAST(i.co_detail_id AS NVARCHAR(150)),
            CAST(i.amount AS NVARCHAR(150)),
            CAST(i.pi_line_id AS NVARCHAR(150))
        FROM @items i
        WHERE i.already_posted = 0
        ORDER BY i.po_item, i.pi_line_id;

        SELECT @URL = CONCAT(@BASE_URL, '?recordId=', @hdr_record_id);

        EXEC dbo.SHK_INT_APICALL_PRC @URL = @URL, @MSG = @MSG OUTPUT;

        SELECT @API_STATUS = process_status, @api_error = error_msg
        FROM dbo.xx_poinvoice_hdr_stg_tbl_ob
        WHERE record_id = @hdr_record_id;

        IF @is_test = 1
        BEGIN
            SELECT CASE WHEN @API_STATUS = 'T' THEN 'Test run passed - SAP checked every PO item, nothing was posted.'
                        ELSE 'Test run: ' + ISNULL(@api_error, 'the API did not return a result. Raw API response: ' + ISNULL(@MSG, '(empty)')) END AS Message,
                   @hdr_record_id AS HdrRecordId;
            RETURN CASE WHEN @API_STATUS = 'T' THEN 0 ELSE -2 END;
        END

        IF @API_STATUS = 'S'
        BEGIN
            SET @done_msg = 'PO invoice posted in SAP.';
            GOTO complete_workflow;
        END

        SET @ERROR_DESC = CASE WHEN @API_STATUS IN ('E', 'W') THEN ISNULL(@api_error, 'PO invoice API returned status ' + @API_STATUS + '.')
                               ELSE 'PO invoice API call did not return a result. Raw API response: ' + ISNULL(@MSG, '(empty)') END;

        -- SAP message per PO item (one row per PO item: every line of a PO item gets the same result)
        INSERT INTO @line_errors (po_item, process_status, error_msg)
        SELECT DISTINCT l.po_item, l.process_status, ISNULL(l.error_msg, '')
        FROM dbo.xx_poinvoice_line_stg_tbl_ob l
        WHERE l.hdr_record_id = @hdr_record_id AND l.process_status IN ('E', 'W');

        SELECT @line_error_list = ISNULL(@line_error_list + @NL, '')
               + 'PO item ' + e.po_item + ' [' + e.process_status + ']: ' + e.error_msg
        FROM @line_errors e
        ORDER BY e.po_item;

        IF @line_error_list IS NOT NULL
            SET @ERROR_DESC = @ERROR_DESC + @NL + @line_error_list;

        -- SAP documents already posted for this Progress Invoice (not test runs)
        INSERT INTO @posted (po_item, doc_no)
        SELECT DISTINCT l.po_item, ISNULL(NULLIF(l.sap_inv_doc_no, ''), l.sap_sheet_no)
        FROM dbo.xx_poinvoice_line_stg_tbl_ob l
        JOIN dbo.xx_poinvoice_hdr_stg_tbl_ob h ON h.record_id = l.hdr_record_id
        WHERE h.pmweb_document_id = @TRAN_ID AND ISNULL(h.test_run, '') <> 'X'
          AND NULLIF(LTRIM(RTRIM(l.sap_sheet_no)), '') IS NOT NULL;

        SELECT @posted_list = ISNULL(@posted_list + ', ', '') + p.doc_no
        FROM @posted p
        ORDER BY p.po_item;

        IF @posted_list IS NOT NULL
            SET @ERROR_DESC = @ERROR_DESC + @NL + 'Already posted in SAP (not sent again on resubmit): ' + @posted_list + '.';

        UPDATE dbo.xx_integration_tbl
        SET status = 'E', error_msg = @ERROR_DESC, erp_txn_number = LEFT(@posted_list, 150), last_update_date = GETDATE()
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

        SELECT @ERROR_DESC AS Message, @hdr_record_id AS HdrRecordId;
        RETURN -2;

        complete_workflow:

        -- SAP documents posted for this Progress Invoice (not test runs)
        INSERT INTO @posted (po_item, doc_no)
        SELECT DISTINCT l.po_item, ISNULL(NULLIF(l.sap_inv_doc_no, ''), l.sap_sheet_no)
        FROM dbo.xx_poinvoice_line_stg_tbl_ob l
        JOIN dbo.xx_poinvoice_hdr_stg_tbl_ob h ON h.record_id = l.hdr_record_id
        WHERE h.pmweb_document_id = @TRAN_ID AND ISNULL(h.test_run, '') <> 'X'
          AND NULLIF(LTRIM(RTRIM(l.sap_sheet_no)), '') IS NOT NULL;

        SELECT @posted_list = ISNULL(@posted_list + ', ', '') + p.doc_no
        FROM @posted p
        ORDER BY p.po_item;

        -- Entry sheets posted WITHOUT invoice (status W)
        INSERT INTO @sheet_only (po_item, sheet_no)
        SELECT DISTINCT l.po_item, ISNULL(l.sap_sheet_no, '?')
        FROM dbo.xx_poinvoice_line_stg_tbl_ob l
        JOIN dbo.xx_poinvoice_hdr_stg_tbl_ob h ON h.record_id = l.hdr_record_id
        WHERE h.pmweb_document_id = @TRAN_ID AND ISNULL(h.test_run, '') <> 'X'
          AND l.process_status = 'W';

        SELECT @w_list = ISNULL(@w_list + ', ', '') + 'PO item ' + w.po_item + ' (sheet ' + w.sheet_no + ')'
        FROM @sheet_only w
        ORDER BY w.po_item;

        SET @done_msg = @done_msg
            + CASE WHEN @posted_list IS NOT NULL THEN ' SAP invoice / sheet: ' + @posted_list + '.' ELSE '' END
            + CASE WHEN @w_list IS NOT NULL THEN ' Entry sheet posted WITHOUT invoice - post the invoice in SAP by hand: ' + @w_list + '.' ELSE '' END
            + CASE WHEN @not_sent_lines IS NOT NULL AND @items_total > 0 THEN ' Not sent (adjustment lines or lines without a Commitment line): Progress Invoice line Id ' + @not_sent_lines + '.' ELSE '' END;

        UPDATE dbo.xx_integration_tbl
        SET status = 'S', error_msg = @done_msg, erp_txn_number = LEFT(@posted_list, 150), last_update_date = GETDATE()
        WHERE record_id = @queue_record_id;

        IF @DocumentId IS NOT NULL
        BEGIN
            EXEC dbo.Workflow_ExecuteDocumentAction
                @StepActionGUID = '00000000-0000-0000-0000-000000000000'
                ,@ActionTypeId = 7
                ,@DeliveredToStepId = 0
                ,@DelegateToIds = N'0'
                ,@TeamInputIds = N'0'
                ,@DocumentId = @DocumentId
                ,@ActionComment = @done_msg
                ,@UserId = 5
                ,@TeamInputCanEditRecord = 0
                ,@TeamInputCanEditNotes = 0
                ,@TeamInputCanEditAttachments = 0
                ,@ActionSource = N'Website';

            EXEC dbo.Workflow_CalculateCurrentPendingStepId @DocumentId = @DocumentId;
            EXEC dbo.Workflow_UpdateDocumentCurrentPendingStepId @DocumentId = @DocumentId, @CurrentPendingStepId = 0;
            EXEC dbo.Workflow_UpdateWorkflowDocumentStatus @DocumentId = @DocumentId, @ActionTypeId = 7, @StepId = @CurrStepId, @UserId = 5, @ChangeLastAction = 0;
        END

        SELECT @done_msg AS Message, @hdr_record_id AS HdrRecordId;
        RETURN 0;

        fail_before_sap:

        IF @is_test = 1
        BEGIN
            SELECT 'Test run not sent: ' + @ERROR_DESC AS Message;
            RETURN -1;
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
        RETURN -1;

    END TRY
    BEGIN CATCH
        SET @ErrorNumber = ERROR_NUMBER();
        SET @ErrorProcedure = ERROR_PROCEDURE();
        SET @ErrorLine = ERROR_LINE();
        SET @ErrorMessage = ERROR_MESSAGE();
        SET @ERROR_DESC = 'Unexpected exception in PO invoice procedure: ' + @ErrorMessage;

        INSERT INTO dbo.xx_int_ErrorLog (ErrorNumber, ErrorProcedure, ErrorLine, ErrorMessage, TranId, ErrorDate, ErrorDesc)
        VALUES (@ErrorNumber, @ErrorProcedure, @ErrorLine, @ErrorMessage, CAST(@TRAN_ID AS VARCHAR(100)), GETDATE(), 'Unexpected exception in PO invoice procedure');

        IF @hdr_record_id > 0
            UPDATE dbo.xx_poinvoice_line_stg_tbl_ob
            SET process_status = 'E', error_msg = LEFT(@ERROR_DESC, 2000), last_update_date = GETDATE()
            WHERE hdr_record_id = @hdr_record_id AND process_status = 'N'
              AND NULLIF(LTRIM(RTRIM(sap_sheet_no)), '') IS NULL;

        IF @is_test = 0
        BEGIN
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
        END

        SELECT @ERROR_DESC AS Message;
        RETURN -2;
    END CATCH

    SET NOCOUNT OFF
END
GO
