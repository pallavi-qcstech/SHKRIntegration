USE [PMWeb]
GO

SET ANSI_NULLS ON
GO

SET QUOTED_IDENTIFIER ON
GO

/*
Change Log
03/11/26 - Pallavi M - New procedure
04/11/26 - Pallavi M - Delete (DeleteInd) and account / WBS change on existing items removed (out of scope);
                       WBS / cost-code difference and new total 0 rejected
04/11/26 - Pallavi M - Delete re-added as a line-level delete box (DeleteInd X); CO header delivery date
                       sent on every ADD / UPDATE line
04/11/26 - Pallavi M - VO line link : CommitmentDetailId only (CommitmentCoDetailId no longer used);
                       new lines must have a distinct Cost Code + Description + WBS (RETURN -1)
04/11/26 - Pallavi M - Linked line check : cost code only (WBS difference no longer rejected)
05/11/26 - Pallavi M - Only the total quantity is staged (qty_delta / prior_quantity removed);
                       the quantity checks read the staged total
05/11/26 - Pallavi M - Next new item number read from xx_sap_po_line_ref_tbl only (PO Create now writes
                       its items there; CommitmentDetails.Field10 no longer read for it[To be verified]
06/11/26 - Pallavi M - Delete box = CommitmentCODetails.Field1 ('True' = delete), also for the
                       "already deleted by an earlier VO" check
11/11/26 - Pallavi M - Delivery date from the Change Order header (CommitmentCOs.SpecField1) instead of
                       the Commitment; mandatory on every Change Order, invalid or past date rejected (-1)
12/11/26 - Pallavi M - ADD lines: mat_grp from the PreBid the PO's PR was created from
                       (Estimate_PreBids.SpecField3, as PO Create) instead of 'S000001'; blank rejected (-1).
                       A new item has no PR item behind it, so this is for consistency with the PO's
                       other items (no SAP "differs from PR" warning involved). 
17/12/26 - Pallavi M - PR integration dropped by the client (PO only). The PR mentions in the entries
                       above are history; this procedure reads no PR data.
*/

CREATE PROC [dbo].[SHK_INT_CHANGEORDER_OB_PRC]
    @TRAN_ID BIGINT   -- dbo.CostManagement_CommitmentCOs.Id
