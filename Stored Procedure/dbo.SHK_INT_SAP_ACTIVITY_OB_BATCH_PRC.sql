USE [PMWeb]
GO

/****** Object:  StoredProcedure [dbo].[SHK_INT_SAP_ACTIVITY_OB_BATCH_PRC]    Script Date: 12/2/2026 6:37:28 AM ******/
SET ANSI_NULLS ON
GO

SET QUOTED_IDENTIFIER ON
GO




CREATE   PROC [dbo].[SHK_INT_SAP_ACTIVITY_OB_BATCH_PRC]
    @batch_id       BIGINT OUTPUT
AS

SET XACT_ABORT ON

BEGIN

DECLARE @plant varchar(4) = '1010';
/*
Called by the SHKRIntegration Network Activity API (POST SHKRIntegration/api/Outbound/networkactivity) at the
start of every run. The PMWeb scheduler calls that API daily.

1. Generates a new batch_id.
2. Selects every activity in dbo.WBS that has not yet been sent to SAP successfully:
     WBS element (dbo.WBS)
       Network  (dbo.WBS, ParentId = WBS element)
         Activity (dbo.WBS, ParentId = Network, Description LIKE '%(A)%')
   dbo.WBS has no creation date, so "new" means "no S row in xx_sap_activity_tbl_ob yet". An activity whose
   last attempt was E is therefore selected again and retried.
   An activity with an N row from the last 2 hours is skipped: another run is still sending it. An N row older
   than that belongs to a run that died, and the activity is picked up again.
3. Inserts them into xx_sap_activity_tbl_ob with process_status N, control_key and plant from the API settings.
4. Returns the batch's rows, ordered by network, so the API can post one network at a time.

Change Log
30/10/2026 - New procedure
*/
SET NOCOUNT ON

BEGIN TRY

BEGIN TRAN

-- Locks the table range so two runs started together cannot take the same batch_id
SELECT @batch_id = ISNULL(MAX(batch_id), 0) + 1
FROM dbo.xx_sap_activity_tbl_ob WITH (UPDLOCK, HOLDLOCK)

INSERT INTO dbo.xx_sap_activity_tbl_ob
    (batch_id, project_code,network, activity, description, wbs_element, control_key, plant, process_status,
     creation_date, last_update_date)
SELECT @batch_id, sel.project_code,sel.network, sel.activity, sel.description, sel.wbs_element,isnull(sel.control_key,'PS01'), 
		@plant, 'N',
       GETDATE(), GETDATE()
FROM (
    SELECT w.Code        AS activity,
           w.Description AS description,
		   SUBSTRING(n.Description,CHARINDEX('|', n.Description) + 1, 4) control_key,
           n.Code        AS network,
           p.Code        AS wbs_element,     -- WbsElement = code of the network's parent
		   proj.projectnumber AS project_code,
           -- one row per network + activity, even if dbo.WBS holds the pair twice
           ROW_NUMBER() OVER (PARTITION BY n.Code, w.Code ORDER BY w.Id) AS rn
    FROM dbo.WBS w
	JOIN dbo.WBSConfiguration wc ON wc.Id = w.ConfigurationID
	JOIN dbo.Projects proj ON proj.Id = wc.ProjectId
    JOIN dbo.WBS n      ON n.Id = w.ParentId
    LEFT JOIN dbo.WBS p ON p.Id = n.ParentId
    WHERE w.Description LIKE '%(A)%'
      AND ISNULL(n.Code, '') <> ''
      AND ISNULL(w.Code, '') <> ''
      AND NOT EXISTS (Select 1 FROM xx_sap_costcode_stg_tbl_ib y 
					  WHERE y.sap_wbs = w.Code
					  AND y.parent_wbs = n.Code
					  AND y.project_code = proj.ProjectNumber
					  AND pmweb_wbs_id > 0
					  )
	  AND NOT EXISTS (SELECT 1 FROM dbo.xx_sap_activity_tbl_ob x
                      WHERE x.network = n.Code
                        AND x.activity = w.Code
                        AND (x.process_status = 'S'
                             OR (x.process_status = 'N' AND x.creation_date > DATEADD(HOUR, -2, GETDATE()))))
) sel
WHERE sel.rn = 1

COMMIT TRAN

SELECT record_id, batch_id, project_code,network, activity, description, wbs_element, control_key, plant
FROM dbo.xx_sap_activity_tbl_ob
WHERE batch_id = @batch_id
ORDER BY network, activity

END TRY

BEGIN CATCH

	IF @@TRANCOUNT > 0
		ROLLBACK TRAN;

	THROW;
END CATCH

SET NOCOUNT OFF
END

GO

