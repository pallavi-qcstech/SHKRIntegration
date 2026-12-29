USE [PMWeb]
GO

/****** Object:  StoredProcedure [dbo].[SHK_INT_START_INTEGRATION]    Script Date: 12/2/2026 6:41:58 AM ******/
SET ANSI_NULLS ON
GO

SET QUOTED_IDENTIFIER ON
GO



CREATE PROCEDURE [dbo].[SHK_INT_START_INTEGRATION]

AS 
BEGIN
	SET NOCOUNT ON;
	
	---Delete records stuck in I status
	DELETE xx_integration_tbl 
	FROM xx_integration_tbl a
	where status='I'
	and exists (select 1 from xx_integration_tbl x
				where tran_id=a.tran_id and tran_type_id=a.tran_type_id
				and status in ('S','E')
				)

	-- E rows with SAP's answer 'Rejected' (PO / Change Order rejected in SAP) are kept: the PO and Change Order
	-- procedures read them to allow a resend after a SAP rejection
	DELETE xx_integration_tbl
	WHERE status = 'E'
	AND ISNULL(erp_approval_status, '') <> 'Rejected'
	AND wf_document_id IN (
							Select wd.Id 
							From  dbo.Workflow_Documents wd
									,dbo.Workflow_DocumentStepRoles wdsr
							where wd.CurrentPendingStepId = wdsr.DocumentStepId
							and wdsr.RoleName IN ( 'Integration User', 'Integration Admin')
							)
	
	INSERT INTO xx_integration_tbl 
						(wf_document_id,
						wf_curr_step_id,
						wf_prev_step_id,
						tran_id ,
						tran_type_id,
						tran_type,
						procedure_name,
						status,
						create_date) 
	(
	Select wd.Id 
		, wd.CurrentPendingStepId
		, wdsa.DocumentStepId 
		, wd.RecordId
		, wrt.Id 
		, wrt.RecordName
		,CASE WHEN wrt.RecordName = 'Budgets' THEN 'SHK_INT_BUDGET_OB_PRC'
		 WHEN wrt.RecordName = 'BudgetRequests' THEN 'SHK_INT_BUDGETREQUEST_OB_PRC'
		 WHEN wrt.RecordName = 'Commitments' THEN 'SHK_INT_PURCHASEORDER_OB_PRC'
		 WHEN wrt.RecordName = 'CommitmentCOs' THEN 'SHK_INT_CHANGEORDER_OB_PRC'
		 WHEN wrt.RecordName = 'ONLINECHANGEREQUESTS' THEN 'ALF_SAP_INT_RFC'
		 WHEN wrt.RecordName = 'ProgressInvoices' THEN 'SHK_INT_POINVOICE_OB_PRC'
		 END 
		,'N'
		,GETDATE()
		From  dbo.Workflow_Documents wd
			 ,dbo.Workflow_DocumentStepRoles wdsr
			 ,dbo.Workflow_RecordTypes wrt
			 ,dbo.Workflow_DocumentStepActions wdsa
		where wd.CurrentPendingStepId = wdsr.DocumentStepId
		and wd.RecordTypeId = wrt.Id
		and wdsa.DeliveredToStepId = wd.CurrentPendingStepId 
		and wdsr.RoleName IN ( 'Integration User', 'Integration Admin')
		and wrt.RecordName in ('Budgets','BudgetRequests','Commitments','CommitmentCOs')
		and not exists (select 1
						from  xx_integration_tbl x
						where wf_document_id = wd.Id
						and status IN ('N','I')
						and cast(x.create_date as date) = cast(GETDATE() as date)
						)
		---16/11/26 - a document with a 'P' row (pending SAP approval, any date) is not queued again.
		and not exists (select 1
						from  xx_integration_tbl w
						where w.wf_document_id = wd.Id
						and w.status = 'P'
						)
	)

	SET NOCOUNT OFF;
END
GO

