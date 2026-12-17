USE [PMWeb]
GO

/****** Object:  StoredProcedure [dbo].[SHK_INT_CHANGEORDER_OB_PRC]    Script Date: 12/2/2026 6:29:38 AM ******/
SET ANSI_NULLS ON
GO

SET QUOTED_IDENTIFIER ON
GO


/*
SHK_INT_CHANGEORDER_OB_PRC  Change Order (PMWeb "Commitment CO" / VO) Outbound stored procedure (PMWeb -> SAP)
Purchase Order CHANGE via Z_PO_CREATE_SRV (same service as PO Create; a filled PoNumber = BAPI_PO_CHANGE,
spec v1.3 section 15).

@TRAN_ID = dbo.CostManagement_CommitmentCOs.Id. The VO changes the PO (CostManagement_Commitments) it
points to through CommitmentCOs.CommitmentId; that PO must be approved (DocStatusId 5) and already
created in SAP (Commitments.Reference = SAP PO number, written by SHK_INT_PURCHASEORDER_OB_PRC).

VO line values are DIFFERENCES . Quantity +5 / -3. SAP sets each field to the value sent,
so the SP sends the new TOTAL. PMWeb is the starting point: PO line quantity + earlier approved
VOs (DocStatusId 5) on the same PO line + this VO's difference. Approving a VO does not change the PO lines
in PMWeb. dbo.xx_sap_po_line_ref_tbl keeps the SAP item numbers of the PO (written by PO Create) and of
items added by VOs; the next new item = its highest item + 10.

Per VO line (line_action) -  CommitmentCODetails.CommitmentDetailId
  UPDATE - CommitmentDetailId points to a PO line (its SAP item): only the changed field groups are sent
           (quantity on item + schedule line; text). A negative line reduces that item.
  ADD    - no CommitmentDetailId: sent in full like PO Create (incl. account row), next free item number.
           An item added by an earlier VO cannot be changed by a later VO.
  DELETE - the line's delete box (CommitmentCODetails.Field1 = 'True') is ticked: only the item number +
           DeleteInd X are sent, no quantity check (the rest of the line
           is ignored); the line must point to an item on the SAP PO.
Every ADD / UPDATE line carries the Change Order header Scheduled Delivery Date (CommitmentCOs.SpecField1,
milliseconds since 01.01.1970) on schedule line 0001. It is mandatory on every Change Order, must be a
valid date and not before today (else RETURN -1).
Not sent: account / WBS change of an existing item. An UPDATE line must have the cost code of its
PO line (the WBS is not compared).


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
    DECLARE @hdr_record_id BIGINT = 0;
    DECLARE @URL NVARCHAR(500);
    DECLARE @MSG VARCHAR(MAX);

    DECLARE @API_STATUS VARCHAR(1);
    DECLARE @sap_po_id VARCHAR(20);
    DECLARE @con_error VARCHAR(MAX);

    DECLARE @commitment_id BIGINT;
    DECLARE @po_number NVARCHAR(255);
    DECLARE @po_status INT;
    DECLARE @existing_co NVARCHAR(255);
    DECLARE @max_po_item INT;
    DECLARE @po_hdr_record_id BIGINT;
    DECLARE @bad_lines VARCHAR(MAX);
    DECLARE @NL CHAR(2) = CHAR(13) + CHAR(10);
    DECLARE @acct_error VARCHAR(MAX);

    DECLARE @txn_type VARCHAR(30) = 'CommitmentCOs';
    DECLARE @DocumentId BIGINT;
    DECLARE @CurrStepId BIGINT;
    DECLARE @PrevStepId BIGINT;
    DECLARE @queue_record_id INT;

    DECLARE @ErrorNumber INT;
    DECLARE @ErrorProcedure NVARCHAR(200);
    DECLARE @ErrorLine INT;
    DECLARE @ErrorMessage NVARCHAR(4000);
    DECLARE @ErrorDesc NVARCHAR(4000);

    DECLARE @BASE_URL NVARCHAR(200) = 'http://Shaker.pmweb.local:8080/SHKRIntegration/api/Outbound/changeorder';

    BEGIN TRY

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
            BEGIN
                SELECT @PrevStepId = Id
                FROM dbo.Workflow_DocumentSteps
                WHERE DocumentId = @DocumentId AND StepNumber = 0;
            END
        END

        IF NOT EXISTS (SELECT 1 FROM dbo.CostManagement_CommitmentCOs WHERE Id = @TRAN_ID)
        BEGIN
            SET @ERROR_DESC = 'No CostManagement_CommitmentCOs row found for Id ' + CAST(@TRAN_ID AS VARCHAR(20)) + '.';
            GOTO RejectChangeOrder;
        END

        IF NOT EXISTS (SELECT 1 FROM dbo.CostManagement_CommitmentCODetails WHERE CommitmentCOId = @TRAN_ID)
        BEGIN
            SET @ERROR_DESC = 'CostManagement_CommitmentCOs ' + CAST(@TRAN_ID AS VARCHAR(20)) + ' has no CostManagement_CommitmentCODetails lines.';
            GOTO RejectChangeOrder;
        END

        SELECT @existing_co = NULLIF(LTRIM(RTRIM(Reference)), '')
        FROM dbo.CostManagement_CommitmentCOs
        WHERE Id = @TRAN_ID;

        IF @existing_co IS NULL
            SELECT TOP 1 @existing_co = LTRIM(RTRIM(h.sap_po_id))
            FROM dbo.xx_changeorder_hdr_stg_tbl_ob h
            WHERE h.change_order_id = @TRAN_ID
              AND NULLIF(LTRIM(RTRIM(h.sap_po_id)), '') IS NOT NULL
            ORDER BY h.record_id DESC;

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

        SELECT @commitment_id = c.Id,
               @po_status = c.DocStatusId,
               @po_number = NULLIF(LTRIM(RTRIM(c.Reference)), '')
        FROM dbo.CostManagement_CommitmentCOs co
        JOIN dbo.CostManagement_Commitments c ON c.Id = co.CommitmentId
        WHERE co.Id = @TRAN_ID;

        IF @commitment_id IS NULL OR ISNULL(@po_status, 0) <> 5 OR @po_number IS NULL OR LEN(@po_number) > 10
        BEGIN
            SET @ERROR_DESC = CASE
                WHEN @commitment_id IS NULL THEN 'The Change Order is not linked to a Commitment (PO).'
                WHEN ISNULL(@po_status, 0) <> 5 THEN 'The Commitment (PO) of this Change Order is not approved.'
                WHEN @po_number IS NULL THEN 'The Commitment (PO) of this Change Order has no SAP PO number - it was never created in SAP.'
                ELSE 'The SAP PO number on the Commitment (' + @po_number + ') is longer than 10 characters.'
            END;
            GOTO RejectChangeOrder;
        END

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

        SET @bad_lines = STUFF((
            SELECT ', ' + CAST(d.LineNumber AS VARCHAR(10))
            FROM dbo.CostManagement_CommitmentCODetails d
            WHERE d.CommitmentCOId = @TRAN_ID
              AND UPPER(LTRIM(RTRIM(ISNULL(d.Field1, '')))) = 'TRUE'
            ORDER BY d.LineNumber
            FOR XML PATH(''), TYPE).value('.', 'VARCHAR(MAX)'), 1, 2, '');

        IF @bad_lines IS NOT NULL
        BEGIN
            SET @ERROR_DESC = 'Line(s) ' + @bad_lines
                + ': deleting a PO line through a Change Order is not supported - untick the delete box. Nothing was sent to SAP.';
            GOTO RejectChangeOrder;
        END

        SELECT @max_po_item = MAX(TRY_CAST(r.po_item AS INT))
        FROM dbo.xx_sap_po_line_ref_tbl r
        WHERE r.commitment_id = @commitment_id;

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

        ;WITH WbsCode AS (
            SELECT w.Id, w.ParentId, ResolvedCode = w.Code
            FROM dbo.WBS w
        ),
        CountedCo AS (
            SELECT oc.Id
            FROM dbo.CostManagement_CommitmentCOs oc
            WHERE oc.CommitmentId = @commitment_id
              AND oc.Id <> @TRAN_ID
              AND (oc.DocStatusId = 5
                   OR EXISTS (SELECT 1 FROM dbo.xx_changeorder_hdr_stg_tbl_ob h
                              WHERE h.change_order_id = oc.Id
                                AND h.process_status = 'S'
                                AND NULLIF(LTRIM(RTRIM(h.sap_po_id)), '') IS NOT NULL))
        ),
        CoLine AS (
            SELECT
                l.Id, l.LineNumber, l.Description, l.UOMId, l.CostCodeId,
                l.CommitmentDetailId,
                WBSId = NULLIF(l.WBSId, 0),
                Amount = ISNULL(l.AmountApproved, 0),
                IsLinked = CASE WHEN ISNULL(l.CommitmentDetailId, 0) > 0 THEN 1 ELSE 0 END,
                pd.ExtCost AS PoLineAmount,
                pl.po_item AS PoItem,
                pl.item_cat AS PoItemCat, pl.plant AS PoPlant, pl.mat_grp AS PoMatGrp, pl.po_unit AS PoUnit,
                pl.tax_code AS PoTaxCode, pl.acctasscat AS PoAcctAssCat, pl.gl_account AS PoGlAccount,
                pl.wbs_element AS PoWbsElement, pl.network AS PoNetwork, pl.activity AS PoActivity,
                ISNULL(prevAmt.Amt, 0) AS PriorVoAmount,
                COALESCE(prevText.ShortText, LEFT(LTRIM(RTRIM(ISNULL(pl.short_text, ''))), 40)) AS PriorShortText
            FROM dbo.CostManagement_CommitmentCODetails l
            LEFT JOIN dbo.CostManagement_CommitmentDetails pd
                   ON pd.Id = l.CommitmentDetailId
                  AND pd.CommitmentId = @commitment_id
                  AND ISNULL(l.CommitmentDetailId, 0) > 0
            OUTER APPLY (
                SELECT TOP 1 x.*
                FROM dbo.xx_purchaseorder_line_stg_tbl_ob x
                WHERE x.hdr_record_id = @po_hdr_record_id
                  AND x.commitment_detail_id = pd.Id
                ORDER BY x.record_id DESC
            ) pl
            OUTER APPLY (
                SELECT SUM(ISNULL(o.AmountApproved, 0)) AS Amt
                FROM dbo.CostManagement_CommitmentCODetails o
                JOIN CountedCo oc ON oc.Id = o.CommitmentCOId
                WHERE o.CommitmentDetailId = pd.Id
            ) prevAmt
            OUTER APPLY (
                SELECT TOP 1 LEFT(LTRIM(RTRIM(o.Description)), 40) AS ShortText
                FROM dbo.CostManagement_CommitmentCODetails o
                JOIN CountedCo oc ON oc.Id = o.CommitmentCOId
                WHERE o.CommitmentDetailId = pd.Id
                  AND LTRIM(RTRIM(ISNULL(o.Description, ''))) <> ''
                ORDER BY oc.Id DESC, o.Id DESC
            ) prevText
            WHERE l.CommitmentCOId = @TRAN_ID
        )
        INSERT INTO dbo.xx_changeorder_line_stg_tbl_ob
            (hdr_record_id, line_action, po_item, item_cat, short_text, mat_grp, plant, quantity,
             po_unit, net_price, tax_code, acctasscat,
             wbs_element, gl_account, network, activity,
             change_order_detail_id,
             process_status, operation_flag, creation_date, last_update_date)
        SELECT
            @hdr_record_id,
            act.LineAction,
            CASE WHEN act.LineAction = 'ADD'
                 THEN RIGHT('00000' + CAST(ISNULL(@max_po_item, 0)
                          + 10 * ROW_NUMBER() OVER (PARTITION BY act.LineAction ORDER BY cl.LineNumber, cl.Id)
                          AS VARCHAR(5)), 5)
                 ELSE cl.PoItem END,
            CASE WHEN act.LineAction = 'ADD' THEN '9' ELSE cl.PoItemCat END,
            CASE WHEN act.LineAction = 'ADD' THEN coText.ShortText
                 WHEN coText.ShortText <> '' THEN coText.ShortText
                 ELSE cl.PriorShortText END,
            CASE WHEN act.LineAction = 'ADD' THEN 'S000001' ELSE cl.PoMatGrp END,
            CASE WHEN act.LineAction = 'ADD' THEN pgm.SpecField1 ELSE cl.PoPlant END,
            1,
            CASE WHEN act.LineAction = 'ADD' THEN LTRIM(RTRIM(LEFT(uom.UOM, CHARINDEX(' - ', uom.UOM + ' - ') - 1))) ELSE cl.PoUnit END,
            CASE WHEN act.LineAction = 'ADD' THEN ROUND(cl.Amount, 2)
                 WHEN cl.PoItem IS NOT NULL THEN ROUND(ISNULL(cl.PoLineAmount, 0) + cl.PriorVoAmount + cl.Amount, 2) END,
            CASE WHEN act.LineAction = 'ADD' THEN CASE WHEN LEN(taxres.TaxCode) = 2 THEN taxres.TaxCode END ELSE cl.PoTaxCode END,
            CASE WHEN act.LineAction = 'ADD' THEN 'P' ELSE cl.PoAcctAssCat END,
            CASE WHEN act.LineAction = 'ADD' THEN '' ELSE cl.PoWbsElement END,
            CASE WHEN act.LineAction = 'ADD' THEN pgm.SpecField6 ELSE cl.PoGlAccount END,
            CASE WHEN act.LineAction = 'ADD' THEN acct.Network ELSE cl.PoNetwork END,
            CASE WHEN act.LineAction = 'ADD' THEN acct.Activity ELSE cl.PoActivity END,
            cl.Id,
            'N', 'U', GETDATE(), GETDATE()
        FROM CoLine cl
        JOIN dbo.CostManagement_Commitments c ON c.Id = @commitment_id
        JOIN dbo.Projects proj ON proj.Id = c.ProjectId
        JOIN dbo.Programs pgm ON pgm.Id = proj.ProgramId
        LEFT JOIN dbo.UOM uom ON uom.Id = cl.UOMId
        CROSS APPLY (
            SELECT ShortText = LEFT(LTRIM(RTRIM(ISNULL(cl.Description, ''))), 40)
        ) coText
        CROSS APPLY (
            SELECT LTRIM(RTRIM(LEFT(c.SpecField1, CHARINDEX('-', c.SpecField1 + '-') - 1))) AS TaxCode
        ) taxres
        OUTER APPLY (
            SELECT TOP 1 wc.Id, wc.ParentId, wc.ResolvedCode
            FROM WbsCode wc
            WHERE wc.Id = cl.WBSId
        ) selfCode
        OUTER APPLY (
            SELECT
                IsNumeric = CASE WHEN selfCode.ResolvedCode NOT LIKE '%[^0-9]%' THEN 1 ELSE 0 END,
                CodeLen = LEN(selfCode.ResolvedCode)
        ) selfFlags
        OUTER APPLY (
            SELECT TOP 1 wc.ResolvedCode
            FROM WbsCode wc
            WHERE wc.Id = selfCode.ParentId
              AND selfFlags.IsNumeric = 1 AND selfFlags.CodeLen <> 12
        ) parentCode
        OUTER APPLY (
            SELECT TOP 1 wc.Id, wc.ResolvedCode
            FROM WbsCode wc
            WHERE wc.ParentId = selfCode.Id
              AND selfFlags.IsNumeric = 0
              AND wc.ResolvedCode NOT LIKE '%[^0-9]%'
              AND LEN(wc.ResolvedCode) = 12
        ) networkChild
        OUTER APPLY (
            SELECT TOP 1 wc.ResolvedCode
            FROM WbsCode wc
            WHERE wc.ParentId = COALESCE(
                      networkChild.Id,
                      CASE WHEN selfFlags.IsNumeric = 1 AND selfFlags.CodeLen = 12 THEN selfCode.Id END)
              AND wc.ResolvedCode NOT LIKE '%[^0-9]%'
        ) activityChild
        CROSS APPLY (
            SELECT
                Network = CASE WHEN cl.WBSId IS NOT NULL THEN ISNULL(
                    CASE
                        WHEN selfFlags.IsNumeric = 1 AND selfFlags.CodeLen = 12 THEN selfCode.ResolvedCode
                        WHEN selfFlags.IsNumeric = 1 AND selfFlags.CodeLen <> 12 THEN parentCode.ResolvedCode
                        WHEN selfFlags.IsNumeric = 0 AND networkChild.ResolvedCode IS NOT NULL THEN networkChild.ResolvedCode
                    END, '') ELSE '' END,
                Activity = CASE WHEN cl.WBSId IS NOT NULL THEN ISNULL(
                    CASE
                        WHEN selfFlags.IsNumeric = 1 AND selfFlags.CodeLen <> 12 THEN selfCode.ResolvedCode
                        WHEN selfFlags.IsNumeric = 1 AND selfFlags.CodeLen = 12 THEN activityChild.ResolvedCode
                        WHEN selfFlags.IsNumeric = 0 AND networkChild.ResolvedCode IS NOT NULL THEN activityChild.ResolvedCode
                    END, '') ELSE '' END
        ) acct
        CROSS APPLY (
            SELECT LineAction = CASE WHEN cl.IsLinked = 0 THEN 'ADD' ELSE 'UPDATE' END
        ) act;

        IF @@ROWCOUNT = 0
        BEGIN
            SET @ERROR_DESC = 'No line rows staged for Change Order ' + CAST(@TRAN_ID AS VARCHAR(20)) + ' (record_id=' + CAST(@hdr_record_id AS VARCHAR(20)) + ').';
            GOTO RejectChangeOrder;
        END

        SET @bad_lines = NULL;

        SELECT @bad_lines = ISNULL(@bad_lines + @NL, '') + x.Msg
        FROM (
            SELECT 1 AS Ord, 'Line(s) ' + STUFF((
                SELECT ', ' + CAST(d.LineNumber AS VARCHAR(10))
                FROM dbo.xx_changeorder_line_stg_tbl_ob l
                JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
                WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'UPDATE' AND l.po_item IS NULL
                ORDER BY d.LineNumber
                FOR XML PATH(''), TYPE).value('.', 'VARCHAR(MAX)'), 1, 2, '')
                + ': the PO line it changes was not found among the PO lines sent to SAP (no SAP item number).' AS Msg
            UNION ALL
            SELECT 2, 'Line(s) ' + STUFF((
                SELECT ', ' + CAST(d.LineNumber AS VARCHAR(10))
                FROM dbo.xx_changeorder_line_stg_tbl_ob l
                JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
                JOIN dbo.CostManagement_CommitmentDetails pd ON pd.Id = d.CommitmentDetailId
                WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'UPDATE' AND l.po_item IS NOT NULL
                  AND ISNULL(d.CostCodeId, 0) <> ISNULL(pd.CostCodeId, 0)
                ORDER BY d.LineNumber
                FOR XML PATH(''), TYPE).value('.', 'VARCHAR(MAX)'), 1, 2, '')
                + ': the cost code differs from the PO line it changes - lines linked to a PO line must have the same cost code.'
            UNION ALL
            SELECT 3, 'Line(s) ' + STUFF((
                SELECT ', ' + CAST(d.LineNumber AS VARCHAR(10))
                FROM dbo.xx_changeorder_line_stg_tbl_ob l
                JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
                WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'UPDATE' AND l.po_item IS NOT NULL
                  AND l.net_price < 0
                ORDER BY d.LineNumber
                FOR XML PATH(''), TYPE).value('.', 'VARCHAR(MAX)'), 1, 2, '')
                + ': the reduction is larger than the value of the PO item.'
            UNION ALL
            SELECT 4, 'Line(s) ' + STUFF((
                SELECT ', ' + CAST(d.LineNumber AS VARCHAR(10))
                FROM dbo.xx_changeorder_line_stg_tbl_ob l
                JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
                WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'UPDATE' AND l.po_item IS NOT NULL
                  AND l.net_price = 0
                ORDER BY d.LineNumber
                FOR XML PATH(''), TYPE).value('.', 'VARCHAR(MAX)'), 1, 2, '')
                + ': the new value of the PO item would be 0 - not supported.'
            UNION ALL
            SELECT 5, 'Line(s) ' + STUFF((
                SELECT ', ' + CAST(d.LineNumber AS VARCHAR(10))
                FROM dbo.xx_changeorder_line_stg_tbl_ob l
                JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
                WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'UPDATE' AND l.po_item IS NOT NULL
                  AND ISNULL(d.AmountApproved, 0) = 0
                  AND (LTRIM(RTRIM(ISNULL(d.Description, ''))) = ''
                       OR LEFT(LTRIM(RTRIM(d.Description)), 40) = ISNULL(
                              (SELECT TOP 1 LEFT(LTRIM(RTRIM(o.Description)), 40)
                               FROM dbo.CostManagement_CommitmentCODetails o
                               JOIN dbo.CostManagement_CommitmentCOs oc ON oc.Id = o.CommitmentCOId
                               WHERE o.CommitmentDetailId = d.CommitmentDetailId
                                 AND oc.Id <> @TRAN_ID
                                 AND (oc.DocStatusId = 5
                                      OR EXISTS (SELECT 1 FROM dbo.xx_changeorder_hdr_stg_tbl_ob h
                                                 WHERE h.change_order_id = oc.Id AND h.process_status = 'S'
                                                   AND NULLIF(LTRIM(RTRIM(h.sap_po_id)), '') IS NOT NULL))
                                 AND LTRIM(RTRIM(ISNULL(o.Description, ''))) <> ''
                               ORDER BY oc.Id DESC, o.Id DESC),
                              (SELECT TOP 1 LEFT(LTRIM(RTRIM(ISNULL(x.short_text, ''))), 40)
                               FROM dbo.xx_purchaseorder_line_stg_tbl_ob x
                               WHERE x.hdr_record_id = @po_hdr_record_id AND x.commitment_detail_id = d.CommitmentDetailId
                               ORDER BY x.record_id DESC)))
                ORDER BY d.LineNumber
                FOR XML PATH(''), TYPE).value('.', 'VARCHAR(MAX)'), 1, 2, '')
                + ': nothing to change on the PO item (no amount or text difference).'
            UNION ALL
            SELECT 6, 'New line(s) ' + STUFF((
                SELECT ', ' + CAST(d.LineNumber AS VARCHAR(10))
                FROM dbo.xx_changeorder_line_stg_tbl_ob l
                JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
                WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'ADD'
                  AND ISNULL(l.net_price, 0) <= 0
                ORDER BY d.LineNumber
                FOR XML PATH(''), TYPE).value('.', 'VARCHAR(MAX)'), 1, 2, '')
                + ': a new line needs an approved amount greater than zero; a reduction must be linked to an existing PO line.'
            UNION ALL
            SELECT 7, 'New line(s) ' + STUFF((
                SELECT ', ' + CAST(d.LineNumber AS VARCHAR(10))
                FROM dbo.xx_changeorder_line_stg_tbl_ob l
                JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
                WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'ADD' AND ISNULL(l.net_price, 0) > 0
                  AND (ISNULL(l.short_text, '') = '' OR ISNULL(l.po_unit, '') = '' OR l.tax_code IS NULL)
                ORDER BY d.LineNumber
                FOR XML PATH(''), TYPE).value('.', 'VARCHAR(MAX)'), 1, 2, '')
                + ': description, UOM and tax code (Commitment SpecField1, e.g. ''V2-...'') are required.'
            UNION ALL
            SELECT 8, 'Line(s) ' + STUFF((
                SELECT ', ' + CAST(d.LineNumber AS VARCHAR(10))
                FROM dbo.CostManagement_CommitmentCODetails d
                WHERE d.CommitmentCOId = @TRAN_ID
                  AND ISNULL(d.CommitmentDetailId, 0) = 0 AND ISNULL(d.ChangeRequestDetailId, 0) = 0
                  AND EXISTS (SELECT 1 FROM dbo.CostManagement_CommitmentCODetails o
                              WHERE o.CommitmentCOId = @TRAN_ID AND o.Id <> d.Id
                                AND ISNULL(o.CommitmentDetailId, 0) = 0 AND ISNULL(o.ChangeRequestDetailId, 0) = 0
                                AND ISNULL(o.CostCodeId, 0) = ISNULL(d.CostCodeId, 0)
                                AND ISNULL(o.Description, '') = ISNULL(d.Description, '')
                                AND ISNULL(NULLIF(o.WBSId, 0), 0) = ISNULL(NULLIF(d.WBSId, 0), 0))
                ORDER BY d.LineNumber
                FOR XML PATH(''), TYPE).value('.', 'VARCHAR(MAX)'), 1, 2, '')
                + ': new lines must have a distinct combination of Cost Code, Description and WBS.'
            UNION ALL
            SELECT 9, CASE WHEN @max_po_item IS NULL AND EXISTS (
                        SELECT 1 FROM dbo.xx_changeorder_line_stg_tbl_ob
                        WHERE hdr_record_id = @hdr_record_id AND line_action = 'ADD')
                      THEN 'The SAP item numbers of the PO are not known (no rows in xx_sap_po_line_ref_tbl), so no item can be added.' END
        ) x
        WHERE x.Msg IS NOT NULL
        ORDER BY x.Ord;

        IF @bad_lines IS NOT NULL
        BEGIN
            SET @ERROR_DESC = @bad_lines;
            GOTO RejectChangeOrder;
        END

        SET @acct_error = NULL;

        IF EXISTS (
            SELECT 1
            FROM dbo.xx_changeorder_line_stg_tbl_ob l
            JOIN dbo.CostManagement_CommitmentCODetails d ON d.Id = l.change_order_detail_id
            WHERE l.hdr_record_id = @hdr_record_id
              AND l.line_action = 'ADD'
              AND NULLIF(d.WBSId, 0) IS NOT NULL
              AND EXISTS (SELECT 1 FROM dbo.WBS c WHERE c.ParentId = d.WBSId)
        )
            SET @acct_error = 'A new PO item can only be created at Activity level. Please select correct activity';

        SET @bad_lines = STUFF((
            SELECT ', ' + ISNULL(l.po_item, '?') + ' (' +
                CASE
                    WHEN ISNULL(LTRIM(RTRIM(l.network)), '') <> '' AND ISNULL(LTRIM(RTRIM(l.activity)), '') = ''
                        THEN 'Network ' + LTRIM(RTRIM(l.network)) + ' has no Activity'
                    WHEN ISNULL(LTRIM(RTRIM(l.network)), '') = '' AND ISNULL(LTRIM(RTRIM(l.activity)), '') <> ''
                        THEN 'Activity ' + LTRIM(RTRIM(l.activity)) + ' is not under a Network'
                    ELSE 'no valid Activity selected in WBS'
                END + ')'
            FROM dbo.xx_changeorder_line_stg_tbl_ob l
            WHERE l.hdr_record_id = @hdr_record_id
              AND l.line_action = 'ADD'
              AND NOT (ISNULL(LTRIM(RTRIM(l.network)), '') <> '' AND ISNULL(LTRIM(RTRIM(l.activity)), '') <> '')
            ORDER BY l.po_item
            FOR XML PATH(''), TYPE).value('.', 'VARCHAR(MAX)'), 1, 2, '');

        IF @acct_error IS NULL AND @bad_lines IS NOT NULL
            SET @acct_error = 'Invalid account assignment on new item(s): ' + @bad_lines
                + '. Each new line needs a WBS selection that is an Activity under a Network.';

        IF @acct_error IS NOT NULL
        BEGIN
            SET @ERROR_DESC = @acct_error;
            GOTO RejectChangeOrder;
        END

        SELECT @URL = CONCAT(@BASE_URL, '?recordId=', @hdr_record_id);

        EXEC dbo.SHK_INT_APICALL_PRC @URL = @URL, @MSG = @MSG OUTPUT;

        SELECT @API_STATUS = process_status, @sap_po_id = sap_po_id, @con_error = error_msg
        FROM dbo.xx_changeorder_hdr_stg_tbl_ob
        WHERE record_id = @hdr_record_id;

        IF @API_STATUS = 'S' AND @sap_po_id IS NOT NULL
        BEGIN
            UPDATE dbo.xx_integration_tbl
            SET status = 'P', erp_txn_number = @sap_po_id,
                error_msg = 'Change Order sent to SAP, PO ' + @sap_po_id + ' changed - Pending SAP approval', last_update_date = GETDATE()
            WHERE record_id = @queue_record_id;

            INSERT INTO dbo.xx_sap_po_line_ref_tbl
                (commitment_id, po_number, po_item, change_order_id, change_order_detail_id, creation_date)
            SELECT @commitment_id, @po_number, l.po_item, @TRAN_ID, l.change_order_detail_id, GETDATE()
            FROM dbo.xx_changeorder_line_stg_tbl_ob l
            WHERE l.hdr_record_id = @hdr_record_id AND l.line_action = 'ADD';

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

        SELECT @ERROR_DESC AS Message, @hdr_record_id AS HdrRecordId;
        RETURN -2;

    END TRY
    BEGIN CATCH
        SET @ErrorNumber = ERROR_NUMBER();
        SET @ErrorProcedure = ERROR_PROCEDURE();
        SET @ErrorLine = ERROR_LINE();
        SET @ErrorMessage = ERROR_MESSAGE();
        SET @ErrorDesc = 'Unexpected exception in Change Order procedure';
        SET @ERROR_DESC = @ErrorDesc + ': ' + @ErrorMessage;

        INSERT INTO dbo.xx_int_ErrorLog (ErrorNumber, ErrorProcedure, ErrorLine, ErrorMessage, TranId, ErrorDate, ErrorDesc)
        VALUES (@ErrorNumber, @ErrorProcedure, @ErrorLine, @ErrorMessage, CAST(@TRAN_ID AS VARCHAR(100)), GETDATE(), @ErrorDesc);

        IF @hdr_record_id > 0
            SELECT @sap_po_id = NULLIF(LTRIM(RTRIM(sap_po_id)), '')
            FROM dbo.xx_changeorder_hdr_stg_tbl_ob
            WHERE record_id = @hdr_record_id;

        IF @sap_po_id IS NULL
        BEGIN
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
                              WHERE r.commitment_id = @commitment_id AND r.po_item = l.po_item);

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

RejectChangeOrder:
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

    SELECT @ERROR_DESC AS Message;
    RETURN -1;
END

GO
