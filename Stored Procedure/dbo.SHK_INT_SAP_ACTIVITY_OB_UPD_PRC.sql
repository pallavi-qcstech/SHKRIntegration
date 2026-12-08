USE [PMWeb]
GO

/****** Object:  StoredProcedure [dbo].[SHK_INT_SAP_ACTIVITY_OB_UPD_PRC]    Script Date: 12/2/2026 6:38:15 AM ******/
SET ANSI_NULLS ON
GO

SET QUOTED_IDENTIFIER ON
GO



CREATE   PROC [dbo].[SHK_INT_SAP_ACTIVITY_OB_UPD_PRC]
    @record_id          BIGINT,
    @process_status     CHAR(1),
    @error_desc         NVARCHAR(4000) = NULL,
    @request_payload    NVARCHAR(MAX)  = NULL,
    @response_payload   NVARCHAR(MAX)  = NULL
AS

SET XACT_ABORT ON

BEGIN
/*
Called by the SHKRIntegration Network Activity API once per activity after its network has been posted to SAP.
Writes the outcome (S or E), the error text, and the request and response of that network's POST.

Change Log
30/10/2026 - New procedure
*/
SET NOCOUNT ON

IF @process_status NOT IN ('N', 'S', 'E')
    THROW 50001, 'process_status must be N, S or E.', 1;

UPDATE dbo.xx_sap_activity_tbl_ob
SET process_status   = @process_status,
    error_desc       = CASE WHEN @process_status = 'S' THEN NULL ELSE LEFT(@error_desc, 4000) END,
    request_payload  = @request_payload,
    response_payload = @response_payload,
    last_update_date = GETDATE()
WHERE record_id = @record_id

SET NOCOUNT OFF
END

GO