AS
BEGIN
    SET XACT_ABORT ON
    SET NOCOUNT ON

    DECLARE @ERROR_DESC VARCHAR(MAX) = '';
    DECLARE @rc INT = -1;                   -- return code of the reject exit: -1 rejected, -2 SAP call failed
    DECLARE @hdr_record_id BIGINT = 0;
    DECLARE @URL NVARCHAR(500);
    DECLARE @MSG VARCHAR(MAX);

    DECLARE @API_STATUS VARCHAR(1);
    DECLARE @sap_po_id VARCHAR(20);
    DECLARE @con_error VARCHAR(MAX);

    DECLARE @commitment_id BIGINT;
    DECLARE @po_number NVARCHAR(255);
    DECLARE @existing_co NVARCHAR(255);
    DECLARE @waiting_co NVARCHAR(60);      -- RecordNumber of another Change Order of the PO waiting for SAP approval
    DECLARE @max_po_item INT;
    DECLARE @po_hdr_record_id BIGINT;
    DECLARE @tax_code NVARCHAR(200);
    DECLARE @CountedCo TABLE (Id BIGINT PRIMARY KEY);   -- earlier Change Orders of the PO that count in the total
    DECLARE @bad_lines VARCHAR(MAX);
    DECLARE @list VARCHAR(MAX);
    DECLARE @NL CHAR(2) = CHAR(13) + CHAR(10);
    DECLARE @ItemText TABLE (commitment_detail_id BIGINT PRIMARY KEY, item_text NVARCHAR(40));   -- text each PO item has now

    DECLARE @sent_count INT;                -- sends of this Change Order that reached SAP (staged header with a SAP PO number)
    DECLARE @rejected_count INT;            -- SAP rejections of this Change Order (queue rows with erp_approval_status 'Rejected')
    DECLARE @txn_type VARCHAR(30) = 'CommitmentCOs';
    DECLARE @DocumentId BIGINT;
    DECLARE @CurrStepId BIGINT;
    DECLARE @PrevStepId BIGINT;
    DECLARE @queue_record_id INT;

    DECLARE @ErrorMessage NVARCHAR(4000);
    DECLARE @ErrorDesc NVARCHAR(4000);

    DECLARE @BASE_URL NVARCHAR(200) = 'http://Shaker.pmweb.local:8080/SHKRIntegration/api/Outbound/changeorder';

    BEGIN TRY

        -- 1. Remove earlier failed staging rows of this Change Order (a header with a SAP PO number is kept)
        DELETE FROM dbo.xx_changeorder_line_stg_tbl_ob
        WHERE hdr_record_id IN (
            SELECT h.record_id
            FROM dbo.xx_changeorder_hdr_stg_tbl_ob h
            WHERE h.change_order_id = @TRAN_ID
              AND h.process_status <> 'S'
              AND NULLIF(LTRIM(RTRIM(h.sap_po_id)), '') IS NULL
        );

        DELETE FROM dbo.xx_changeorder_hdr_stg_tbl_ob
        WHERE change_order_id = @TRAN_ID
          AND process_status <> 'S'
          AND NULLIF(LTRIM(RTRIM(sap_po_id)), '') IS NULL;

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

        -- 3. The Change Order must have lines
        IF NOT EXISTS (SELECT 1 FROM dbo.CostManagement_CommitmentCODetails WHERE CommitmentCOId = @TRAN_ID)
        BEGIN
            SET @ERROR_DESC = 'CostManagement_CommitmentCOs ' + CAST(@TRAN_ID AS VARCHAR(20)) + ' has no CostManagement_CommitmentCODetails lines.';
            GOTO RejectChangeOrder;
        END

        -- 4. Duplicate guard: this Change Order must not be sent to SAP twice
        SELECT @existing_co = NULLIF(LTRIM(RTRIM(Reference)), '')
        FROM dbo.CostManagement_CommitmentCOs
        WHERE Id = @TRAN_ID;

        IF @existing_co IS NULL
            SELECT TOP 1 @existing_co = LTRIM(RTRIM(h.sap_po_id))
            FROM dbo.xx_changeorder_hdr_stg_tbl_ob h
            WHERE h.change_order_id = @TRAN_ID
              AND NULLIF(LTRIM(RTRIM(h.sap_po_id)), '') IS NOT NULL
            ORDER BY h.record_id DESC;

        -- This Change Order was rejected in SAP (and PMWeb recorded the reject) and has not been sent to SAP
        -- again since: it may be resent. SAP's answer is on its queue row (written by SHK_INT_APPROVE_PO_IB_PRC,
        -- kept by SHK_INT_START_INTEGRATION).
        -- "Not sent again since" = every send that reached SAP got a SAP rejection (more sends than rejections =
        -- a send is still waiting, approved or was interrupted, so no resend).
        IF @existing_co IS NOT NULL
           AND EXISTS (SELECT 1 FROM dbo.xx_integration_tbl
                       WHERE tran_type = @txn_type
                         AND tran_id = @TRAN_ID
                         AND status = 'E'
                         AND erp_approval_status = 'Rejected')
        BEGIN
            SELECT @sent_count = COUNT(*)
            FROM dbo.xx_changeorder_hdr_stg_tbl_ob
            WHERE change_order_id = @TRAN_ID
              AND NULLIF(LTRIM(RTRIM(sap_po_id)), '') IS NOT NULL;

            SELECT @rejected_count = COUNT(*)
            FROM dbo.xx_integration_tbl
            WHERE tran_type = @txn_type
              AND tran_id = @TRAN_ID
              AND erp_approval_status = 'Rejected';

            IF @sent_count <= @rejected_count
                SET @existing_co = NULL;
        END

        -- Pending SAP approval: only this run's queue row is closed, the workflow stays where it is
        IF @existing_co IS NOT NULL
           AND EXISTS (SELECT 1 FROM dbo.xx_integration_tbl
                       WHERE tran_id = @TRAN_ID AND tran_type = @txn_type AND status = 'P')
        BEGIN
            SET @ERROR_DESC = 'This Change Order was already sent to SAP (PO ' + @existing_co + ') and is Pending SAP approval - not sent again.';

            UPDATE dbo.xx_integration_tbl
            SET status = 'E', error_msg = @ERROR_DESC, last_update_date = GETDATE()
            WHERE record_id = @queue_record_id;

            SELECT @ERROR_DESC AS Message;
            RETURN -1;
        END

        IF @existing_co IS NOT NULL
        BEGIN
            SET @ERROR_DESC = 'This Change Order was already sent to SAP (PO ' + @existing_co + ') - not sent again.';
            GOTO RejectChangeOrder;
        END

        -- 5. The PO (Commitment) must be created AND approved in SAP.
        --    SAP's answer is on the PO's queue row (written by SHK_INT_APPROVE_PO_IB_PRC):
        --    erp_approval_status 'Approved' (status S) / 'Rejected' / empty = still waiting for SAP
        SELECT @commitment_id = c.Id,
               @po_number = NULLIF(LTRIM(RTRIM(c.Reference)), ''),
               @tax_code = LTRIM(RTRIM(LEFT(c.SpecField1, CHARINDEX('-', c.SpecField1 + '-') - 1)))
        FROM dbo.CostManagement_CommitmentCOs co
        JOIN dbo.CostManagement_Commitments c ON c.Id = co.CommitmentId
        WHERE co.Id = @TRAN_ID;

        IF @po_number IS NULL
        BEGIN
            SET @ERROR_DESC = 'The PO of this Change Order was not created in SAP (no SAP PO number).';
            GOTO RejectChangeOrder;
        END

        IF EXISTS (SELECT 1 FROM dbo.xx_integration_tbl
                   WHERE tran_type = 'Commitments'
                     AND tran_id = @commitment_id
                     AND erp_approval_status = 'Rejected'
                     AND LTRIM(RTRIM(erp_txn_number)) = @po_number)
        BEGIN
            SET @ERROR_DESC = 'The PO of this Change Order (PO ' + @po_number + ') was rejected in SAP - no Change Order allowed.';
            GOTO RejectChangeOrder;
        END

        IF NOT EXISTS (SELECT 1 FROM dbo.xx_integration_tbl
                       WHERE tran_type = 'Commitments'
                         AND tran_id = @commitment_id
                         AND erp_approval_status = 'Approved'
                         AND status = 'S'
                         AND LTRIM(RTRIM(erp_txn_number)) = @po_number)
        BEGIN
            SET @ERROR_DESC = 'The PO of this Change Order (PO ' + @po_number + ') is still waiting for SAP approval - send the Change Order after SAP approves the PO.';
            GOTO RejectChangeOrder;
        END

        -- No other Change Order of this PO may still be waiting for SAP approval (user decision 21.12):
        -- its queue row is P (sent to SAP) and SAP has not answered yet
        SELECT TOP 1 @waiting_co = oc.RecordNumber
        FROM dbo.CostManagement_CommitmentCOs oc
        JOIN dbo.xx_integration_tbl q ON q.tran_id = oc.Id AND q.tran_type = 'CommitmentCOs'
        WHERE oc.CommitmentId = @commitment_id
          AND oc.Id <> @TRAN_ID
          AND q.status = 'P'
          AND ISNULL(q.erp_approval_status, '') = ''
        ORDER BY oc.Id;

        IF @waiting_co IS NOT NULL
        BEGIN
            SET @ERROR_DESC = 'Change Order ' + @waiting_co + ' of this PO (PO ' + @po_number + ') is still waiting for SAP approval - send this Change Order after SAP approves it.';
            GOTO RejectChangeOrder;
        END

        -- The values the PO was sent to SAP with (its successful PO staging row)
        SELECT TOP 1 @po_hdr_record_id = h.record_id
        FROM dbo.xx_purchaseorder_hdr_stg_tbl_ob h
        WHERE h.commitment_id = @commitment_id
          AND h.process_status = 'S'
          AND LTRIM(RTRIM(h.sap_po_id)) = @po_number
        ORDER BY h.record_id DESC;

        IF @po_hdr_record_id IS NULL
        BEGIN
            SET @ERROR_DESC = 'The values the PO was created with in SAP (PO ' + @po_number
                + ') were not found in the PO staging table, so the Change Order cannot be built.';
            GOTO RejectChangeOrder;
        END

        -- 6. Delete box ticked (Field1 = 'True'): deleting a PO line is not supported
        SET @bad_lines = NULL;

        SELECT @bad_lines = ISNULL(@bad_lines + ', ', '') + CAST(LineNumber AS VARCHAR(10))
        FROM dbo.CostManagement_CommitmentCODetails
        WHERE CommitmentCOId = @TRAN_ID
          AND UPPER(LTRIM(RTRIM(ISNULL(Field1, '')))) = 'TRUE'
        ORDER BY LineNumber;

        IF @bad_lines IS NOT NULL
        BEGIN
            SET @ERROR_DESC = 'Line(s) ' + @bad_lines
                + ': deleting a PO line through a Change Order is not supported - untick the delete box. Nothing was sent to SAP.';
            GOTO RejectChangeOrder;
        END

        -- 7. Stage header + lines
        -- Highest SAP item number of the PO (PO Create and earlier Change Orders write them to xx_sap_po_line_ref_tbl).
        -- Only this PO number: a PO resent after a SAP rejection is a new PO with its own items.
        SELECT @max_po_item = MAX(TRY_CAST(r.po_item AS INT))
        FROM dbo.xx_sap_po_line_ref_tbl r
        WHERE r.commitment_id = @commitment_id
          AND r.po_number = @po_number;

        INSERT INTO dbo.xx_changeorder_hdr_stg_tbl_ob
            (po_number, sap_po_id, change_order_id,
             comp_code, doc_type, vendor, purch_org, pur_group, currency,
             process_status, operation_flag, creation_date, last_update_date)
        SELECT
            @po_number,
            NULL,
            co.Id,
            ph.comp_code, ph.doc_type, ph.vendor, ph.purch_org, ph.pur_group, ph.currency,
            'N', 'U', GETDATE(), GETDATE()
        FROM dbo.CostManagement_CommitmentCOs co
        JOIN dbo.xx_purchaseorder_hdr_stg_tbl_ob ph ON ph.record_id = @po_hdr_record_id
        WHERE co.Id = @TRAN_ID;

        SET @hdr_record_id = SCOPE_IDENTITY();

        -- SAP tax code for new lines: only a 2-character code is valid
        IF LEN(@tax_code) <> 2
            SET @tax_code = NULL;

        -- Earlier Change Orders of this PO that count in the new total (amount and text): approved in PMWeb
        -- (DocStatusId 5), or already accepted by SAP (staged S with a PO number) - but never one that SAP
        -- rejected and that was not sent to SAP again after the reject (user decisions 21.12 and 22.12)
        INSERT INTO @CountedCo (Id)
        SELECT oc.Id
        FROM dbo.CostManagement_CommitmentCOs oc
        WHERE oc.CommitmentId = @commitment_id
          AND oc.Id <> @TRAN_ID
          AND (oc.DocStatusId = 5
               OR EXISTS (SELECT 1 FROM dbo.xx_changeorder_hdr_stg_tbl_ob h
                          WHERE h.change_order_id = oc.Id
                            AND h.process_status = 'S'
                            AND NULLIF(LTRIM(RTRIM(h.sap_po_id)), '') IS NOT NULL))
          -- not rejected in SAP, or sent to SAP again after its rejection(s) (more sends than rejections)
          AND ((SELECT COUNT(*) FROM dbo.xx_integration_tbl q
                WHERE q.tran_type = 'CommitmentCOs' AND q.tran_id = oc.Id AND q.erp_approval_status = 'Rejected') = 0
               OR (SELECT COUNT(*) FROM dbo.xx_integration_tbl q
                   WHERE q.tran_type = 'CommitmentCOs' AND q.tran_id = oc.Id AND q.erp_approval_status = 'Rejected')
                  < (SELECT COUNT(*) FROM dbo.xx_changeorder_hdr_stg_tbl_ob h
                     WHERE h.change_order_id = oc.Id AND NULLIF(LTRIM(RTRIM(h.sap_po_id)), '') IS NOT NULL));

        -- Text each PO item has now: the PO text ...
        INSERT INTO @ItemText (commitment_detail_id, item_text)
        SELECT pd.Id, LEFT(LTRIM(RTRIM(ISNULL(pl.short_text, ''))), 40)
        FROM dbo.CostManagement_CommitmentDetails pd
        LEFT JOIN dbo.xx_purchaseorder_line_stg_tbl_ob pl
               ON pl.hdr_record_id = @po_hdr_record_id
              AND pl.commitment_detail_id = pd.Id
        WHERE pd.CommitmentId = @commitment_id;

        -- ... unless an earlier counted Change Order changed it (latest one wins)
        UPDATE t
        SET t.item_text = ISNULL((SELECT TOP 1 LEFT(LTRIM(RTRIM(o.Description)), 40)
                                  FROM dbo.CostManagement_CommitmentCODetails o
                                  JOIN @CountedCo oc ON oc.Id = o.CommitmentCOId
                                  WHERE o.CommitmentDetailId = t.commitment_detail_id
                                    AND LTRIM(RTRIM(ISNULL(o.Description, ''))) <> ''
                                  ORDER BY oc.Id DESC, o.Id DESC), t.item_text)
        FROM @ItemText t;

        -- Step 1: stage every Change Order line with the values of a NEW PO item.
        --         ADD = line not linked to a PO line; it gets the next item number (highest SAP item + 10, + 20, ...)
        INSERT INTO dbo.xx_changeorder_line_stg_tbl_ob
            (hdr_record_id, line_action, po_item, item_cat, short_text, mat_grp, plant, quantity,
             po_unit, net_price, tax_code, acctasscat,
             wbs_element, gl_account, network, activity,
             change_order_detail_id,
             process_status, operation_flag, creation_date, last_update_date)
        SELECT
            @hdr_record_id,
            CASE WHEN ISNULL(l.CommitmentDetailId, 0) > 0 THEN 'UPDATE' ELSE 'ADD' END,
            CASE WHEN ISNULL(l.CommitmentDetailId, 0) = 0
                 THEN RIGHT('00000' + CAST(ISNULL(@max_po_item, 0)
                          + 10 * ROW_NUMBER() OVER (PARTITION BY CASE WHEN ISNULL(l.CommitmentDetailId, 0) > 0 THEN 1 ELSE 0 END
                                                    ORDER BY l.LineNumber, l.Id)
                          AS VARCHAR(5)), 5)
            END,
            '9',                                   -- item_cat: service
            LEFT(LTRIM(RTRIM(ISNULL(l.Description, ''))), 40),
            'S000001',                             -- mat_grp
            pgm.SpecField1,                        -- plant
            1,                                     -- quantity (limit PO)
            LTRIM(RTRIM(LEFT(uom.UOM, CHARINDEX(' - ', uom.UOM + ' - ') - 1))),
            ROUND(ISNULL(l.AmountApproved, 0), 2), -- limit of the new item
            @tax_code,
            'P',
            '',                                    -- wbs_element
            pgm.SpecField6,                        -- gl_account
            '',                                    -- network: filled below
            '',                                    -- activity: filled below
            l.Id,
            'N', 'U', GETDATE(), GETDATE()
        FROM dbo.CostManagement_CommitmentCODetails l
        JOIN dbo.CostManagement_Commitments c ON c.Id = @commitment_id
        JOIN dbo.Projects proj ON proj.Id = c.ProjectId
        JOIN dbo.Programs pgm ON pgm.Id = proj.ProgramId
        LEFT JOIN dbo.UOM uom ON uom.Id = l.UOMId
        WHERE l.CommitmentCOId = @TRAN_ID;

        -- No rows when the project has no Program
        IF @@ROWCOUNT = 0
        BEGIN
            SET @ERROR_DESC = 'No line rows staged for Change Order ' + CAST(@TRAN_ID AS VARCHAR(20)) + ' (record_id=' + CAST(@hdr_record_id AS VARCHAR(20)) + ').';
            GOTO RejectChangeOrder;
        END

        -- Change Order resent after a SAP rejection: a new item it already added to the PO (SAP keeps it)
        -- keeps that SAP item number, so the resend changes the item instead of adding it a second time
        UPDATE s
        SET s.po_item = r.po_item
        FROM dbo.xx_changeorder_line_stg_tbl_ob s
        JOIN dbo.xx_sap_po_line_ref_tbl r
          ON r.change_order_detail_id = s.change_order_detail_id
         AND r.commitment_id = @commitment_id
         AND r.po_number = @po_number
        WHERE s.hdr_record_id = @hdr_record_id
          AND s.line_action = 'ADD';

        -- Step 2: lines linked to a PO line (UPDATE) take the values the PO item was sent to SAP with.
        --         Text: the line's own text; if empty, the text the PO item has now (@ItemText).
        --         When the PO line is not found, po_item stays empty (rejected below).
        UPDATE s
        SET s.po_item      = pl.po_item,
            s.item_cat     = pl.item_cat,
            s.mat_grp      = pl.mat_grp,
            s.plant        = pl.plant,
            s.po_unit      = pl.po_unit,
            s.tax_code     = pl.tax_code,
            s.acctasscat   = pl.acctasscat,
            s.wbs_element  = pl.wbs_element,
            s.gl_account   = pl.gl_account,
            s.network      = pl.network,
            s.activity     = pl.activity,
            s.net_price    = NULL,                 -- new total: step 3
            s.short_text   = CASE WHEN s.short_text <> '' THEN s.short_text ELSE ISNULL(t.item_text, '') END
        FROM dbo.xx_changeorder_line_stg_tbl_ob s
        JOIN dbo.CostManagement_CommitmentCODetails l ON l.Id = s.change_order_detail_id
        LEFT JOIN dbo.CostManagement_CommitmentDetails pd
               ON pd.Id = l.CommitmentDetailId
              AND pd.CommitmentId = @commitment_id
        LEFT JOIN dbo.xx_purchaseorder_line_stg_tbl_ob pl
               ON pl.hdr_record_id = @po_hdr_record_id
              AND pl.commitment_detail_id = pd.Id
        LEFT JOIN @ItemText t ON t.commitment_detail_id = pd.Id
        WHERE s.hdr_record_id = @hdr_record_id
          AND s.line_action = 'UPDATE';

        -- Step 3: new total of each changed PO item
        --         = PO line amount + earlier counted Change Orders on that line + this Change Order
        UPDATE s
        SET s.net_price = ROUND(ISNULL(pd.ExtCost, 0)
                              + ISNULL((SELECT SUM(ISNULL(o.AmountApproved, 0))
                                        FROM dbo.CostManagement_CommitmentCODetails o
                                        JOIN @CountedCo oc ON oc.Id = o.CommitmentCOId
                                        WHERE o.CommitmentDetailId = pd.Id), 0)
                              + ISNULL(l.AmountApproved, 0), 2)
        FROM dbo.xx_changeorder_line_stg_tbl_ob s
        JOIN dbo.CostManagement_CommitmentCODetails l ON l.Id = s.change_order_detail_id
        JOIN dbo.CostManagement_CommitmentDetails pd
          ON pd.Id = l.CommitmentDetailId
         AND pd.CommitmentId = @commitment_id
        WHERE s.hdr_record_id = @hdr_record_id
          AND s.line_action = 'UPDATE'
          AND s.po_item IS NOT NULL;

        -- Step 4: new items (ADD): Network + Activity from the WBS selection:
        --   an Activity is selected (digits only, not 12 long): Activity = it, Network = its parent
        --   a Network is selected (12 digits): Network = it, no Activity (rejected below)
        --   anything else: both stay empty (rejected below)
        UPDATE l
        SET l.activity = w.Code,
            l.network = ISNULL(p.Code, '')
        FROM dbo.xx_changeorder_line_stg_tbl_ob l
        JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
        JOIN dbo.WBS w ON w.Id = NULLIF(d.WBSId, 0)
        LEFT JOIN dbo.WBS p ON p.Id = w.ParentId
        WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'ADD'
          AND w.Code NOT LIKE '%[^0-9]%'
          AND LEN(w.Code) <> 12;

        UPDATE l
        SET l.network = w.Code
        FROM dbo.xx_changeorder_line_stg_tbl_ob l
        JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
        JOIN dbo.WBS w ON w.Id = NULLIF(d.WBSId, 0)
        WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'ADD'
          AND w.Code NOT LIKE '%[^0-9]%'
          AND LEN(w.Code) = 12;

        -- 8. Line checks: each failing check adds one message line "Line(s) 1, 3: ..."
        SET @bad_lines = NULL;

        -- 8.1 Changed line whose PO line has no SAP item number
        SET @list = NULL;
        SELECT @list = ISNULL(@list + ', ', '') + CAST(d.LineNumber AS VARCHAR(10))
        FROM dbo.xx_changeorder_line_stg_tbl_ob l
        JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
        WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'UPDATE' AND l.po_item IS NULL
        ORDER BY d.LineNumber;
        IF @list IS NOT NULL
            SET @bad_lines = ISNULL(@bad_lines + @NL, '') + 'Line(s) ' + @list + ': the PO line it changes was not found among the PO lines sent to SAP (no SAP item number).';

        -- 8.2 Changed line with a different cost code than its PO line
        SET @list = NULL;
        SELECT @list = ISNULL(@list + ', ', '') + CAST(d.LineNumber AS VARCHAR(10))
        FROM dbo.xx_changeorder_line_stg_tbl_ob l
        JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
        JOIN dbo.CostManagement_CommitmentDetails pd ON pd.Id = d.CommitmentDetailId
        WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'UPDATE' AND l.po_item IS NOT NULL
          AND ISNULL(d.CostCodeId, 0) <> ISNULL(pd.CostCodeId, 0)
        ORDER BY d.LineNumber;
        IF @list IS NOT NULL
            SET @bad_lines = ISNULL(@bad_lines + @NL, '') + 'Line(s) ' + @list + ': the cost code differs from the PO line it changes - lines linked to a PO line must have the same cost code.';

        -- 8.3 New total of the PO item below 0
        SET @list = NULL;
        SELECT @list = ISNULL(@list + ', ', '') + CAST(d.LineNumber AS VARCHAR(10))
        FROM dbo.xx_changeorder_line_stg_tbl_ob l
        JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
        WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'UPDATE' AND l.po_item IS NOT NULL AND l.net_price < 0
        ORDER BY d.LineNumber;
        IF @list IS NOT NULL
            SET @bad_lines = ISNULL(@bad_lines + @NL, '') + 'Line(s) ' + @list + ': the reduction is larger than the value of the PO item.';

        -- 8.4 New total of the PO item exactly 0
        SET @list = NULL;
        SELECT @list = ISNULL(@list + ', ', '') + CAST(d.LineNumber AS VARCHAR(10))
        FROM dbo.xx_changeorder_line_stg_tbl_ob l
        JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
        WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'UPDATE' AND l.po_item IS NOT NULL AND l.net_price = 0
        ORDER BY d.LineNumber;
        IF @list IS NOT NULL
            SET @bad_lines = ISNULL(@bad_lines + @NL, '') + 'Line(s) ' + @list + ': the new value of the PO item would be 0 - not supported.';

        -- 8.5 Changed line with no amount and no new text (same text as the PO item has now)
        SET @list = NULL;
        SELECT @list = ISNULL(@list + ', ', '') + CAST(d.LineNumber AS VARCHAR(10))
        FROM dbo.xx_changeorder_line_stg_tbl_ob l
        JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
        JOIN @ItemText t ON t.commitment_detail_id = d.CommitmentDetailId
        WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'UPDATE' AND l.po_item IS NOT NULL
          AND ISNULL(d.AmountApproved, 0) = 0
          AND (LTRIM(RTRIM(ISNULL(d.Description, ''))) = ''
               OR LEFT(LTRIM(RTRIM(d.Description)), 40) = t.item_text)
        ORDER BY d.LineNumber;
        IF @list IS NOT NULL
            SET @bad_lines = ISNULL(@bad_lines + @NL, '') + 'Line(s) ' + @list + ': nothing to change on the PO item (no amount or text difference).';

        -- 8.6 New line with an amount of 0 or less
        SET @list = NULL;
        SELECT @list = ISNULL(@list + ', ', '') + CAST(d.LineNumber AS VARCHAR(10))
        FROM dbo.xx_changeorder_line_stg_tbl_ob l
        JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
        WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'ADD' AND ISNULL(l.net_price, 0) <= 0
        ORDER BY d.LineNumber;
        IF @list IS NOT NULL
            SET @bad_lines = ISNULL(@bad_lines + @NL, '') + 'New line(s) ' + @list + ': a new line needs an approved amount greater than zero; a reduction must be linked to an existing PO line.';

        -- 8.7 New line without description, UOM or tax code
        SET @list = NULL;
        SELECT @list = ISNULL(@list + ', ', '') + CAST(d.LineNumber AS VARCHAR(10))
        FROM dbo.xx_changeorder_line_stg_tbl_ob l
        JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
        WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'ADD' AND ISNULL(l.net_price, 0) > 0
          AND (ISNULL(l.short_text, '') = '' OR ISNULL(l.po_unit, '') = '' OR l.tax_code IS NULL)
        ORDER BY d.LineNumber;
        IF @list IS NOT NULL
            SET @bad_lines = ISNULL(@bad_lines + @NL, '') + 'New line(s) ' + @list + ': description, UOM and tax code (Commitment SpecField1, e.g. ''V2-...'') are required.';

        -- 8.8 New lines with the same Cost Code + Description + WBS
        SET @list = NULL;
        SELECT @list = ISNULL(@list + ', ', '') + CAST(d.LineNumber AS VARCHAR(10))
        FROM dbo.CostManagement_CommitmentCODetails d
        WHERE d.CommitmentCOId = @TRAN_ID
          AND ISNULL(d.CommitmentDetailId, 0) = 0 AND ISNULL(d.ChangeRequestDetailId, 0) = 0
          AND EXISTS (SELECT 1 FROM dbo.CostManagement_CommitmentCODetails o
                      WHERE o.CommitmentCOId = @TRAN_ID AND o.Id <> d.Id
                        AND ISNULL(o.CommitmentDetailId, 0) = 0 AND ISNULL(o.ChangeRequestDetailId, 0) = 0
                        AND ISNULL(o.CostCodeId, 0) = ISNULL(d.CostCodeId, 0)
                        AND ISNULL(o.Description, '') = ISNULL(d.Description, '')
                        AND ISNULL(NULLIF(o.WBSId, 0), 0) = ISNULL(NULLIF(d.WBSId, 0), 0))
        ORDER BY d.LineNumber;
        IF @list IS NOT NULL
            SET @bad_lines = ISNULL(@bad_lines + @NL, '') + 'Line(s) ' + @list + ': new lines must have a distinct combination of Cost Code, Description and WBS.';

        -- 8.9 New items need the known SAP item numbers of the PO
        IF @max_po_item IS NULL
           AND EXISTS (SELECT 1 FROM dbo.xx_changeorder_line_stg_tbl_ob
                       WHERE hdr_record_id = @hdr_record_id AND line_action = 'ADD')
            SET @bad_lines = ISNULL(@bad_lines + @NL, '') + 'The SAP item numbers of the PO are not known (no rows in xx_sap_po_line_ref_tbl), so no item can be added.';

        IF @bad_lines IS NOT NULL
        BEGIN
            SET @ERROR_DESC = @bad_lines;
            GOTO RejectChangeOrder;
        END

        -- 9. Account assignment of new items: a WBS node with children is not allowed ...
        IF EXISTS (
            SELECT 1
            FROM dbo.xx_changeorder_line_stg_tbl_ob l
            JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
            WHERE l.hdr_record_id = @hdr_record_id
              AND l.line_action = 'ADD'
              AND NULLIF(d.WBSId, 0) IS NOT NULL
              AND EXISTS (SELECT 1 FROM dbo.WBS c WHERE c.ParentId = d.WBSId)
        )
        BEGIN
            SET @ERROR_DESC = 'A new PO item can only be created at Activity level. Please select correct activity';
            GOTO RejectChangeOrder;
        END

        -- ... and every new item needs a Network and an Activity
        SET @bad_lines = NULL;

        SELECT @bad_lines = ISNULL(@bad_lines + ', ', '') + ISNULL(po_item, '?') + ' ('
               + CASE
                     WHEN ISNULL(LTRIM(RTRIM(network)), '') <> '' THEN 'Network ' + LTRIM(RTRIM(network)) + ' has no Activity'
                     WHEN ISNULL(LTRIM(RTRIM(activity)), '') <> '' THEN 'Activity ' + LTRIM(RTRIM(activity)) + ' is not under a Network'
                     ELSE 'no valid Activity selected in WBS'
                 END + ')'
        FROM dbo.xx_changeorder_line_stg_tbl_ob
        WHERE hdr_record_id = @hdr_record_id
          AND line_action = 'ADD'
          AND (ISNULL(LTRIM(RTRIM(network)), '') = '' OR ISNULL(LTRIM(RTRIM(activity)), '') = '')
        ORDER BY po_item;

        IF @bad_lines IS NOT NULL
        BEGIN
            SET @ERROR_DESC = 'Invalid account assignment on new item(s): ' + @bad_lines
                + '. Each new line needs a WBS selection that is an Activity under a Network.';
            GOTO RejectChangeOrder;
        END

        -- 10. Send to SAP through the Shaker API (it sets the staged header S + sap_po_id, or E)
        SELECT @URL = CONCAT(@BASE_URL, '?recordId=', @hdr_record_id);

        EXEC dbo.SHK_INT_APICALL_PRC @URL = @URL, @MSG = @MSG OUTPUT;

        SELECT @API_STATUS = process_status, @sap_po_id = sap_po_id, @con_error = error_msg
        FROM dbo.xx_changeorder_hdr_stg_tbl_ob
        WHERE record_id = @hdr_record_id;

        IF @API_STATUS = 'S' AND @sap_po_id IS NOT NULL
        BEGIN
            -- P = pending SAP approval: the workflow stays at the Integration step
            UPDATE dbo.xx_integration_tbl
            SET status = 'P', erp_txn_number = @sap_po_id,
                error_msg = 'Change Order sent to SAP, PO ' + @sap_po_id + ' changed - Pending SAP approval', last_update_date = GETDATE()
            WHERE record_id = @queue_record_id;

            INSERT INTO dbo.xx_sap_po_line_ref_tbl
                (commitment_id, po_number, po_item, change_order_id, change_order_detail_id, creation_date)
            SELECT @commitment_id, @po_number, l.po_item, @TRAN_ID, l.change_order_detail_id, GETDATE()
            FROM dbo.xx_changeorder_line_stg_tbl_ob l
            WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'ADD'
              AND NOT EXISTS (SELECT 1 FROM dbo.xx_sap_po_line_ref_tbl r
                              WHERE r.commitment_id = @commitment_id AND r.po_number = @po_number AND r.po_item = l.po_item);

            UPDATE dbo.CostManagement_CommitmentCOs
            SET Reference = @sap_po_id
            WHERE Id = @TRAN_ID;

            UPDATE d
            SET d.Field10 = l.po_item
            FROM dbo.CostManagement_CommitmentCODetails d
            JOIN dbo.xx_changeorder_line_stg_tbl_ob l ON l.change_order_detail_id = d.Id
            WHERE l.hdr_record_id = @hdr_record_id
              AND d.CommitmentCOId = @TRAN_ID;

            SELECT 'Change Order sent to SAP - Pending SAP approval' AS Message, @sap_po_id AS SapPoId, @hdr_record_id AS HdrRecordId;
            RETURN 0;
        END

        SET @ERROR_DESC = ISNULL(@con_error, 'Change Order API call did not return a success status.')
            + ' | Raw API response: ' + ISNULL(@MSG, '(empty)');
        SET @rc = -2;   -- the API already wrote its own status on the staged rows

        -- Reject exit: staged rows E (not after an API failure), queue row E,
        -- document back to the previous workflow step with the message
