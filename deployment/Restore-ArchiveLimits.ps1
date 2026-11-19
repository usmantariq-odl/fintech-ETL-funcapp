param(
    [Parameter(Mandatory=$true)][string]$BackupPath
)
$ErrorActionPreference = 'Stop'
$backup = Get-Content -LiteralPath $BackupPath -Raw | ConvertFrom-Json
$allowed = @('EtlArchiveMaxEntries','EtlArchiveMaxInputBytes','EtlArchiveMaxEntryBytes','EtlArchiveMaxTotalBytes')
$scope = @('--subscription', $backup.subscription, '-g', $backup.resourceGroup, '-n', $backup.app)
$remove = @()
$restore = @()
foreach ($name in $allowed) {
    $old = $backup.settings.$name
    if ($null -eq $old) { $remove += $name }
    else { $restore += "$name=$($old.value)" }
}
if ($remove.Count) {
    & az functionapp config appsettings delete @scope --setting-names @remove --output none
    if ($LASTEXITCODE) { throw 'Restoring absent archive settings failed.' }
}
if ($restore.Count) {
    & az functionapp config appsettings set @scope --settings @restore --output none
    if ($LASTEXITCODE) { throw 'Restoring archive settings failed.' }
}
Write-Output "Restored only the four archive-limit settings for $($backup.app)."
