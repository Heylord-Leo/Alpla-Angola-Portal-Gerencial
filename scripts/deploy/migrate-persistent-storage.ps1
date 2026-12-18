<#
.SYNOPSIS
    Audits, dry-runs, migrates, and verifies persistent physical documents for Alpla Portal Gerencial.
    Compatible with Windows PowerShell 5.1 (powershell.exe) and PowerShell 7+ (pwsh.exe).

.DESCRIPTION
    Modes:
      - AuditOnly (default, strictly read-only): queries all 5 SQL tables, locates files across
        configured sources, validates SHA-256, classifies lifecycle states, detects missing files,
        conflicts, duplicates, invalid refs and orphans. Writes ONLY to -ReportDir.
      - DryRun (strictly read-only): runs AuditOnly + disk-space, ACL, isolation, marker and
        symlink/junction checks, emitting an auditable manifest JSON + SHA-256 hash file
        (*_manifest.json and *_manifest.sha256) required to authorize -Mode Migrate.
      - Migrate: requires -AuthorizeMigration, -ConfirmEnvironment matching -Environment,
        -ApprovedManifestPath and -ApprovedManifestSha256. Verifies manifest hash and detects any
        SQL or physical drift since DryRun (aborting on drift and emitting a delta manifest if new
        records appeared). Copies atomically via .tmp + SHA-256 verification without overwrite,
        preserving 100% of source files and making ZERO SQL modifications.
      - VerifyDestination (strictly read-only): validates all 5 SQL tables exclusively against
        -DestinationRoot (post-migration / pre-cutover gate) without SourceRoots overlap conflict,
        and reports any extra/unreferenced files in -DestinationRoot without deleting them.