RejectChangeOrder:
        IF @hdr_record_id > 0 AND @rc = -1
        BEGIN
            UPDATE dbo.xx_changeorder_hdr_stg_tbl_ob
            SET process_status = 'E', error_msg = LEFT(@ERROR_DESC, 2000), last_update_date = GETDATE()
            WHERE record_id = @hdr_record_id;

            UPDATE dbo.xx_changeorder_line_stg_tbl_ob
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
        SET @ErrorDesc = 'Unexpected exception in Change Order procedure';
        SET @ERROR_DESC = @ErrorDesc + ': ' + @ErrorMessage;

        INSERT INTO dbo.xx_int_ErrorLog (ErrorNumber, ErrorProcedure, ErrorLine, ErrorMessage, TranId, ErrorDate, ErrorDesc)
        VALUES (ERROR_NUMBER(), ERROR_PROCEDURE(), ERROR_LINE(), @ErrorMessage, CAST(@TRAN_ID AS VARCHAR(100)), GETDATE(), @ErrorDesc);

        -- Re-read from staging: the error may have happened after SAP accepted the Change Order
        IF @hdr_record_id > 0
            SELECT @sap_po_id = NULLIF(LTRIM(RTRIM(sap_po_id)), '')
            FROM dbo.xx_changeorder_hdr_stg_tbl_ob
            WHERE record_id = @hdr_record_id;

        IF @sap_po_id IS NULL
        BEGIN
            -- Not accepted by SAP: back to the submitter
            IF @hdr_record_id > 0
            BEGIN
                UPDATE dbo.xx_changeorder_hdr_stg_tbl_ob
                SET process_status = 'E', error_msg = LEFT(@ERROR_DESC, 2000), last_update_date = GETDATE()
                WHERE record_id = @hdr_record_id;

                UPDATE dbo.xx_changeorder_line_stg_tbl_ob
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

        -- SAP already accepted the Change Order: finish the write-back, then wait for SAP approval
        -- (never send it back - a resubmit would change the PO in SAP twice)
        BEGIN TRY
            UPDATE dbo.xx_integration_tbl
            SET status = 'P', erp_txn_number = @sap_po_id, error_msg = 'Change Order sent to SAP, PO ' + @sap_po_id
                + ' changed - Pending SAP approval (write-back completed after error: ' + @ErrorMessage + ')', last_update_date = GETDATE()
            WHERE record_id = @queue_record_id;

            INSERT INTO dbo.xx_sap_po_line_ref_tbl
                (commitment_id, po_number, po_item, change_order_id, change_order_detail_id, creation_date)
            SELECT @commitment_id, @po_number, l.po_item, @TRAN_ID, l.change_order_detail_id, GETDATE()
            FROM dbo.xx_changeorder_line_stg_tbl_ob l
            WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'ADD'
              AND NOT EXISTS (SELECT 1 FROM dbo.xx_sap_po_line_ref_tbl r
                              WHERE r.commitment_id = @commitment_id AND r.po_number = @po_number AND r.po_item = l.po_item);

            UPDATE dbo.CostManagement_CommitmentCOs
            SET Reference = @sap_po_id
            WHERE Id = @TRAN_ID;

            UPDATE d
            SET d.Field10 = l.po_item
            FROM dbo.CostManagement_CommitmentCODetails d
            JOIN dbo.xx_changeorder_line_stg_tbl_ob l ON l.change_order_detail_id = d.Id
            WHERE l.hdr_record_id = @hdr_record_id
              AND d.CommitmentCOId = @TRAN_ID;

            SELECT 'Change Order sent to SAP - Pending SAP approval (write-back completed after error: ' + @ErrorMessage + ')' AS Message,
                   @sap_po_id AS SapPoId, @hdr_record_id AS HdrRecordId;
            RETURN -2;
        END TRY
        BEGIN CATCH
            SET @ErrorMessage = ERROR_MESSAGE();
            SET @ErrorDesc = 'Change Order accepted by SAP (PO ' + @sap_po_id + ') but the write-back failed - complete it manually (incl. xx_sap_po_line_ref_tbl), do not re-send';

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
