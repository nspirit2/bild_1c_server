# Read-only evidence for automatic blank-IB creation. This script never grants admission.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][guid]$PoolId
)

$ErrorActionPreference = 'Stop'
if ($PoolId -eq [guid]::Empty) { throw 'A nonempty pool ID is required.' }

$sql = @'
IF CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')) <> N'SK-CICD-1C-01'
    OR SERVERPROPERTY('InstanceName') IS NOT NULL
    OR DB_NAME() <> N'BuildSystem'
    THROW 51000, 'Unexpected SQL endpoint.', 1;

SELECT CONVERT(nvarchar(128), SERVERPROPERTY('Edition')) AS SqlEdition,
       CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')) AS SqlVersion,
       (SELECT is_enabled FROM sys.resource_governor_configuration) AS GovernorEnabled,
       (SELECT CASE WHEN classifier_function_id > 0 THEN 1 ELSE 0 END
        FROM sys.resource_governor_configuration) AS GovernorClassifierConfigured,
       IS_SRVROLEMEMBER(N'sysadmin', N'ci') AS CiSysadmin;

SELECT p.Enabled, p.SupportsDt, p.IsolationVerified, p.ResourceLimitVerified,
       p.ScheduledJobsSuppressionVerified, p.MaxConcurrentProvisioning,
       (SELECT COUNT(*) FROM dbo.TestEnvironments e
        JOIN dbo.EnvironmentReservations r ON r.Id = e.ReservationId
        WHERE r.PoolId = p.Id AND e.HasUnsettledProvisioningOperation = 1) AS UnsettledReservations
FROM dbo.EnvironmentPools p WHERE p.Id = @PoolId;
'@

$connection = [Data.SqlClient.SqlConnection]::new(
    'Server=sk-cicd-1c-01.erkapharm.ru;Database=BuildSystem;Integrated Security=True;Encrypt=True;TrustServerCertificate=False;Connect Timeout=5;Pooling=False')
$reader = $null
$command = $null
try {
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandTimeout = 8
    $command.CommandText = $sql
    $command.Parameters.Add('@PoolId', [Data.SqlDbType]::UniqueIdentifier).Value = $PoolId
    $reader = $command.ExecuteReader()
    if (!$reader.Read()) { throw 'SQL endpoint evidence unavailable.' }
    $edition = $reader.GetString(0)
    $version = $reader.GetString(1)
    $governorEnabled = if (!$reader.IsDBNull(2)) { [bool]$reader.GetValue(2) }
    $classifierConfigured = if (!$reader.IsDBNull(3)) { [bool]$reader.GetValue(3) }
    $ciSysadmin = if (!$reader.IsDBNull(4)) { [bool]$reader.GetValue(4) }
    if (!$reader.NextResult() -or !$reader.Read()) { throw 'Requested pool not found.' }
    $enabled = $reader.GetBoolean(0)
    $supportsDt = $reader.GetBoolean(1)
    $isolation = $reader.GetBoolean(2)
    $limits = $reader.GetBoolean(3)
    $jobs = $reader.GetBoolean(4)
    $max = $reader.GetInt32(5)
    $unsettled = $reader.GetInt32(6)
    $concerns = @(
        if (!$enabled -or !$supportsDt) { 'PoolDisabledOrDtUnsupported' }
        if (!$isolation) { 'IsolationNotVerified' }
        if (!$limits) { 'ResourceLimitsNotVerified' }
        if (!$jobs) { 'ScheduledJobSuppressionNotVerified' }
        if ($max -le $unsettled) { 'UnsettledReservationsFillPool' }
        if ($ciSysadmin -eq $true) { 'CiHasInstanceWideAccess' }
    )
    [ordered]@{
        SqlEdition = $edition
        SqlVersion = $version
        PoolId = $PoolId
        ResourceGovernorEnabled = $governorEnabled
        ResourceGovernorClassifierConfigured = $classifierConfigured
        CiSysadmin = $ciSysadmin
        MaxConcurrentProvisioning = $max
        UnsettledReservations = $unsettled
        Findings = $concerns
        AdmissionGranted = $false
    } | ConvertTo-Json -Compress
} finally {
    if ($reader) { $reader.Dispose() }
    if ($command) { $command.Dispose() }
    $connection.Dispose()
}
