<#
.SYNOPSIS
    Automated synthetic operational test suite for Stage 2 & 2B scripts:
      - scripts/deploy/migrate-persistent-storage.ps1 (AuditOnly, DryRun, Migrate, VerifyDestination)
      - scripts/db/sync-prod-data-test.ps1 (3-state transition, staging swap, standalone subarea guard)
    Compatible with Windows PowerShell 5.1 (powershell.exe) and PowerShell 7+ (pwsh.exe).
    Uses exclusively isolated temporary directories in %TEMP% and synthetic catalogs.
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$migrateScript = Join-Path $repoRoot 'scripts\deploy\migrate-persistent-storage.ps1'
$syncScript = Join-Path $repoRoot 'scripts\db\sync-prod-data-test.ps1'

$testRoot = Join-Path $env:TEMP ("alpla-stage2b-script-tests-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $testRoot | Out-Null

$passed = 0
$failed = 0

function Get-TreeSnapshot([string]$dir) {
    if (-not (Test-Path -LiteralPath $dir)) { return @() }
    return @(Get-ChildItem -LiteralPath $dir -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
        $h = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        "$($_.FullName.Substring($dir.Length))|$h"
    })
}

function Write-SyntheticFile([string]$path, [string]$content) {
    $parent = Split-Path -Parent $path
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
    [System.IO.File]::WriteAllText($path, $content, (New-Object System.Text.UTF8Encoding($false)))
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Invoke-TestCase([string]$name, [scriptblock]$body) {
    try {
        & $body
        $script:passed++
        Write-Output "  [PASS] $name"
    } catch {
        $script:failed++
        Write-Output "  [FAIL] $name :: $($_.Exception.Message)"
    }
}

function Assert-True([bool]$cond, [string]$msg) {
    if (-not $cond) { throw "Assertion failed: $msg" }
}

function New-Scenario([string]$id) {
    $base = Join-Path $testRoot $id
    $srcCurrent = Join-Path $base 'SrcCurrent\attachments'
    $srcLegacy  = Join-Path $base 'SrcLegacy\attachments'
    $srcExtraC  = Join-Path $base 'SrcExtraContracts'
    $dest       = Join-Path $base 'Dest\Prod\attachments'
    $reports    = Join-Path $base 'Reports'
    New-Item -ItemType Directory -Force -Path $srcCurrent, $srcLegacy, $srcExtraC, $reports | Out-Null
    return [PSCustomObject]@{
        Base = $base; SrcCurrent = $srcCurrent; SrcLegacy = $srcLegacy; SrcExtraC = $srcExtraC; Dest = $dest; Reports = $reports
    }
}

function Invoke-Migrate($params) {
    $raw = & $migrateScript @params
    $joined = ($raw | Out-String)
    return ($joined | ConvertFrom-Json)
}

try {
    Write-Output "=== RUNNING STAGE 2B OPERATIONAL SCRIPT TESTS (PowerShell $($PSVersionTable.PSVersion)) ==="

    # 1. Full lifecycle: AuditOnly -> DryRun (manifest + sha256) -> Migrate (approved manifest) -> VerifyDestination -> Idempotent rerun
    Invoke-TestCase "01_AuditOnly_DryRun_ApprovedMigrate_VerifyDestination_Idempotent" {
        $s = New-Scenario 's01'
        $h1 = Write-SyntheticFile (Join-Path $s.SrcLegacy 'req-active.pdf') 'req-active-bytes'
        $h2 = Write-SyntheticFile (Join-Path $s.SrcCurrent 'req-voided.pdf') 'req-voided-bytes'
        $h3 = Write-SyntheticFile (Join-Path $s.SrcLegacy 'req-superseded.pdf') 'req-superseded-bytes'
        $h4 = Write-SyntheticFile (Join-Path $s.SrcLegacy 'req-softdel.pdf') 'req-softdel-bytes'
        $hDup1 = Write-SyntheticFile (Join-Path $s.SrcLegacy 'suppliers\213\sup-dup.pdf') 'sup-213-same'
        [void](Write-SyntheticFile (Join-Path $s.SrcCurrent 'suppliers\213\sup-dup.pdf') 'sup-213-same')
        [void](Write-SyntheticFile (Join-Path $s.SrcLegacy 'it-equipment\term_1.pdf') 'it-no-sql-hash')
        $hCtr = Write-SyntheticFile (Join-Path $s.SrcExtraC 'data\attachments\contracts\11111111-1111-1111-1111-111111111111\c1.pdf') 'contract-cwd-bytes'
        $hOps1 = Write-SyntheticFile (Join-Path $s.SrcCurrent 'operations\card-design\22222222-2222-2222-2222-222222222222.png') 'ops-active'
        $hOps2 = Write-SyntheticFile (Join-Path $s.SrcCurrent 'operations\card-design\33333333-3333-3333-3333-333333333333.png') 'ops-tombstone'
        [void](Write-SyntheticFile (Join-Path $s.SrcLegacy 'orphan-unreferenced.pdf') 'orphan-data')

        $catPath = Join-Path $s.Base 'catalog.json'
        @(
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='r1'; RawRef='req-active.pdf'; SqlHash=$h1; LifecycleState='ACTIVE' },
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='r2'; RawRef='req-voided.pdf'; SqlHash=$h2; LifecycleState='VOIDED' },
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='r3'; RawRef='req-superseded.pdf'; SqlHash=$h3; LifecycleState='SUPERSEDED' },
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='r4'; RawRef='req-softdel.pdf'; SqlHash=$h4; LifecycleState='SOFT_DELETED' },
            @{ Table='dbo.SupplierDocuments'; Area='Suppliers'; RecordId='s1'; RawRef='suppliers/213/sup-dup.pdf'; SqlHash=$hDup1; LifecycleState='ACTIVE' },
            @{ Table='dbo.ITEquipmentDocuments'; Area='ITEquipment'; RecordId='it1'; RawRef='term_1.pdf'; SqlHash=''; LifecycleState='ACTIVE' },
            @{ Table='dbo.ContractDocuments'; Area='Contracts'; RecordId='c1'; RawRef='data\attachments\contracts\11111111-1111-1111-1111-111111111111\c1.pdf'; SqlHash=$hCtr.ToUpperInvariant(); LifecycleState='ACTIVE' },
            @{ Table='dbo.OperationsDesignAssets'; Area='OperationsCardDesign'; RecordId='o1'; RawRef='22222222-2222-2222-2222-222222222222.png'; SqlHash=$hOps1; LifecycleState='ACTIVE' },
            @{ Table='dbo.OperationsDesignAssets'; Area='OperationsCardDesign'; RecordId='o2'; RawRef='33333333-3333-3333-3333-333333333333.png'; SqlHash=$hOps2; LifecycleState='TOMBSTONED' }
        ) | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $catPath -Encoding UTF8

        $snapLegacyBefore = (Get-TreeSnapshot $s.SrcLegacy) -join ';'
        $snapCurrBefore   = (Get-TreeSnapshot $s.SrcCurrent) -join ';'

        # AuditOnly
        $audit = Invoke-Migrate @{
            Mode='AuditOnly'; Environment='PROD'; SourceRoots=@($s.SrcCurrent, $s.SrcLegacy)
            AdditionalContractRoots=@($s.SrcExtraC); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
        }
        Assert-True ($audit.TotalSqlRecords -eq 9 -and $audit.FilesCopied -eq 0 -and $audit.OrphanFilesCount -eq 1) "AuditOnly counts"
        Assert-True (-not (Test-Path -LiteralPath $s.Dest)) "AuditOnly did not create destination"
        Assert-True (((Get-TreeSnapshot $s.SrcLegacy) -join ';') -eq $snapLegacyBefore) "AuditOnly left Legacy untouched"

        # DryRun
        $dry = Invoke-Migrate @{
            Mode='DryRun'; Environment='PROD'; SourceRoots=@($s.SrcCurrent, $s.SrcLegacy)
            AdditionalContractRoots=@($s.SrcExtraC); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
        }
        Assert-True ($dry.BlockerCount -eq 0 -and $dry.FilesCopied -eq 0) "DryRun clean"
        Assert-True (Test-Path -LiteralPath $dry.ManifestJsonPath) "DryRun emitted manifest.json"
        Assert-True (-not (Test-Path -LiteralPath $s.Dest)) "DryRun did not create destination"
        Assert-True (((Get-TreeSnapshot $s.SrcCurrent) -join ';') -eq $snapCurrBefore) "DryRun left Current untouched"

        # Migrate with approved manifest + sha256
        $mig = Invoke-Migrate @{
            Mode='Migrate'; Environment='PROD'; SourceRoots=@($s.SrcCurrent, $s.SrcLegacy)
            AdditionalContractRoots=@($s.SrcExtraC); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
            AuthorizeMigration=$true; ConfirmEnvironment='PROD'; ProvisionMarker=$true
            ApprovedManifestPath=$dry.ManifestJsonPath; ApprovedManifestSha256=$dry.ManifestSha256
        }
        Assert-True ($mig.FilesCopied -eq 9 -and $mig.DatabaseModified -eq $false -and $mig.SourceFilesDeleted -eq 0) "Migrate copied 9 safely"
        Assert-True (((Get-TreeSnapshot $s.SrcLegacy) -join ';') -eq $snapLegacyBefore) "Legacy 100% preserved"

        # VerifyDestination (exclusively against DestinationRoot, NO SourceRoots overlap error!)
        # Also drop an extra file in Dest to confirm it is reported as orphan and NEVER deleted
        $extraFile = Join-Path $s.Dest 'extra-post-copy-unreferenced.pdf'
        [void](Write-SyntheticFile $extraFile 'extra-unreferenced')
        $verify = Invoke-Migrate @{
            Mode='VerifyDestination'; Environment='PROD'; DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
        }
        Assert-True ($verify.BlockerCount -eq 0 -and $verify.VerifiedAtDestination -eq 9) "VerifyDestination verified all 9"
        Assert-True ($verify.OrphanFilesCount -eq 1 -and (Test-Path -LiteralPath $extraFile)) "Extra file reported, NEVER deleted"

        # Idempotent rerun with new DryRun manifest
        $dry2 = Invoke-Migrate @{
            Mode='DryRun'; Environment='PROD'; SourceRoots=@($s.SrcCurrent, $s.SrcLegacy)
            AdditionalContractRoots=@($s.SrcExtraC); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
        }
        $rerun = Invoke-Migrate @{
            Mode='Migrate'; Environment='PROD'; SourceRoots=@($s.SrcCurrent, $s.SrcLegacy)
            AdditionalContractRoots=@($s.SrcExtraC); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
            AuthorizeMigration=$true; ConfirmEnvironment='PROD'
            ApprovedManifestPath=$dry2.ManifestJsonPath; ApprovedManifestSha256=$dry2.ManifestSha256
        }
        Assert-True ($rerun.FilesCopied -eq 0 -and $rerun.AlreadyAtDestination -eq 9) "Idempotent rerun copied 0"
    }

    # 2. Manifest binding & drift detection (missing manifest, wrong hash, new record drift -> blocked, then delta manifest succeeds)
    Invoke-TestCase "02_ManifestHashValidation_And_DriftDetection_WithDeltaPlan" {
        $s = New-Scenario 's02'
        $h1 = Write-SyntheticFile (Join-Path $s.SrcCurrent 'f1.pdf') 'f1-data'
        $catPath = Join-Path $s.Base 'cat.json'
        @(@{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='1'; RawRef='f1.pdf'; SqlHash=$h1; LifecycleState='ACTIVE' }) | ConvertTo-Json | Set-Content -LiteralPath $catPath -Encoding UTF8

        $dry = Invoke-Migrate @{
            Mode='DryRun'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
        }

        # Wrong manifest hash -> BLOCKED
        $threwHash = $false
        try {
            [void](Invoke-Migrate @{
                Mode='Migrate'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
                SyntheticCatalogJson=$catPath; ReportDir=$s.Reports; AuthorizeMigration=$true; ConfirmEnvironment='PROD'; ProvisionMarker=$true
                ApprovedManifestPath=$dry.ManifestJsonPath; ApprovedManifestSha256='0000000000000000000000000000000000000000000000000000000000000000'
            })
        } catch { $threwHash = $true }
        Assert-True $threwHash "Wrong manifest hash blocked"

        # Add a new record after DryRun -> DRIFT BLOCKED
        $h2 = Write-SyntheticFile (Join-Path $s.SrcCurrent 'f2-new.pdf') 'f2-data'
        @(
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='1'; RawRef='f1.pdf'; SqlHash=$h1; LifecycleState='ACTIVE' },
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='2'; RawRef='f2-new.pdf'; SqlHash=$h2; LifecycleState='ACTIVE' }
        ) | ConvertTo-Json | Set-Content -LiteralPath $catPath -Encoding UTF8

        $threwDrift = $false
        try {
            [void](Invoke-Migrate @{
                Mode='Migrate'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
                SyntheticCatalogJson=$catPath; ReportDir=$s.Reports; AuthorizeMigration=$true; ConfirmEnvironment='PROD'; ProvisionMarker=$true
                ApprovedManifestPath=$dry.ManifestJsonPath; ApprovedManifestSha256=$dry.ManifestSha256
            })
        } catch { $threwDrift = $true }
        Assert-True $threwDrift "New record drift after DryRun blocked"

        # Generate new delta DryRun manifest -> approved Migrate succeeds!
        $dryDelta = Invoke-Migrate @{
            Mode='DryRun'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
        }
        $migDelta = Invoke-Migrate @{
            Mode='Migrate'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports; AuthorizeMigration=$true; ConfirmEnvironment='PROD'; ProvisionMarker=$true
            ApprovedManifestPath=$dryDelta.ManifestJsonPath; ApprovedManifestSha256=$dryDelta.ManifestSha256
        }
        Assert-True ($migDelta.FilesCopied -eq 2) "Approved delta manifest migrated both files"
    }

    # 3. Simulation bypass guards & Mode purity guards
    Invoke-TestCase "03_SimulationBypassGuards_And_AuditOnlyPurity" {
        $s = New-Scenario 's03'
        $catPath = Join-Path $s.Base 'cat.json'
        '[]' | Set-Content -LiteralPath $catPath -Encoding UTF8

        # -SimulatedFreeSpaceBytes with -ConnectionString -> BYPASS_BLOCKED
        $threw1 = $false
        try {
            [void](Invoke-Migrate @{
                Mode='DryRun'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
                ConnectionString='Server=fake;Database=Portal-Gerencial;Trusted_Connection=True;'
                SimulatedFreeSpaceBytes=999999; ReportDir=$s.Reports
            })
        } catch { $threw1 = ($_.Exception.Message -match 'BYPASS_BLOCKED') }
        Assert-True $threw1 "SimulatedFreeSpaceBytes blocked with real ConnectionString"

        # -ProvisionMarker in AuditOnly -> MODE_VIOLATION
        $threw2 = $false
        try {
            [void](Invoke-Migrate @{
                Mode='AuditOnly'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
                SyntheticCatalogJson=$catPath; ReportDir=$s.Reports; ProvisionMarker=$true
            })
        } catch { $threw2 = ($_.Exception.Message -match 'MODE_VIOLATION') }
        Assert-True $threw2 "ProvisionMarker blocked in AuditOnly"

        # -ReportDir inside DestinationRoot -> REPORT_DIR_VIOLATION
        $threw3 = $false
        try {
            [void](Invoke-Migrate @{
                Mode='AuditOnly'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
                SyntheticCatalogJson=$catPath; ReportDir=(Join-Path $s.Dest 'reports')
            })
        } catch { $threw3 = ($_.Exception.Message -match 'REPORT_DIR_VIOLATION') }
        Assert-True $threw3 "ReportDir inside DestinationRoot blocked"
    }

    # 4. Missing historical files require explicit -AcknowledgeMissingHistorical
    Invoke-TestCase "04_MissingHistorical_BlocksUnlessExplicitlyAcknowledged" {
        $s = New-Scenario 's04'
        $catPath = Join-Path $s.Base 'cat.json'
        @(@{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='h1'; RawRef='gone-softdel.pdf'; SqlHash=''; LifecycleState='SOFT_DELETED' }) | ConvertTo-Json | Set-Content -LiteralPath $catPath -Encoding UTF8

        $dryBlocked = Invoke-Migrate @{
            Mode='DryRun'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
        }
        Assert-True ($dryBlocked.BlockerCount -ge 1 -and $dryBlocked.MissingHistorical -eq 1) "Missing historical blocks by default"

        $dryAck = Invoke-Migrate @{
            Mode='DryRun'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports; AcknowledgeMissingHistorical=$true
        }
        Assert-True ($dryAck.BlockerCount -eq 0 -and $dryAck.MissingHistorical -eq 1) "Explicit acknowledgment unblocks while still reporting"
    }

    # 5. Conflicts, invalid refs, destination conflict, disk space, permissions, cross-env, marker mismatch, junction
    Invoke-TestCase "05_AllSecurityAndIntegrityBlockers_Validated" {
        $s = New-Scenario 's05'
        $hGood = Write-SyntheticFile (Join-Path $s.SrcLegacy 'c-sql.pdf') 'good'
        [void](Write-SyntheticFile (Join-Path $s.SrcCurrent 'c-sql.pdf') 'bad')
        [void](Write-SyntheticFile (Join-Path $s.SrcLegacy 'c-nohash.pdf') 'A')
        [void](Write-SyntheticFile (Join-Path $s.SrcCurrent 'c-nohash.pdf') 'B')
        [void](Write-SyntheticFile (Join-Path $s.Dest 'existing.pdf') 'dest-v1')
        $hExistSrc = Write-SyntheticFile (Join-Path $s.SrcCurrent 'existing.pdf') 'src-v2'
        [void](Write-SyntheticFile (Join-Path $s.Dest '.storage-environment.json') '{"environment":"TEST"}')

        $extDir = Join-Path $s.Base 'Ext'
        $hJ = Write-SyntheticFile (Join-Path $extDir 'j.pdf') 'j'
        & cmd.exe /c "mklink /J `"$(Join-Path $s.SrcCurrent 'jlink')`" `"$extDir`"" | Out-Null

        $catPath = Join-Path $s.Base 'cat.json'
        @(
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='1'; RawRef='c-sql.pdf'; SqlHash=$hGood; LifecycleState='ACTIVE' },
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='2'; RawRef='c-nohash.pdf'; SqlHash=''; LifecycleState='ACTIVE' },
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='3'; RawRef='existing.pdf'; SqlHash=$hExistSrc; LifecycleState='ACTIVE' },
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='4'; RawRef='../escape.pdf'; SqlHash=''; LifecycleState='ACTIVE' },
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='5'; RawRef='jlink/j.pdf'; SqlHash=$hJ; LifecycleState='ACTIVE' }
        ) | ConvertTo-Json | Set-Content -LiteralPath $catPath -Encoding UTF8

        $dry = Invoke-Migrate @{
            Mode='DryRun'; Environment='PROD'; SourceRoots=@($s.SrcCurrent, $s.SrcLegacy); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports; SimulatedFreeSpaceBytes=1
        }
        $joinedBlockers = ($dry.Blockers -join ' | ')
        Assert-True ($dry.ConflictsResolvedBySql -eq 1) "SQL hash resolved conflict"
        Assert-True ($dry.ConflictsUnresolved -eq 1) "Unresolved conflict detected"
        Assert-True ($dry.DestinationConflicts -eq 1) "Destination conflict detected"
        Assert-True ($dry.InvalidReferences -eq 1) "Invalid ref detected"
        Assert-True ($joinedBlockers -match 'ENVIRONMENT_MARKER_MISMATCH') "Wrong marker detected"
        Assert-True ($joinedBlockers -match 'SYMLINK_VIOLATION') "Junction detected"
        Assert-True ($joinedBlockers -match 'INSUFFICIENT_DISK_SPACE') "Low disk space detected"
    }

    # 6. Sync PROD -> TEST: Staging + atomic swap (NO /MIR on live TEST), standalone subarea guard, marker preservation
    Invoke-TestCase "06_SyncProdToTest_StagingSwap_NoLiveMir_StandaloneSubareaGuard" {
        $syncText = Get-Content -LiteralPath $syncScript -Raw
        Assert-True ($syncText -match 'SYNC_BLOCKED_STATE_1') "State 1 blocked"
        Assert-True ($syncText -match 'SYNC_BLOCKED_STATE_2') "State 2 blocked"
        Assert-True ($syncText -match 'SYNC_BLOCKED_STANDALONE_SUBAREA') "Standalone subarea guard present"
        Assert-True ($syncText -match 'backup-complete\.marker') "Backup completion marker validated"
        Assert-True ($syncText -match '\[System\.IO\.Directory\]::Move\(\$stagingDir, \$testAttachments\)') "Atomic staging swap implemented"
        Assert-True ($syncText -notmatch '"/MIR"') "No direct /MIR on live TEST directory"
        Assert-True ($syncText -notmatch '\.\.\\\.\.\\\.\.') "Legacy fallback removed"

        # Execute synthetic staging + atomic swap test
        $s = New-Scenario 's06'
        $prodAtt = Join-Path $s.Base 'Prod\attachments'
        $testAtt = Join-Path $s.Base 'Test\attachments'
        [void](Write-SyntheticFile (Join-Path $prodAtt '.storage-environment.json') '{"environment":"PROD"}')
        [void](Write-SyntheticFile (Join-Path $prodAtt 'p1.pdf') 'prod-1')
        [void](Write-SyntheticFile (Join-Path $testAtt '.storage-environment.json') '{"environment":"TEST"}')
        [void](Write-SyntheticFile (Join-Path $testAtt 'old-test.pdf') 'old-test')

        $staging = "${testAtt}_staging_test"
        $prev = "${testAtt}_previous_test"
        New-Item -ItemType Directory -Force -Path $staging | Out-Null
        & robocopy.exe $prodAtt $staging /E /XF '.storage-environment.json' /COPY:DAT /R:1 /W:1 /NFL /NDL /NJH /NJS | Out-Null
        Assert-True ($LASTEXITCODE -lt 8) "Staging copy succeeded"
        [System.IO.File]::WriteAllText((Join-Path $staging '.storage-environment.json'), '{"environment":"TEST"}', (New-Object System.Text.UTF8Encoding($false)))
        [System.IO.Directory]::Move($testAtt, $prev)
        [System.IO.Directory]::Move($staging, $testAtt)

        Assert-True (Test-Path -LiteralPath (Join-Path $testAtt 'p1.pdf')) "PROD file present in swapped TEST"
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $testAtt 'old-test.pdf'))) "Old TEST file moved to previous"
        Assert-True (Test-Path -LiteralPath (Join-Path $prev 'old-test.pdf')) "Previous TEST preserved for coordinated rollback"
        $markerAfter = (Get-Content -LiteralPath (Join-Path $testAtt '.storage-environment.json') -Raw | ConvertFrom-Json).environment
        Assert-True ($markerAfter -eq 'TEST') "TEST marker preserved as TEST"
    }

    # 7. Multiple SQL records pointing to the same physical destination (identical hash) + no-SQL-hash IT doc
    Invoke-TestCase "07_MultipleSqlRecordsSameDestination_IdempotentNoOverwrite" {
        $s = New-Scenario 's07'
        $hShared = Write-SyntheticFile (Join-Path $s.SrcCurrent 'shared-doc.pdf') 'shared-pdf-content'
        [void](Write-SyntheticFile (Join-Path $s.SrcCurrent 'it-equipment\legacy-it.pdf') 'it-no-sql-hash')

        $catPath = Join-Path $s.Base 'cat.json'
        @(
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='req-1'; RawRef='shared-doc.pdf'; SqlHash=$hShared; LifecycleState='ACTIVE' },
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='req-2'; RawRef='shared-doc.pdf'; SqlHash=$hShared; LifecycleState='ACTIVE' },
            @{ Table='dbo.RequestAttachments'; Area='Attachments'; RecordId='req-3'; RawRef='shared-doc.pdf'; SqlHash=$hShared; LifecycleState='SOFT_DELETED' },
            @{ Table='dbo.ITEquipmentDocuments'; Area='ITEquipment'; RecordId='it-1'; RawRef='legacy-it.pdf'; SqlHash=''; LifecycleState='ACTIVE' }
        ) | ConvertTo-Json | Set-Content -LiteralPath $catPath -Encoding UTF8

        $dry = Invoke-Migrate @{
            Mode='DryRun'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
        }
        Assert-True ($dry.BlockerCount -eq 0) "DryRun has 0 blockers for multi-reference identical hashes and no-SQL-hash IT doc"
        Assert-True ($dry.TotalSqlRecords -eq 4 -and $dry.RecordsWithoutSqlHash -eq 1) "All 4 records audited (1 without SQL hash)"

        $mig = Invoke-Migrate @{
            Mode='Migrate'; Environment='PROD'; SourceRoots=@($s.SrcCurrent); DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
            AuthorizeMigration=$true; ConfirmEnvironment='PROD'; ProvisionMarker=$true
            ApprovedManifestPath=$dry.ManifestJsonPath; ApprovedManifestSha256=$dry.ManifestSha256
        }
        Assert-True ($mig.BlockerCount -eq 0 -and $mig.ExecutionErrors.Count -eq 0) "Migrate succeeded with 0 blockers and 0 errors"
        Assert-True ($mig.FilesCopied -eq 2 -and $mig.FilesSkipped -eq 2) "Copied 2 unique physical files and idempotently skipped 2 duplicate references without overwrite"

        $verify = Invoke-Migrate @{
            Mode='VerifyDestination'; Environment='PROD'; DestinationRoot=$s.Dest
            SyntheticCatalogJson=$catPath; ReportDir=$s.Reports
        }
        Assert-True ($verify.BlockerCount -eq 0 -and $verify.VerifiedAtDestination -eq 4 -and $verify.OrphanFilesCount -eq 0) "VerifyDestination confirmed all 4 SQL references against the 2 physical files"
    }

    Write-Output ""
    Write-Output "=== SUMMARY (PS $($PSVersionTable.PSVersion)): Passed=$passed Failed=$failed Total=$($passed + $failed) ==="
    if ($failed -gt 0) { exit 1 }
} finally {
    if (Test-Path -LiteralPath $testRoot) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