#>
[CmdletBinding()]
param(
    [ValidateSet('AuditOnly', 'DryRun', 'Migrate', 'VerifyDestination')]
    [string]$Mode = 'AuditOnly',

    [Parameter(Mandatory = $true)]
    [ValidateSet('PROD', 'TEST', 'STAGING', 'DEV')]
    [string]$Environment,

    [string[]]$SourceRoots = @(),

    [Parameter(Mandatory = $true)]
    [string]$DestinationRoot,

    [string[]]$AdditionalContractRoots = @(),

    [string]$SuppliersDestination = '',
    [string]$ITEquipmentDestination = '',
    [string]$ContractsDestination = '',
    [string]$OperationsDestination = '',

    [string]$ConnectionString = '',
    [string]$SyntheticCatalogJson = '',

    [Parameter(Mandatory = $true)]
    [string]$ReportDir,

    [switch]$AuthorizeMigration,
    [string]$ConfirmEnvironment = '',
    [string]$ApprovedManifestPath = '',
    [string]$ApprovedManifestSha256 = '',
    [switch]$ProvisionMarker,
    [bool]$IncludeSoftDeleted = $true,
    [switch]$AcknowledgeMissingHistorical,
    [switch]$SkipWriteProbe,
    [long]$SimulatedFreeSpaceBytes = -1
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$MarkerFileName = '.storage-environment.json'
$InvalidExtraChars = [char[]]@('*', '?', '"', '<', '>', '|')

# ─────────────────────────────────────────────────────────────────────────────
# PowerShell 5.1 & 7+ compatible path & symlink helpers
# ─────────────────────────────────────────────────────────────────────────────
function Test-IsUncOrDevicePath([string]$p) {
    return $p.StartsWith('\\') -or $p.StartsWith('//')
}

function Test-IsDriveRelativePath([string]$p) {
    if (($p.StartsWith('\') -or $p.StartsWith('/')) -and -not (Test-IsUncOrDevicePath $p)) { return $true }
    if ($p.Length -ge 2 -and [char]::IsLetter($p[0]) -and $p[1] -eq ':') {
        if ($p.Length -eq 2 -or ($p[2] -ne '\' -and $p[2] -ne '/')) { return $true }
    }
    return $false
}

function Test-IsFullyQualifiedLocalPath([string]$p) {
    if ([string]::IsNullOrWhiteSpace($p)) { return $false }
    if (Test-IsUncOrDevicePath $p) { return $false }
    if (Test-IsDriveRelativePath $p) { return $false }
    return ($p -match '^[A-Za-z]:[\\/]')
}

function Test-HasTraversalSegment([string]$p) {
    $segs = $p -split '[\\/]'
    return ($segs -contains '..')
}

function Test-IsDriveRoot([string]$fullPath) {
    $root = [System.IO.Path]::GetPathRoot($fullPath)
    if ([string]::IsNullOrEmpty($root)) { return $false }
    return [string]::Equals($fullPath.TrimEnd('\', '/'), $root.TrimEnd('\', '/'), [System.StringComparison]::OrdinalIgnoreCase)
}

function Normalize-DirPath([string]$p) {
    $full = [System.IO.Path]::GetFullPath($p).TrimEnd('\', '/')
    if ($full.Length -eq 2 -and [char]::IsLetter($full[0]) -and $full[1] -eq ':') { return "$full\" }
    return $full
}

function Test-IsInsideOrEqual([string]$candidate, [string]$root) {
    $c = Normalize-DirPath $candidate
    $r = Normalize-DirPath $root
    if ([string]::Equals($c, $r, [System.StringComparison]::OrdinalIgnoreCase)) { return $true }
    $rSep = if ($r.EndsWith('\')) { $r } else { "$r\" }
    return $c.StartsWith($rSep, [System.StringComparison]::OrdinalIgnoreCase)
}

function Get-RelativeSubPath([string]$rootDir, [string]$targetPath) {
    $r = Normalize-DirPath $rootDir
    $t = [System.IO.Path]::GetFullPath($targetPath)
    $rSep = if ($r.EndsWith('\')) { $r } else { "$r\" }
    if (-not $t.StartsWith($rSep, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $null
    }
    return $t.Substring($rSep.Length)
}

function Test-IsSymlinkOrJunction([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return $false }
    $item = Get-Item -LiteralPath $path -Force
    # PowerShell 7+ (.NET 6+) exposes LinkTarget (null for OneDrive cloud placeholders)
    if ($null -ne $item.PSObject.Properties['LinkTarget']) {
        $lt = $item.LinkTarget
        if ($null -ne $lt -and [string]$lt -ne '') { return $true }
    }
    # Windows PowerShell 5.1 exposes LinkType ('SymbolicLink', 'Junction')
    if ($null -ne $item.PSObject.Properties['LinkType']) {
        $ltype = [string]$item.LinkType
        if ($ltype -eq 'SymbolicLink' -or $ltype -eq 'Junction') { return $true }
    }
    return $false
}

function Test-HasAnyLinkSegment([string]$rootDir, [string]$targetPath) {
    if (Test-IsSymlinkOrJunction $rootDir) { return $true }
    $rel = Get-RelativeSubPath $rootDir $targetPath
    if ($null -eq $rel) { return $true }
    $parts = $rel -split '[\\/]' | Where-Object { $_ -ne '' }
    $cur = $rootDir
    foreach ($part in $parts) {
        $cur = Join-Path $cur $part
        if (Test-IsSymlinkOrJunction $cur) { return $true }
    }
    return $false
}

function Get-FileSha256Lower([string]$path) {
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-StringSha256Lower([string]$text) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($text)
        $hash = $sha.ComputeHash($bytes)
        return ([System.BitConverter]::ToString($hash).Replace('-', '').ToLowerInvariant())
    } finally {
        $sha.Dispose()
    }
}

function Assert-ValidConfiguredPath([string]$path, [string]$label) {
    if ([string]::IsNullOrWhiteSpace($path)) { throw "CONFIG_INVALID: $label cannot be empty." }
    if ($path.IndexOfAny($InvalidExtraChars) -ge 0) { throw "CONFIG_INVALID: $label contains invalid characters: $path" }
    if (Test-IsUncOrDevicePath $path) { throw "CONFIG_INVALID: $label cannot be a UNC or device path: $path" }
    if (Test-IsDriveRelativePath $path) { throw "CONFIG_INVALID: $label cannot be drive-relative: $path" }
    if (-not (Test-IsFullyQualifiedLocalPath $path)) { throw "CONFIG_INVALID: $label must be a fully-qualified local absolute path: $path" }
    if (Test-HasTraversalSegment $path) { throw "CONFIG_INVALID: $label cannot contain '..': $path" }
    $norm = Normalize-DirPath $path
    if (Test-IsDriveRoot $norm) { throw "CONFIG_INVALID: $label cannot be a drive root: $norm" }
    return $norm
}

function Assert-EnvironmentPathIsolation([string]$path, [string]$envCode, [string]$label) {
    $slash = "/" + ($path.Replace('\', '/').Trim('/')) + "/"
    if ($envCode -eq 'TEST' -and $slash -match '/prod/') {
        throw "CROSS_ENVIRONMENT_VIOLATION: Environment TEST cannot use path containing '/Prod/' for $label ($path)."
    }
    if ($envCode -eq 'PROD' -and $slash -match '/test/') {
        throw "CROSS_ENVIRONMENT_VIOLATION: Environment PROD cannot use path containing '/Test/' for $label ($path)."
    }
}

function Validate-DestinationMarker([string]$destRoot, [string]$expectedEnv) {
    $markerPath = Join-Path $destRoot $MarkerFileName
    if (-not (Test-Path -LiteralPath $markerPath)) {
        return [PSCustomObject]@{ Present = $false; Valid = $true; MarkerEnv = $null; Error = $null }
    }
    if (Test-IsSymlinkOrJunction $markerPath) {
        return [PSCustomObject]@{ Present = $true; Valid = $false; MarkerEnv = $null; Error = "Marker file '$markerPath' cannot be a symlink." }
    }
    try {
        $json = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
        $envRaw = [string]$json.environment
        $norm = switch ($envRaw.Trim().ToUpperInvariant()) {
            'PRODUCTION' { 'PROD' } 'PROD' { 'PROD' } 'TEST' { 'TEST' } 'STAGING' { 'STAGING' } 'DEVELOPMENT' { 'DEV' } 'DEV' { 'DEV' }
            default { $envRaw.Trim().ToUpperInvariant() }
        }
        if ($norm -ne $expectedEnv) {
            return [PSCustomObject]@{ Present = $true; Valid = $false; MarkerEnv = $norm; Error = "ENVIRONMENT_MARKER_MISMATCH: Destination marker declares '$envRaw', expected '$expectedEnv'." }
        }
        return [PSCustomObject]@{ Present = $true; Valid = $true; MarkerEnv = $norm; Error = $null }
    } catch {
        return [PSCustomObject]@{ Present = $true; Valid = $false; MarkerEnv = $null; Error = "Failed to parse marker '$markerPath': $($_.Exception.Message)" }
    }
}

function Normalize-SqlReference([string]$area, [string]$rawRef) {
    if ([string]::IsNullOrWhiteSpace($rawRef)) {
        return [PSCustomObject]@{ IsValid = $false; NormalizedRel = $null; Error = 'Empty storage reference' }
    }
    $t = $rawRef.Trim()
    if ($t.IndexOfAny($InvalidExtraChars) -ge 0) {
        return [PSCustomObject]@{ IsValid = $false; NormalizedRel = $null; Error = 'Invalid characters in storage reference' }
    }
    if ((Test-IsUncOrDevicePath $t) -or (Test-IsDriveRelativePath $t) -or (Test-IsFullyQualifiedLocalPath $t) -or [System.IO.Path]::IsPathRooted($t)) {
        return [PSCustomObject]@{ IsValid = $false; NormalizedRel = $null; Error = "Rooted or UNC reference not allowed: $rawRef" }
    }
    $s = $t.Replace('\', '/').Trim()
    switch ($area) {
        'Suppliers' {
            if ($s.StartsWith('suppliers/', [System.StringComparison]::OrdinalIgnoreCase)) { $s = $s.Substring('suppliers/'.Length) }
        }
        'Contracts' {
            if ($s.StartsWith('data/attachments/contracts/', [System.StringComparison]::OrdinalIgnoreCase)) { $s = $s.Substring('data/attachments/contracts/'.Length) }
            elseif ($s.StartsWith('contracts/', [System.StringComparison]::OrdinalIgnoreCase)) { $s = $s.Substring('contracts/'.Length) }
        }
        'ITEquipment' {
            if ($s.StartsWith('data/attachments/it-equipment/', [System.StringComparison]::OrdinalIgnoreCase)) { $s = $s.Substring('data/attachments/it-equipment/'.Length) }
            elseif ($s.StartsWith('it-equipment/', [System.StringComparison]::OrdinalIgnoreCase)) { $s = $s.Substring('it-equipment/'.Length) }
        }
        'OperationsCardDesign' {
            if ($s.StartsWith('data/attachments/operations/card-design/', [System.StringComparison]::OrdinalIgnoreCase)) { $s = $s.Substring('data/attachments/operations/card-design/'.Length) }
        }
        'Attachments' {
            if ($s -match '^(suppliers|contracts|it-equipment|operations)/') {
                return [PSCustomObject]@{ IsValid = $false; NormalizedRel = $null; Error = "Cross-area reference in RequestAttachments: $rawRef" }
            }
        }
    }
    if ([string]::IsNullOrWhiteSpace($s) -or (Test-HasTraversalSegment $s)) {
        return [PSCustomObject]@{ IsValid = $false; NormalizedRel = $null; Error = "Path traversal or empty normalized reference: $rawRef" }
    }
    return [PSCustomObject]@{ IsValid = $true; NormalizedRel = $s.Replace('/', '\'); Error = $null }
}

function Load-SqlCatalog([string]$connStr, [string]$syntheticPath) {
    if (-not [string]::IsNullOrWhiteSpace($syntheticPath)) {
        if (-not (Test-Path -LiteralPath $syntheticPath)) { throw "SyntheticCatalogJson not found: $syntheticPath" }
        $raw = Get-Content -LiteralPath $syntheticPath -Raw | ConvertFrom-Json
        return [PSCustomObject]@{
            ServerName   = 'SYNTHETIC-HARNESS'
            DatabaseName = "SYNTHETIC-$Environment"
            Records      = @($raw)
        }
    }

    if ([string]::IsNullOrWhiteSpace($connStr)) {
        throw "Either -ConnectionString or -SyntheticCatalogJson (offline test harness only) must be provided."
    }

    $records = New-Object System.Collections.Generic.List[object]
    $conn = New-Object System.Data.SqlClient.SqlConnection($connStr)
    $conn.Open()
    $serverName = ''
    $dbName = ''
    try {
        $idCmd = $conn.CreateCommand()
        $idCmd.CommandText = "SELECT @@SERVERNAME AS ServerName, DB_NAME() AS DatabaseName"
        $idReader = $idCmd.ExecuteReader()
        if ($idReader.Read()) {
            $serverName = [string]$idReader['ServerName']
            $dbName = [string]$idReader['DatabaseName']
        }
        $idReader.Close()

        if ($Environment -eq 'PROD' -and $dbName -match 'Test') {
            throw "DATABASE_ENVIRONMENT_MISMATCH: Environment=PROD cannot audit TEST database [$dbName]."
        }
        if ($Environment -eq 'TEST' -and $dbName -eq 'Portal-Gerencial') {
            throw "DATABASE_ENVIRONMENT_MISMATCH: Environment=TEST cannot audit PROD database [$dbName]."
        }

        $queries = @(
            @{
                Table = 'dbo.RequestAttachments'; Area = 'Attachments'
                Sql = @"
SELECT CAST(Id AS NVARCHAR(64)) AS RecordId, StorageReference AS RawRef, LOWER(ISNULL(FileHash, '')) AS SqlHash,
       CASE
           WHEN IsDeleted = 1 THEN 'SOFT_DELETED'
           WHEN VoidedAtUtc IS NOT NULL THEN 'VOIDED'
           WHEN SupersededAtUtc IS NOT NULL THEN 'SUPERSEDED'
           ELSE 'ACTIVE'
       END AS LifecycleState
FROM dbo.RequestAttachments
"@
            },
            @{
                Table = 'dbo.SupplierDocuments'; Area = 'Suppliers'
                Sql = @"
SELECT CAST(Id AS NVARCHAR(64)) AS RecordId, StoragePath AS RawRef, LOWER(ISNULL(FileHash, '')) AS SqlHash,
       CASE WHEN IsDeleted = 1 THEN 'SOFT_DELETED' ELSE 'ACTIVE' END AS LifecycleState
FROM dbo.SupplierDocuments
"@
            },
            @{
                Table = 'dbo.ITEquipmentDocuments'; Area = 'ITEquipment'
                Sql = @"
SELECT CAST(Id AS NVARCHAR(64)) AS RecordId, StorageReference AS RawRef, LOWER(ISNULL(FileHash, '')) AS SqlHash,
       CASE WHEN IsDeleted = 1 THEN 'SOFT_DELETED' ELSE 'ACTIVE' END AS LifecycleState
FROM dbo.ITEquipmentDocuments
"@
            },
            @{
                Table = 'dbo.ContractDocuments'; Area = 'Contracts'
                Sql = @"
SELECT CAST(Id AS NVARCHAR(64)) AS RecordId, StoragePath AS RawRef, LOWER(ISNULL(FileHash, '')) AS SqlHash,
       CASE WHEN IsDeleted = 1 THEN 'SOFT_DELETED' ELSE 'ACTIVE' END AS LifecycleState
FROM dbo.ContractDocuments
"@
            },
            @{
                Table = 'dbo.OperationsDesignAssets'; Area = 'OperationsCardDesign'
                Sql = @"
SELECT CAST(Id AS NVARCHAR(64)) AS RecordId, StorageReference AS RawRef, LOWER(ISNULL(Sha256, '')) AS SqlHash,
       CASE WHEN DeletedAtUtc IS NOT NULL THEN 'TOMBSTONED' ELSE 'ACTIVE' END AS LifecycleState
FROM dbo.OperationsDesignAssets
"@
            }
        )

        foreach ($q in $queries) {
            $existsCmd = $conn.CreateCommand()
            $existsCmd.CommandText = "SELECT CASE WHEN OBJECT_ID('$($q.Table)', 'U') IS NOT NULL THEN 1 ELSE 0 END"
            if ([int]$existsCmd.ExecuteScalar() -ne 1) { continue }

            $cmd = $conn.CreateCommand()
            $cmd.CommandTimeout = 120
            $cmd.CommandText = $q.Sql
            $reader = $cmd.ExecuteReader()
            while ($reader.Read()) {
                $records.Add([PSCustomObject]@{
                    Table          = $q.Table
                    Area           = $q.Area
                    RecordId       = [string]$reader['RecordId']
                    RawRef         = [string]$reader['RawRef']
                    SqlHash        = ([string]$reader['SqlHash']).Trim().ToLowerInvariant()
                    LifecycleState = [string]$reader['LifecycleState']
                })
            }
            $reader.Close()
        }
    } finally {
        $conn.Close()
    }
    return [PSCustomObject]@{ ServerName = $serverName; DatabaseName = $dbName; Records = $records }
}

# ─────────────────────────────────────────────────────────────────────────────
# 1. Pre-flight security & parameter guards
# ─────────────────────────────────────────────────────────────────────────────
# Block simulation/bypass parameters whenever running against a real SQL database
$isRealSqlRun = -not [string]::IsNullOrWhiteSpace($ConnectionString)
if ($isRealSqlRun) {
    if (-not [string]::IsNullOrWhiteSpace($SyntheticCatalogJson)) {
        throw "BYPASS_BLOCKED: -SyntheticCatalogJson cannot be combined with -ConnectionString."
    }
    if ($SimulatedFreeSpaceBytes -ge 0) {
        throw "BYPASS_BLOCKED: -SimulatedFreeSpaceBytes is forbidden in real SQL runs (TEST/PROD)."
    }
    if ($SkipWriteProbe) {
        throw "BYPASS_BLOCKED: -SkipWriteProbe is forbidden in real SQL runs (TEST/PROD)."
    }
}

# ProvisionMarker is ONLY permitted in Migrate mode with explicit authorization
if ($ProvisionMarker -and $Mode -ne 'Migrate') {
    throw "MODE_VIOLATION: -ProvisionMarker is forbidden in '$Mode' mode. Only -Mode Migrate with -AuthorizeMigration may provision a marker."
}

if ($Mode -eq 'Migrate') {
    if (-not $AuthorizeMigration) {
        throw "AUTHORIZATION_REQUIRED: -Mode Migrate requires explicit -AuthorizeMigration switch."
    }
    if ($ConfirmEnvironment -ne $Environment) {
        throw "AUTHORIZATION_REQUIRED: -Mode Migrate requires -ConfirmEnvironment '$Environment' to match -Environment."
    }
    if ([string]::IsNullOrWhiteSpace($ApprovedManifestPath) -or [string]::IsNullOrWhiteSpace($ApprovedManifestSha256)) {
        throw "MANIFEST_REQUIRED: -Mode Migrate requires -ApprovedManifestPath and -ApprovedManifestSha256 from a prior DryRun."
    }
}

if ($Mode -ne 'VerifyDestination' -and ($null -eq $SourceRoots -or $SourceRoots.Count -eq 0)) {
    throw "CONFIG_INVALID: -SourceRoots is mandatory for mode '$Mode'."
}

$normDestRoot = Assert-ValidConfiguredPath $DestinationRoot 'DestinationRoot'
Assert-EnvironmentPathIsolation $normDestRoot $Environment 'DestinationRoot'

$normReportDir = Assert-ValidConfiguredPath $ReportDir 'ReportDir'
if (Test-IsInsideOrEqual $normReportDir $normDestRoot) {
    throw "REPORT_DIR_VIOLATION: -ReportDir '$normReportDir' cannot be inside DestinationRoot '$normDestRoot'."
}

$destAreas = @{
    Attachments          = $normDestRoot
    Suppliers            = if ($SuppliersDestination)   { Assert-ValidConfiguredPath $SuppliersDestination 'SuppliersDestination' }   else { Join-Path $normDestRoot 'suppliers' }
    ITEquipment          = if ($ITEquipmentDestination) { Assert-ValidConfiguredPath $ITEquipmentDestination 'ITEquipmentDestination' } else { Join-Path $normDestRoot 'it-equipment' }
    Contracts            = if ($ContractsDestination)   { Assert-ValidConfiguredPath $ContractsDestination 'ContractsDestination' }   else { Join-Path $normDestRoot 'contracts' }
    OperationsCardDesign = if ($OperationsDestination)  { Assert-ValidConfiguredPath $OperationsDestination 'OperationsDestination' } else { Join-Path $normDestRoot 'operations\card-design' }
}

foreach ($areaKey in $destAreas.Keys) {
    Assert-EnvironmentPathIsolation $destAreas[$areaKey] $Environment "Destination[$areaKey]"
}

$normSources = @()
if ($Mode -ne 'VerifyDestination') {
    foreach ($sr in $SourceRoots) {
        $ns = Assert-ValidConfiguredPath $sr 'SourceRoot'
        if (Test-IsInsideOrEqual $normDestRoot $ns -or Test-IsInsideOrEqual $ns $normDestRoot) {
            throw "OVERLAP_VIOLATION: DestinationRoot '$normDestRoot' cannot overlap SourceRoot '$ns'. Use -Mode VerifyDestination to audit DestinationRoot directly."
        }
        if (Test-IsInsideOrEqual $normReportDir $ns) {
            throw "REPORT_DIR_VIOLATION: -ReportDir '$normReportDir' cannot be inside SourceRoot '$ns'."
        }
        if (Test-IsSymlinkOrJunction $ns) {
            throw "SYMLINK_VIOLATION: SourceRoot '$ns' is a symlink or directory junction."
        }
        $normSources += $ns
    }
}

$normExtraContracts = @()
foreach ($cr in $AdditionalContractRoots) {
    if (-not [string]::IsNullOrWhiteSpace($cr)) {
        $nc = Assert-ValidConfiguredPath $cr 'AdditionalContractRoot'
        if (Test-IsSymlinkOrJunction $nc) { throw "SYMLINK_VIOLATION: AdditionalContractRoot '$nc' is a symlink or junction." }
        $normExtraContracts += $nc
    }
}

if (Test-Path -LiteralPath $normDestRoot) {
    if (Test-IsSymlinkOrJunction $normDestRoot) {
        throw "SYMLINK_VIOLATION: DestinationRoot '$normDestRoot' is a symlink or directory junction."
    }
}

$blockers = New-Object System.Collections.Generic.List[string]
$warnings = New-Object System.Collections.Generic.List[string]

$markerCheck = Validate-DestinationMarker $normDestRoot $Environment
if (-not $markerCheck.Valid) {
    $blockers.Add($markerCheck.Error)
}
if (($Mode -eq 'Migrate' -and -not $markerCheck.Present -and -not $ProvisionMarker) -or ($Mode -eq 'VerifyDestination' -and -not $markerCheck.Present)) {
    $blockers.Add("MARKER_MISSING: Destination '$normDestRoot' has no '$MarkerFileName'.")
}
if ($Mode -eq 'VerifyDestination' -and -not (Test-Path -LiteralPath $normDestRoot)) {
    $blockers.Add("DESTINATION_MISSING: DestinationRoot '$normDestRoot' does not exist.")
}

# Write permission check ONLY in DryRun (read-only ACL check) and Migrate (probe) — NEVER in AuditOnly/VerifyDestination
if (Test-Path -LiteralPath $normDestRoot) {
    if (-not $SkipWriteProbe -and ($Mode -eq 'DryRun' -or $Mode -eq 'Migrate')) {
        try {
            if ($Mode -eq 'Migrate') {
                $probeFile = Join-Path $normDestRoot (".migrate-write-probe-" + [Guid]::NewGuid().ToString('N') + ".tmp")
                [System.IO.File]::WriteAllText($probeFile, 'probe')
                Remove-Item -LiteralPath $probeFile -Force
            } else {
                $acl = Get-Acl -LiteralPath $normDestRoot -ErrorAction Stop
                if ($null -eq $acl) { throw "ACL returned null" }
            }
        } catch {
            $blockers.Add("PERMISSION_DENIED: Destination '$normDestRoot' is not accessible/writable: $($_.Exception.Message)")
        }
    }
} elseif ($Mode -eq 'Migrate' -and -not $ProvisionMarker) {
    $blockers.Add("DESTINATION_MISSING: Pre-provisioned DestinationRoot '$normDestRoot' does not exist.")
}

# ─────────────────────────────────────────────────────────────────────────────
# 2. Load SQL Catalog (read-only) & Evaluate every record
# ─────────────────────────────────────────────────────────────────────────────
$catalogResult = Load-SqlCatalog -connStr $ConnectionString -syntheticPath $SyntheticCatalogJson
$serverName = $catalogResult.ServerName
$databaseName = $catalogResult.DatabaseName
$catalog = $catalogResult.Records

$planItems = New-Object System.Collections.Generic.List[object]
$referencedSourcePaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$referencedDestPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$totalBytesToCopy = [long]0

function Get-CandidateSourcePath([string]$srcRoot, [string]$area, [string]$normalizedRel) {
    switch ($area) {
        'Attachments'          { return Join-Path $srcRoot $normalizedRel }
        'Suppliers'            { return Join-Path (Join-Path $srcRoot 'suppliers') $normalizedRel }
        'ITEquipment'          { return Join-Path (Join-Path $srcRoot 'it-equipment') $normalizedRel }
        'Contracts'            { return Join-Path (Join-Path $srcRoot 'contracts') $normalizedRel }
        'OperationsCardDesign' { return Join-Path (Join-Path $srcRoot 'operations\card-design') $normalizedRel }
    }
}

foreach ($rec in $catalog) {
    $area = [string]$rec.Area
    $state = [string]$rec.LifecycleState
    $sqlHash = ([string]$rec.SqlHash).Trim().ToLowerInvariant()
    $hasSqlHash = -not [string]::IsNullOrWhiteSpace($sqlHash)
    $isHistoricalOnly = ($state -eq 'SOFT_DELETED' -or $state -eq 'TOMBSTONED')

    $norm = Normalize-SqlReference $area ([string]$rec.RawRef)
    if (-not $norm.IsValid) {
        $blockers.Add("INVALID_REFERENCE [$($rec.Table)/$($rec.RecordId)]: $($norm.Error)")
        $planItems.Add([PSCustomObject]@{
            Table = $rec.Table; Area = $area; RecordId = $rec.RecordId; LifecycleState = $state
            RawRef = $rec.RawRef; NormalizedRel = ''; SqlHash = $sqlHash; HasSqlHash = $hasSqlHash
            Status = 'INVALID_REFERENCE'; Action = 'BLOCK'; SelectedSource = ''; DestinationPath = ''
            SourceHash = ''; FileSizeBytes = 0; Detail = $norm.Error
        })
        continue
    }

    $destBase = $destAreas[$area]
    $destPath = [System.IO.Path]::GetFullPath((Join-Path $destBase $norm.NormalizedRel))
    [void]$referencedDestPaths.Add($destPath)

    if ((Test-Path -LiteralPath $destBase) -and (Test-HasAnyLinkSegment $destBase $destPath)) {
        $blockers.Add("SYMLINK_VIOLATION [$($rec.Table)/$($rec.RecordId)]: Destination path traverses symlink/junction: $destPath")
        $planItems.Add([PSCustomObject]@{
            Table = $rec.Table; Area = $area; RecordId = $rec.RecordId; LifecycleState = $state
            RawRef = $rec.RawRef; NormalizedRel = $norm.NormalizedRel; SqlHash = $sqlHash; HasSqlHash = $hasSqlHash
            Status = 'SYMLINK_VIOLATION'; Action = 'BLOCK'; SelectedSource = ''; DestinationPath = $destPath
            SourceHash = ''; FileSizeBytes = 0; Detail = 'Destination traverses symlink/junction'
        })
        continue
    }

    $destExists = Test-Path -LiteralPath $destPath -PathType Leaf
    $destHash = if ($destExists) { Get-FileSha256Lower $destPath } else { '' }

    # VerifyDestination mode: validate exclusively against DestinationRoot
    if ($Mode -eq 'VerifyDestination') {
        $vStatus = ''
        $vAction = 'OK'
        $vDetail = ''
        if (-not $destExists) {
            if ($isHistoricalOnly) {
                $vStatus = 'MISSING_HISTORICAL'
                $vAction = if ($AcknowledgeMissingHistorical) { 'WARN' } else { 'BLOCK' }
                $vDetail = "Historical ($state) file absent at destination."
                if ($AcknowledgeMissingHistorical) { $warnings.Add("MISSING_HISTORICAL [$($rec.Table)/$($rec.RecordId)]") }
                else { $blockers.Add("MISSING_HISTORICAL [$($rec.Table)/$($rec.RecordId)]: pass -AcknowledgeMissingHistorical after review.") }
            } else {
                $vStatus = 'MISSING_ACTIVE'
                $vAction = 'BLOCK'
                $vDetail = "Active/auditable ($state) file missing at destination."
                $blockers.Add("MISSING_ACTIVE [$($rec.Table)/$($rec.RecordId)]: $destPath")
            }
        } elseif ($hasSqlHash -and $destHash -ne $sqlHash) {
            $vStatus = 'DESTINATION_HASH_MISMATCH'
            $vAction = 'BLOCK'
            $vDetail = "Destination SHA-256 ($destHash) != SQL SHA-256 ($sqlHash)."
            $blockers.Add("DESTINATION_HASH_MISMATCH [$($rec.Table)/$($rec.RecordId)]: $vDetail")
        } else {
            $vStatus = 'VERIFIED_AT_DESTINATION'
            $vDetail = if ($hasSqlHash) { 'Verified against SQL SHA-256.' } else { 'Present at destination (no SQL hash recorded).' }
        }
        $planItems.Add([PSCustomObject]@{
            Table = $rec.Table; Area = $area; RecordId = $rec.RecordId; LifecycleState = $state
            RawRef = $rec.RawRef; NormalizedRel = $norm.NormalizedRel; SqlHash = $sqlHash; HasSqlHash = $hasSqlHash
            Status = $vStatus; Action = $vAction; SelectedSource = ''; DestinationPath = $destPath
            SourceHash = $destHash; FileSizeBytes = if ($destExists) { [long](Get-Item -LiteralPath $destPath).Length } else { 0 }; Detail = $vDetail
        })
        continue
    }

    # AuditOnly / DryRun / Migrate: locate in ordered source roots
    $foundSources = New-Object System.Collections.Generic.List[object]
    foreach ($sr in $normSources) {
        $cand = Get-CandidateSourcePath $sr $area $norm.NormalizedRel
        if (Test-Path -LiteralPath $cand -PathType Leaf) {
            if (Test-HasAnyLinkSegment $sr $cand) {
                $blockers.Add("SYMLINK_VIOLATION [$($rec.Table)/$($rec.RecordId)]: Source file traverses symlink/junction: $cand")
                continue
            }
            $fi = Get-Item -LiteralPath $cand
            $h = Get-FileSha256Lower $cand
            $foundSources.Add([PSCustomObject]@{ Path = $cand; Hash = $h; Size = [long]$fi.Length })
            [void]$referencedSourcePaths.Add($cand)
        }
    }
    if ($area -eq 'Contracts') {
        foreach ($cr in $normExtraContracts) {
            foreach ($cand in @((Join-Path $cr $norm.NormalizedRel), (Join-Path (Join-Path $cr 'data\attachments\contracts') $norm.NormalizedRel))) {
                if ((Test-Path -LiteralPath $cand -PathType Leaf) -and -not ($foundSources | Where-Object { $_.Path -ieq $cand })) {
                    if (Test-HasAnyLinkSegment $cr $cand) {
                        $blockers.Add("SYMLINK_VIOLATION [$($rec.Table)/$($rec.RecordId)]: Extra contract source traverses symlink/junction: $cand")
                        continue
                    }
                    $fi = Get-Item -LiteralPath $cand
                    $h = Get-FileSha256Lower $cand
                    $foundSources.Add([PSCustomObject]@{ Path = $cand; Hash = $h; Size = [long]$fi.Length })
                    [void]$referencedSourcePaths.Add($cand)
                }
            }
        }
    }

    $status = ''
    $action = 'SKIP'
    $selectedSrc = $null
    $detail = ''

    if ($foundSources.Count -eq 0) {
        if ($destExists) {
            if (-not $hasSqlHash -or $destHash -eq $sqlHash) {
                $status = 'ALREADY_AT_DESTINATION_MATCH'
                $action = 'SKIP'
                $detail = if ($hasSqlHash) { 'Already present at destination with verified SQL SHA-256.' } else { 'Already present at destination (no SQL hash recorded).' }
            } else {
                $status = 'DESTINATION_CONFLICT'
                $action = 'BLOCK'
                $detail = "Destination file hash ($destHash) mismatches SQL hash ($sqlHash) and no source found."
                $blockers.Add("DESTINATION_CONFLICT [$($rec.Table)/$($rec.RecordId)]: $detail")
            }
        } else {
            if ($isHistoricalOnly) {
                $status = 'MISSING_HISTORICAL'
                if ($AcknowledgeMissingHistorical) {
                    $action = 'SKIP'
                    $detail = "Historical ($state) file missing in all sources (explicitly acknowledged)."
                    $warnings.Add("MISSING_HISTORICAL_ACK [$($rec.Table)/$($rec.RecordId)]: $detail")
                } else {
                    $action = 'BLOCK'
                    $detail = "Historical ($state) file missing in all sources. Review and pass -AcknowledgeMissingHistorical if expected."
                    $blockers.Add("MISSING_HISTORICAL [$($rec.Table)/$($rec.RecordId)]: $detail")
                }
            } else {
                $status = 'MISSING_ACTIVE'
                $action = 'BLOCK'
                $detail = "Active/auditable ($state) file missing in all configured sources."
                $blockers.Add("MISSING_ACTIVE [$($rec.Table)/$($rec.RecordId)]: $detail")
            }
        }
    } else {
        $distinctHashes = @($foundSources | Select-Object -ExpandProperty Hash -Unique)
        if ($distinctHashes.Count -eq 1) {
            $selectedSrc = $foundSources[0]
            if ($hasSqlHash -and $selectedSrc.Hash -ne $sqlHash) {
                $status = 'SQL_HASH_MISMATCH'
                $action = 'BLOCK'
                $detail = "Source hash ($($selectedSrc.Hash)) does not match SQL hash ($sqlHash)."
                $blockers.Add("SQL_HASH_MISMATCH [$($rec.Table)/$($rec.RecordId)]: $detail")
            } else {
                $status = if ($foundSources.Count -gt 1) { 'DUPLICATE_IDENTICAL_HASH' } else { 'FOUND_SINGLE_SOURCE' }
                if (-not $hasSqlHash) {
                    $detail = 'No SQL hash recorded; physical SHA-256 computed for copy integrity only (does not prove historical DB integrity).'
                    $warnings.Add("NO_SQL_HASH [$($rec.Table)/$($rec.RecordId)]")
                }
            }
        } else {
            if ($hasSqlHash) {
                $matchingSql = @($foundSources | Where-Object { $_.Hash -eq $sqlHash })
                if ($matchingSql.Count -ge 1) {
                    $selectedSrc = $matchingSql[0]
                    $status = 'CONFLICT_RESOLVED_BY_SQL_HASH'
                    $detail = "Divergent hashes across sources; selected '$($selectedSrc.Path)' matching authoritative SQL SHA-256 ($sqlHash)."
                    $warnings.Add("CONFLICT_RESOLVED_BY_SQL_HASH [$($rec.Table)/$($rec.RecordId)]: $detail")
                } else {
                    $status = 'CONFLICT_UNRESOLVED'
                    $action = 'BLOCK'
                    $detail = "Divergent hashes ($($distinctHashes -join ', ')) and NONE match SQL hash ($sqlHash)."
                    $blockers.Add("CONFLICT_UNRESOLVED [$($rec.Table)/$($rec.RecordId)]: $detail")
                }
            } else {
                $status = 'CONFLICT_UNRESOLVED'
                $action = 'BLOCK'
                $detail = "Divergent hashes ($($distinctHashes -join ', ')) and no SQL hash exists to arbitrate."
                $blockers.Add("CONFLICT_UNRESOLVED [$($rec.Table)/$($rec.RecordId)]: $detail")
            }
        }

        if ($null -ne $selectedSrc -and $action -ne 'BLOCK') {
            if ($isHistoricalOnly -and -not $IncludeSoftDeleted) {
                $action = 'SKIP_HISTORICAL_EXCLUDED'
            } elseif ($destExists) {
                if ($destHash -eq $selectedSrc.Hash) {
                    $status = 'ALREADY_AT_DESTINATION_MATCH'
                    $action = 'SKIP'
                    $detail = 'Already present at destination with identical SHA-256 (idempotent skip).'
                } else {
                    $status = 'DESTINATION_CONFLICT'
                    $action = 'BLOCK'
                    $detail = "Destination file exists with different SHA-256 ($destHash vs source $($selectedSrc.Hash)). Overwrite forbidden."
                    $blockers.Add("DESTINATION_CONFLICT [$($rec.Table)/$($rec.RecordId)]: $detail")
                }
            } else {
                $action = 'COPY'
                $totalBytesToCopy += $selectedSrc.Size
            }
        }
    }

    $planItems.Add([PSCustomObject]@{
        Table           = $rec.Table
        Area            = $area
        RecordId        = $rec.RecordId
        LifecycleState  = $state
        RawRef          = $rec.RawRef
        NormalizedRel   = $norm.NormalizedRel
        SqlHash         = $sqlHash
        HasSqlHash      = $hasSqlHash
        Status          = $status
        Action          = $action
        SelectedSource  = if ($null -ne $selectedSrc) { $selectedSrc.Path } else { '' }
        DestinationPath = $destPath
        SourceHash      = if ($null -ne $selectedSrc) { $selectedSrc.Hash } else { '' }
        FileSizeBytes   = if ($null -ne $selectedSrc) { $selectedSrc.Size } else { [long]0 }
        Detail          = $detail
    })
}

# ─────────────────────────────────────────────────────────────────────────────
# 3. Orphan scan (strictly read-only, never deletes)
# ─────────────────────────────────────────────────────────────────────────────
$orphans = New-Object System.Collections.Generic.List[object]
if ($Mode -eq 'VerifyDestination') {
    if (Test-Path -LiteralPath $normDestRoot) {
        foreach ($f in (Get-ChildItem -LiteralPath $normDestRoot -Recurse -File -ErrorAction SilentlyContinue)) {
            if ($f.Name -ieq $MarkerFileName) { continue }
            if (-not $referencedDestPaths.Contains($f.FullName)) {
                $orphans.Add([PSCustomObject]@{ SourceRoot = $normDestRoot; FullPath = $f.FullName; SizeBytes = [long]$f.Length })
            }
        }
    }
} else {
    foreach ($sr in $normSources) {
        if (-not (Test-Path -LiteralPath $sr)) { continue }
        foreach ($f in (Get-ChildItem -LiteralPath $sr -Recurse -File -ErrorAction SilentlyContinue)) {
            if ($f.Name -ieq $MarkerFileName) { continue }
            if (-not $referencedSourcePaths.Contains($f.FullName)) {
                $orphans.Add([PSCustomObject]@{ SourceRoot = $sr; FullPath = $f.FullName; SizeBytes = [long]$f.Length })
            }
        }
    }
}

# ─────────────────────────────────────────────────────────────────────────────
# 4. Free disk space check (DryRun & Migrate)
# ─────────────────────────────────────────────────────────────────────────────
$requiredBytes = [long]([math]::Ceiling($totalBytesToCopy * 1.15))
$availableBytes = [long]-1
if ($Mode -eq 'DryRun' -or $Mode -eq 'Migrate') {
    if ($SimulatedFreeSpaceBytes -ge 0) {
        $availableBytes = $SimulatedFreeSpaceBytes
    } else {
        $driveRoot = [System.IO.Path]::GetPathRoot($normDestRoot)
        $driveInfo = New-Object System.IO.DriveInfo($driveRoot)
        $availableBytes = [long]$driveInfo.AvailableFreeSpace
    }
    if ($availableBytes -lt $requiredBytes) {
        $blockers.Add("INSUFFICIENT_DISK_SPACE: Required $requiredBytes bytes (with 15% margin), available $availableBytes bytes on destination drive.")
    }
}

# ─────────────────────────────────────────────────────────────────────────────
# 5. Approved DryRun Manifest Verification (Migrate mode)
# ─────────────────────────────────────────────────────────────────────────────
$manifestId = [Guid]::NewGuid().ToString('D')
$approvedManifestId = $null
$driftDetected = $false

if ($Mode -eq 'Migrate') {
    if (-not (Test-Path -LiteralPath $ApprovedManifestPath -PathType Leaf)) {
        $blockers.Add("MANIFEST_NOT_FOUND: Approved manifest '$ApprovedManifestPath' does not exist.")
    } else {
        $actualManifestHash = Get-FileSha256Lower $ApprovedManifestPath
        if ($actualManifestHash -ne $ApprovedManifestSha256.Trim().ToLowerInvariant()) {
            $blockers.Add("MANIFEST_HASH_MISMATCH: Expected '$ApprovedManifestSha256', actual '$actualManifestHash'.")
        } else {
            $approved = Get-Content -LiteralPath $ApprovedManifestPath -Raw | ConvertFrom-Json
            $approvedManifestId = [string]$approved.ManifestId
            if ($approved.Environment -ne $Environment) { $blockers.Add("MANIFEST_ENV_MISMATCH: Manifest='$($approved.Environment)', Current='$Environment'.") }
            if ($approved.DatabaseName -ne $databaseName) { $blockers.Add("MANIFEST_DB_MISMATCH: Manifest='$($approved.DatabaseName)', Current='$databaseName'.") }
            if ($approved.ServerName -ne $serverName) { $blockers.Add("MANIFEST_SERVER_MISMATCH: Manifest='$($approved.ServerName)', Current='$serverName'.") }
            if ($approved.DestinationRoot -ne $normDestRoot) { $blockers.Add("MANIFEST_DEST_MISMATCH: Manifest='$($approved.DestinationRoot)', Current='$normDestRoot'.") }
            if ((@($approved.SourceRoots) -join '|') -ne ($normSources -join '|')) { $blockers.Add("MANIFEST_SOURCES_MISMATCH: SourceRoots differ from approved manifest.") }

            # Compare current plan items against approved manifest items
            $approvedMap = @{}
            foreach ($ai in @($approved.Items)) {
                $approvedMap["$($ai.Table)|$($ai.RecordId)"] = $ai
            }
            $currentKeys = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
            foreach ($ci in $planItems) {
                $key = "$($ci.Table)|$($ci.RecordId)"
                [void]$currentKeys.Add($key)
                if (-not $approvedMap.ContainsKey($key)) {
                    $driftDetected = $true
                    $blockers.Add("MANIFEST_DRIFT_NEW_RECORD [$key]: Record appeared after DryRun. Generate and approve a new delta DryRun manifest.")
                } else {
                    $ai = $approvedMap[$key]
                    if ($ai.SqlHash -ne $ci.SqlHash -or $ai.SourceHash -ne $ci.SourceHash -or $ai.DestinationPath -ne $ci.DestinationPath) {
                        $driftDetected = $true
                        $blockers.Add("MANIFEST_DRIFT_CHANGED [$key]: SQL hash, source hash, or destination path changed since DryRun.")
                    }
                }
            }
            foreach ($ak in $approvedMap.Keys) {
                if (-not $currentKeys.Contains($ak)) {
                    $driftDetected = $true
                    $blockers.Add("MANIFEST_DRIFT_REMOVED [$ak]: Record present in DryRun manifest is no longer in SQL.")
                }
            }
        }
    }
}

# ─────────────────────────────────────────────────────────────────────────────
# 6. Execute atomic, non-overwriting, resumable copy ONLY in Migrate mode
# ─────────────────────────────────────────────────────────────────────────────
$copiedCount = 0
$skippedCount = 0
$executionErrors = New-Object System.Collections.Generic.List[string]

if ($Mode -eq 'Migrate' -and $blockers.Count -eq 0) {
    if ($ProvisionMarker) {
        if (-not (Test-Path -LiteralPath $normDestRoot)) {
            New-Item -ItemType Directory -Force -Path $normDestRoot | Out-Null
        }
        $markerPath = Join-Path $normDestRoot $MarkerFileName
        if (-not (Test-Path -LiteralPath $markerPath)) {
            $markerJson = (@{ environment = $Environment; provisionedAtUtc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json -Compress)
            [System.IO.File]::WriteAllText($markerPath, $markerJson, (New-Object System.Text.UTF8Encoding($false)))
        }
    }
    foreach ($areaDir in $destAreas.Values) {
        if (-not (Test-Path -LiteralPath $areaDir)) {
            New-Item -ItemType Directory -Force -Path $areaDir | Out-Null
        }
    }

    foreach ($item in $planItems) {
        if ($item.Action -ne 'COPY') {
            $skippedCount++
            continue
        }

        $src = $item.SelectedSource
        $dst = $item.DestinationPath
        $dstParent = Split-Path -Parent $dst
        if (-not (Test-Path -LiteralPath $dstParent)) {
            New-Item -ItemType Directory -Force -Path $dstParent | Out-Null
        }

        $preHash = Get-FileSha256Lower $src
        if ($preHash -ne $item.SourceHash) {
            $executionErrors.Add("SOURCE_CHANGED_DURING_MIGRATION [$($item.RecordId)]: expected $($item.SourceHash), got $preHash")
            continue
        }

        if (Test-Path -LiteralPath $dst) {
            $existingDstHash = Get-FileSha256Lower $dst
            if ($existingDstHash -eq $preHash) { $skippedCount++; continue }
            $executionErrors.Add("DESTINATION_APPEARED_CONFLICT [$($item.RecordId)]: $dst already exists with hash $existingDstHash")
            continue
        }

        $tmp = "$dst.migrating." + [Guid]::NewGuid().ToString('N') + ".tmp"
        try {
            Copy-Item -LiteralPath $src -Destination $tmp -ErrorAction Stop
            $postHash = Get-FileSha256Lower $tmp
            if ($postHash -ne $preHash) { throw "POST_COPY_HASH_MISMATCH: source=$preHash, copied=$postHash" }
            if ($item.HasSqlHash -and $postHash -ne $item.SqlHash) { throw "POST_COPY_SQL_HASH_MISMATCH: sql=$($item.SqlHash), copied=$postHash" }
            [System.IO.File]::Move($tmp, $dst)
            $copiedCount++
        } catch {
            if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
            $executionErrors.Add("COPY_FAILED [$($item.RecordId)]: $($_.Exception.Message)")
        }
    }
}

# ─────────────────────────────────────────────────────────────────────────────
# 7. Write consolidated reports & auditable manifest JSON + SHA-256 (in ReportDir ONLY)
# ─────────────────────────────────────────────────────────────────────────────
if (-not (Test-Path -LiteralPath $normReportDir)) {
    New-Item -ItemType Directory -Force -Path $normReportDir | Out-Null
}
$ts = Get-Date -Format 'yyyyMMdd_HHmmss'
$summaryPath = Join-Path $normReportDir "storage_migration_${Mode}_${Environment}_${ts}_summary.json"
$manifestCsvPath = Join-Path $normReportDir "storage_migration_${Mode}_${Environment}_${ts}_manifest.csv"
$manifestJsonPath = Join-Path $normReportDir "storage_migration_${Mode}_${Environment}_${ts}_manifest.json"
$manifestShaPath = Join-Path $normReportDir "storage_migration_${Mode}_${Environment}_${ts}_manifest.sha256"
$orphansPath = Join-Path $normReportDir "storage_migration_${Mode}_${Environment}_${ts}_orphans.csv"

$planItemsArr = $planItems.ToArray()
$manifestPayload = [ordered]@{
    ManifestId      = $manifestId
    GeneratedAtUtc  = [DateTime]::UtcNow.ToString('o')
    Mode            = $Mode
    Environment     = $Environment
    ServerName      = $serverName
    DatabaseName    = $databaseName
    SourceRoots     = @($normSources)
    DestinationRoot = $normDestRoot
    TotalRecords    = $planItemsArr.Length
    PlannedCopies   = @($planItemsArr | Where-Object { $_.Action -eq 'COPY' }).Count
    Items           = $planItemsArr
}
$manifestJsonText = $manifestPayload | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($manifestJsonPath, $manifestJsonText, (New-Object System.Text.UTF8Encoding($false)))
$manifestSha256 = Get-FileSha256Lower $manifestJsonPath
[System.IO.File]::WriteAllText($manifestShaPath, $manifestSha256, (New-Object System.Text.UTF8Encoding($false)))

$planItems | Export-Csv -LiteralPath $manifestCsvPath -NoTypeInformation -Encoding UTF8
$orphans | Export-Csv -LiteralPath $orphansPath -NoTypeInformation -Encoding UTF8

$summary = [ordered]@{
    Mode                    = $Mode
    Environment             = $Environment
    ServerName              = $serverName
    DatabaseName            = $databaseName
    PowerShellVersion       = $PSVersionTable.PSVersion.ToString()
    TimestampUtc            = [DateTime]::UtcNow.ToString('o')
    ManifestId              = $manifestId
    ApprovedManifestId      = $approvedManifestId
    ManifestJsonPath        = $manifestJsonPath
    ManifestSha256          = $manifestSha256
    ManifestCsvPath         = $manifestCsvPath
    OrphansPath             = $orphansPath
    SummaryPath             = $summaryPath
    DestinationRoot         = $normDestRoot
    SourceRoots             = @($normSources)
    TotalSqlRecords         = $planItems.Count
    PlannedCopies           = @($planItems | Where-Object { $_.Action -eq 'COPY' }).Count
    AlreadyAtDestination    = @($planItems | Where-Object { $_.Status -eq 'ALREADY_AT_DESTINATION_MATCH' }).Count
    VerifiedAtDestination   = @($planItems | Where-Object { $_.Status -eq 'VERIFIED_AT_DESTINATION' }).Count
    DuplicatesIdentical     = @($planItems | Where-Object { $_.Status -eq 'DUPLICATE_IDENTICAL_HASH' }).Count
    ConflictsResolvedBySql  = @($planItems | Where-Object { $_.Status -eq 'CONFLICT_RESOLVED_BY_SQL_HASH' }).Count
    ConflictsUnresolved     = @($planItems | Where-Object { $_.Status -eq 'CONFLICT_UNRESOLVED' }).Count
    DestinationConflicts    = @($planItems | Where-Object { $_.Status -eq 'DESTINATION_CONFLICT' }).Count
    MissingActive           = @($planItems | Where-Object { $_.Status -eq 'MISSING_ACTIVE' }).Count
    MissingHistorical       = @($planItems | Where-Object { $_.Status -eq 'MISSING_HISTORICAL' }).Count
    InvalidReferences       = @($planItems | Where-Object { $_.Status -eq 'INVALID_REFERENCE' }).Count
    RecordsWithoutSqlHash   = @($planItems | Where-Object { -not $_.HasSqlHash }).Count
    OrphanFilesCount        = $orphans.Count
    TotalBytesToCopy        = $totalBytesToCopy
    RequiredBytesWithMargin = $requiredBytes
    AvailableBytes          = $availableBytes
    MarkerPresent           = $markerCheck.Present
    MarkerEnvironment       = $markerCheck.MarkerEnv
    FilesCopied             = $copiedCount
    FilesSkipped            = $skippedCount
    DriftDetected           = $driftDetected
    BlockerCount            = $blockers.Count
    Blockers                = $blockers.ToArray()
    Warnings                = $warnings.ToArray()
    ExecutionErrors         = $executionErrors.ToArray()
    DatabaseModified        = $false
    SourceFilesDeleted      = 0
}

[System.IO.File]::WriteAllText($summaryPath, ($summary | ConvertTo-Json -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
Write-Output ($summary | ConvertTo-Json -Depth 4)

if (($Mode -eq 'Migrate' -or $Mode -eq 'VerifyDestination') -and ($blockers.Count -gt 0 -or $executionErrors.Count -gt 0)) {
    throw "${Mode}_ABORTED: $($blockers.Count) blocker(s), $($executionErrors.Count) execution error(s). See $summaryPath."
}
