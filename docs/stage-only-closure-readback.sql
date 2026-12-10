-- Read-only operator check for the specific ObserveArchiveStage closure on the current stand.
-- Run over validated TLS against the BuildSystem metadata catalog, not master.
SET NOCOUNT ON;
IF UPPER(CONVERT(nvarchar(128), SERVERPROPERTY('MachineName'))) <> N'SK-CICD-1C-01'
   OR SERVERPROPERTY('InstanceName') IS NOT NULL OR DB_NAME() <> N'BuildSystem'
    THROW 51000, 'Unexpected metadata endpoint.', 1;

DECLARE @environment uniqueidentifier = '54825511-35c9-4fe5-a51f-d46c00ea8251';
DECLARE @reservation uniqueidentifier = 'cfb65e37-b64d-4f5c-9006-dbbcb9042ab2';
DECLARE @intent uniqueidentifier = 'ab6b9adb-e550-47e9-b6c5-eea3a14590e7';
DECLARE @evidence uniqueidentifier = '287f09e1-2089-46a6-83bb-a68f6f46fba5';
DECLARE @job uniqueidentifier = '2a2e49da-05c5-44cf-93c4-de0ff594869a';

SELECT e.State AS EnvironmentState, e.HasUnsettledProvisioningOperation, j.Kind AS JobKind,
       j.State AS JobState, r.State AS ReservationState, r.StagingBytes,
       c.ClosedAt, CASE WHEN c.RestoreIntentId = @intent AND c.ReservationId = @reservation
                        AND c.EvidenceReceiptId = @evidence THEN 1 ELSE 0 END AS ClosurePinsMatch,
       (SELECT COUNT(*) FROM dbo.StagingAllocationReleases AS s WHERE s.ReservationId = r.Id) AS StagingReleases,
       (SELECT COUNT(*) FROM dbo.TargetCreationOperations AS o WHERE o.RestoreIntentId = @intent) AS CreationOperations
FROM dbo.TestEnvironments AS e
JOIN dbo.EnvironmentRequests AS q ON q.Id = e.RequestId AND q.EnvironmentId = e.Id
JOIN dbo.EnvironmentJobs AS j ON j.Id = q.JobId AND j.EnvironmentId = e.Id
JOIN dbo.EnvironmentReservations AS r ON r.Id = e.ReservationId
LEFT JOIN dbo.ObservationClosures AS c ON c.EnvironmentId = e.Id
WHERE e.Id = @environment AND j.Id = @job AND r.Id = @reservation;

IF @@ROWCOUNT <> 1 THROW 51000, 'Expected exactly one pinned environment.', 1;
-- After POST expect ObservationClosed / 0 / ObserveArchiveStage / StageCompleted / Held /
-- 16687989 / non-null ClosedAt / ClosurePinsMatch=1 / StagingReleases=0 / CreationOperations=0.
-- This is not a RAC/SQL absence check or a replacement for the API quota proof.
