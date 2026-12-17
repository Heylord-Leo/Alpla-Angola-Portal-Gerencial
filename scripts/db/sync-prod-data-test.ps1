param(
    [Parameter(Mandatory = $true)]
    [string]$Environment,

    [Parameter(Mandatory = $true)]
    [string]$ProdDbName,

    [Parameter(Mandatory = $true)]
    [string]$TestDbName,

    [Parameter(Mandatory = $true)]
    [string]$ProdAppPath,

    [Parameter(Mandatory = $true)]
    [string]$TestAppPath,

    [string]$TestBackupRoot = "D:\Backups\AlplaPortal\Test"
)

$ErrorActionPreference = "Stop"

Write-Host "=============================================" -ForegroundColor Cyan
Write-Host "  Sync PROD Data to TEST - AOVIA1VMS011" -ForegroundColor Cyan
Write-Host "=============================================" -ForegroundColor Cyan

# ─────────────────────────────────────────────────────────────────────────────
# 1. Resolver Pastas Reais das APIs (PROD e TEST)
# ─────────────────────────────────────────────────────────────────────────────
$prodApiPath = Join-Path $ProdAppPath "api"
if (-not (Test-Path $prodApiPath)) {
    $prodApiPath = $ProdAppPath
}

$testApiPath = Join-Path $TestAppPath "api"
if (-not (Test-Path $testApiPath)) {
    $testApiPath = $TestAppPath
}

Write-Host "Pasta da API de PROD resolvida: $prodApiPath" -ForegroundColor Green
Write-Host "Pasta da API de TEST resolvida: $testApiPath" -ForegroundColor Green

# ─────────────────────────────────────────────────────────────────────────────
# 2. Resgatar as Connection Strings dos Arquivos de Configuração
# ─────────────────────────────────────────────────────────────────────────────
function Get-APIConnectionString {
    param(
        [string]$ApiPath,
        [string]$EnvName
    )

    # Arquivos de configuracao em ordem de prioridade
    $configFiles = @()
    if ($EnvName -eq "PROD") {
        $configFiles = @(
            "appsettings.Production.json",
            "appsettings.Prod.json",
            "appsettings.json"
        )
    } else {
        $configFiles = @(
            "appsettings.Test.json",
            "appsettings.Development.json",
            "appsettings.json"
        )
    }

    # Chaves de connection string em ordem de prioridade
    $keys = @(
        "DefaultConnection",
        "PortalConnection",
        "SqlConnection",
        "ApplicationDbContext"
    )

    $resolvedConnStr = $null
    $usedFile = $null
    $usedKey = $null

    foreach ($file in $configFiles) {
        $fullPath = Join-Path $ApiPath $file
        if (Test-Path $fullPath) {
            try {
                $json = Get-Content $fullPath -Raw | ConvertFrom-Json
                if ($null -ne $json.ConnectionStrings) {
                    foreach ($key in $keys) {
                        $val = $json.ConnectionStrings.$key
                        if (-not [string]::IsNullOrWhiteSpace($val)) {
                            $resolvedConnStr = $val
                            $usedFile = $file
                            $usedKey = $key
                            break
                        }
                    }
                }
            } catch {
                Write-Host ("[WARN] Erro ao processar arquivo {0}: {1}" -f $file, $_) -ForegroundColor Yellow
            }
        }
        if (-not [string]::IsNullOrWhiteSpace($resolvedConnStr)) {
            break
        }
    }

    if ([string]::IsNullOrWhiteSpace($resolvedConnStr)) {
        throw "ERRO: Connection string nao encontrada nos arquivos da API $EnvName em $ApiPath."
    }

    # Mascarar a connection string para exibir no log de forma segura
    $masked = $resolvedConnStr
    if ($masked -match 'Password=([^;]+)') {
        $masked = $masked -replace 'Password=[^;]+', 'Password=********'
    }
    if ($masked -match 'pwd=([^;]+)') {
        $masked = $masked -replace 'pwd=[^;]+', 'pwd=********'
    }

    Write-Host "ConnectionString resolvida para $EnvName a partir de '$usedFile' (Chave: '$usedKey')" -ForegroundColor Green
    Write-Host "Mascarada: $masked" -ForegroundColor Green

    return $resolvedConnStr
}

$prodConnStr = Get-APIConnectionString -ApiPath $prodApiPath -EnvName "PROD"
$testConnStr = Get-APIConnectionString -ApiPath $testApiPath -EnvName "TEST"

# ─────────────────────────────────────────────────────────────────────────────
# 2.5 Obter Connection String Administrativa (GitHub Secret)
# ─────────────────────────────────────────────────────────────────────────────
$adminConnStr = $env:TEST_SQL_ADMIN_CONNECTION_STRING

if ([string]::IsNullOrWhiteSpace($adminConnStr)) {
    throw "TEST_SQL_ADMIN_CONNECTION_STRING nao definida. Configure a secret no environment test antes de executar o workflow."
}

# Mascarar a connection string administrativa para o log
$adminMasked = $adminConnStr
if ($adminMasked -match 'Password=([^;]+)') {
    $adminMasked = $adminMasked -replace 'Password=[^;]+', 'Password=********'
}
if ($adminMasked -match 'pwd=([^;]+)') {
    $adminMasked = $adminMasked -replace 'pwd=[^;]+', 'pwd=********'
}

Write-Host "Connection string administrativa encontrada via GitHub Secret TEST_SQL_ADMIN_CONNECTION_STRING." -ForegroundColor Green
Write-Host "Mascarada: $adminMasked" -ForegroundColor Green

$adminMasterBuilder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($adminConnStr)
$adminServer = $adminMasterBuilder.DataSource
$adminMasterBuilder["Initial Catalog"] = "master"
$adminMasterConnStr = $adminMasterBuilder.ConnectionString

$adminTestBuilder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($adminConnStr)
$adminTestBuilder["Initial Catalog"] = "Portal-Gerencial-Test"
$adminTestConnStr = $adminTestBuilder.ConnectionString

# ─────────────────────────────────────────────────────────────────────────────
# 2.6 Validar Login e Permissões Administrativas
# ─────────────────────────────────────────────────────────────────────────────
$connAdminCheck = New-Object System.Data.SqlClient.SqlConnection($adminMasterConnStr)
try {
    $connAdminCheck.Open()
    $chkCmd = $connAdminCheck.CreateCommand()
    $chkCmd.CommandText = "SELECT SYSTEM_USER AS SysUser, IS_SRVROLEMEMBER('sysadmin') AS IsSysAdmin, IS_SRVROLEMEMBER('dbcreator') AS IsDbCreator"
    $reader = $chkCmd.ExecuteReader()
    $isSysAdmin = 0
    $isDbCreator = 0
    $sysUser = "unknown"
    if ($reader.Read()) {
        $sysUser = $reader["SysUser"]
        $isSysAdmin = [int]$reader["IsSysAdmin"]
        $isDbCreator = [int]$reader["IsDbCreator"]
    }
    $reader.Close()
    $connAdminCheck.Close()

    Write-Host ("Conectando ao banco master com usuario administrativo: {0}" -f $sysUser) -ForegroundColor Green
    Write-Host ("Permissoes: SysAdmin={0}, DbCreator={1}" -f $isSysAdmin, $isDbCreator) -ForegroundColor Green

    if ($isSysAdmin -eq 0 -and $isDbCreator -eq 0) {
        throw "VALIDACAO FALHOU: O usuario '$sysUser' nao possui a role 'sysadmin' nem 'dbcreator' no SQL Server. Restore abortado."
    }
} catch {
    throw "ERRO AO CONECTAR COM CREDENCIAIS ADMINISTRATIVAS: $_"
}

# ─────────────────────────────────────────────────────────────────────────────
# 3. Validações de Segurança de Nomes de Banco nas Connection Strings
# ─────────────────────────────────────────────────────────────────────────────
function Get-DatabaseNameFromConnectionString {
    param([string]$ConnectionString)
    if ($ConnectionString -match 'Database=([^;]+)') {
        return $Matches[1].Trim()
    }
    if ($ConnectionString -match 'Initial Catalog=([^;]+)') {
        return $Matches[1].Trim()
    }
    return $null
}

$prodDbNameVal = Get-DatabaseNameFromConnectionString -ConnectionString $prodConnStr
$testDbNameVal = Get-DatabaseNameFromConnectionString -ConnectionString $testConnStr

Write-Host "Banco de dados extraido da Connection String de PROD: [$prodDbNameVal]" -ForegroundColor Green
Write-Host "Banco de dados extraido da Connection String de TEST: [$testDbNameVal]" -ForegroundColor Green

if ($prodDbNameVal -ne "Portal-Gerencial") {
    throw "VALIDACAO FALHOU: O banco da connection string de PROD deve ser 'Portal-Gerencial'. Encontrado: '$prodDbNameVal'."
}
if ($testDbNameVal -ne "Portal-Gerencial-Test") {
    throw "VALIDACAO FALHOU: O banco da connection string de TEST deve ser 'Portal-Gerencial-Test'. Encontrado: '$testDbNameVal'."
}

# Validacoes de caminhos fisicos
if ($ProdAppPath -notmatch '\\Prod$') { throw "VALIDACAO FALHOU: ProdAppPath deve terminar com '\Prod'." }
if ($TestAppPath -notmatch '\\Test$') { throw "VALIDACAO FALHOU: TestAppPath deve terminar com '\Test'." }

# ─────────────────────────────────────────────────────────────────────────────
# 4. Resolução Determinística e Fail-Closed do Armazenamento de Anexos
#    (Suporte explícito aos 3 estados de transição PROD/TEST — SEM fallback Legacy)
# ─────────────────────────────────────────────────────────────────────────────
$MarkerFileName = ".storage-environment.json"

function Test-IsFullyQualifiedLocalPath {
    param([string]$PathValue)
    if ([string]::IsNullOrWhiteSpace($PathValue)) { return $false }
    if ($PathValue.StartsWith("\\") -or $PathValue.StartsWith("//")) { return $false }
    return ($PathValue -match '^[A-Za-z]:[\\/]')
}

function Test-IsSymlinkOrJunction {
    param([string]$TargetPath)
    if (-not (Test-Path -LiteralPath $TargetPath)) { return $false }
    $item = Get-Item -LiteralPath $TargetPath -Force
    if ($null -ne $item.PSObject.Properties['LinkTarget'] -and $null -ne $item.LinkTarget -and [string]$item.LinkTarget -ne '') { return $true }
    if ($null -ne $item.PSObject.Properties['LinkType']) {
        $lt = [string]$item.LinkType
        if ($lt -eq 'SymbolicLink' -or $lt -eq 'Junction') { return $true }
    }
    return $false
}

function Read-StorageEnvironmentMarker {
    param([string]$RootPath)
    $markerPath = Join-Path $RootPath $MarkerFileName
    if (-not (Test-Path -LiteralPath $markerPath)) {
        return [PSCustomObject]@{ Present = $false; Environment = $null; Error = $null }
    }
    if (Test-IsSymlinkOrJunction $markerPath) {
        return [PSCustomObject]@{ Present = $true; Environment = $null; Error = "Marker '$markerPath' cannot be a symlink." }
    }
    try {
        $json = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
        $raw = ([string]$json.environment).Trim().ToUpperInvariant()
        $norm = switch ($raw) { 'PRODUCTION' { 'PROD' } 'PROD' { 'PROD' } 'TEST' { 'TEST' } 'STAGING' { 'STAGING' } 'DEVELOPMENT' { 'DEV' } 'DEV' { 'DEV' } default { $raw } }
        return [PSCustomObject]@{ Present = $true; Environment = $norm; Error = $null }
    } catch {
        return [PSCustomObject]@{ Present = $true; Environment = $null; Error = "Failed to parse marker '$markerPath': $($_.Exception.Message)" }
    }
}

function Resolve-AttachmentPathStrict {
    param(
        [string]$ApiPath,
        [string]$ConfigFileName,
        [string]$ExpectedEnv
    )

    $configVal = $null
    $standaloneSubareas = @()
    $configsToRead = @()
    if (-not [string]::IsNullOrWhiteSpace($ConfigFileName)) { $configsToRead += (Join-Path $ApiPath $ConfigFileName) }
    $configsToRead += (Join-Path $ApiPath "appsettings.json")

    $subareaVals = @{
        Suppliers = $null; ITEquipment = $null; Contracts = $null; OperationsCardDesign = $null
    }

    foreach ($cfgPath in $configsToRead) {
        if (-not (Test-Path -LiteralPath $cfgPath)) { continue }
        $json = Get-Content -LiteralPath $cfgPath -Raw | ConvertFrom-Json
        if ($null -ne $json.AppConfig) {
            if ([string]::IsNullOrWhiteSpace($configVal) -and $null -ne $json.AppConfig.PSObject.Properties['AttachmentsStoragePath']) {
                $configVal = [string]$json.AppConfig.AttachmentsStoragePath
            }
            if ([string]::IsNullOrWhiteSpace($subareaVals.Suppliers) -and $null -ne $json.AppConfig.PSObject.Properties['SuppliersStoragePath']) {
                $subareaVals.Suppliers = [string]$json.AppConfig.SuppliersStoragePath
            }
            if ([string]::IsNullOrWhiteSpace($subareaVals.Contracts) -and $null -ne $json.AppConfig.PSObject.Properties['ContractsStoragePath']) {
                $subareaVals.Contracts = [string]$json.AppConfig.ContractsStoragePath
            }
            if ([string]::IsNullOrWhiteSpace($subareaVals.OperationsCardDesign) -and $null -ne $json.AppConfig.PSObject.Properties['OperationsCardDesignStoragePath']) {
                $subareaVals.OperationsCardDesign = [string]$json.AppConfig.OperationsCardDesignStoragePath
            }
        }
        if ($null -ne $json.ITEquipment -and [string]::IsNullOrWhiteSpace($subareaVals.ITEquipment) -and $null -ne $json.ITEquipment.PSObject.Properties['StoragePath']) {
            $subareaVals.ITEquipment = [string]$json.ITEquipment.StoragePath
        }
    }

    $isAbsolute = Test-IsFullyQualifiedLocalPath $configVal
    $resolved = if ($isAbsolute) { [System.IO.Path]::GetFullPath($configVal).TrimEnd('\', '/') } else { $null }

    # Detect any subarea configured as an independent absolute path outside Attachments root
    if ($resolved) {
        $rootPrefix = $resolved + '\'
        foreach ($k in $subareaVals.Keys) {
            $sv = $subareaVals[$k]
            if (Test-IsFullyQualifiedLocalPath $sv) {
                $svFull = [System.IO.Path]::GetFullPath($sv).TrimEnd('\', '/')
                if (-not $svFull.StartsWith($rootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $standaloneSubareas += "$k=$svFull"
                }
            }
        }
    }

    $marker = if ($resolved -and (Test-Path -LiteralPath $resolved)) { Read-StorageEnvironmentMarker $resolved } else { [PSCustomObject]@{ Present = $false; Environment = $null; Error = $null } }
    $isMigrated = $isAbsolute -and $marker.Present -and ($marker.Environment -eq $ExpectedEnv) -and ($null -eq $marker.Error)

    return [PSCustomObject]@{
        RawValue           = $configVal
        IsAbsolute         = $isAbsolute
        Resolved           = $resolved
        Marker             = $marker
        IsMigrated         = $isMigrated
        StandaloneSubareas = $standaloneSubareas
    }
}

$prodConfigFileName = "appsettings.Production.json"
if (-not (Test-Path (Join-Path $prodApiPath $prodConfigFileName))) { $prodConfigFileName = "appsettings.Prod.json" }
if (-not (Test-Path (Join-Path $prodApiPath $prodConfigFileName))) { $prodConfigFileName = "appsettings.json" }

$testConfigFileName = "appsettings.Test.json"
if (-not (Test-Path (Join-Path $testApiPath $testConfigFileName))) { $testConfigFileName = "appsettings.Development.json" }
if (-not (Test-Path (Join-Path $testApiPath $testConfigFileName))) { $testConfigFileName = "appsettings.json" }

$prodState = Resolve-AttachmentPathStrict -ApiPath $prodApiPath -ConfigFileName $prodConfigFileName -ExpectedEnv "PROD"
$testState = Resolve-AttachmentPathStrict -ApiPath $testApiPath -ConfigFileName $testConfigFileName -ExpectedEnv "TEST"

# Avaliação explícita dos 3 estados operacionais (fail-closed — ZERO fallback silencioso)
if (-not $prodState.IsMigrated -and -not $testState.IsMigrated) {
    throw "SYNC_BLOCKED_STATE_1 (PROD antigo + TEST antigo): Nenhum ambiente possui caminho absoluto explícito com marcador '$MarkerFileName' válido (PROD='$($prodState.RawValue)', TEST='$($testState.RawValue)'). Fallback Legacy foi removido por segurança. Conclua a migração física de TEST e PROD antes de executar o Sync PROD -> TEST."
}
if (-not $prodState.IsMigrated -and $testState.IsMigrated) {
    throw "SYNC_BLOCKED_STATE_2 (PROD antigo + TEST migrado): Estado intermediário bloqueado por segurança. TEST já utiliza armazenamento isolado ('$($testState.Resolved)'), mas PROD ainda não foi migrado para caminho absoluto com marcador PROD (PROD='$($prodState.RawValue)'). Pré-condição para reativar o Sync: concluir a migração física de PROD para D:\AlplaPortalData\Prod\attachments com .storage-environment.json='PROD'."
}
if ($prodState.IsMigrated -and -not $testState.IsMigrated) {
    throw "SYNC_BLOCKED_INVALID_STATE (PROD migrado + TEST não migrado): TEST não possui caminho absoluto explícito com marcador TEST válido (TEST='$($testState.RawValue)'). Configure e provisione TEST antes do Sync."
}

# Estado 3 confirmado: PROD migrado + TEST migrado
$prodAttachments = $prodState.Resolved
$testAttachments = $testState.Resolved

Write-Host "Estado operacional 3 confirmado (PROD migrado + TEST migrado)." -ForegroundColor Green
Write-Host "Caminho de anexos resolvido para PROD (somente leitura): $prodAttachments" -ForegroundColor Green
Write-Host "Caminho de anexos resolvido para TEST (destino):         $testAttachments" -ForegroundColor Green

# Bloquear se qualquer subárea estiver configurada fora da raiz principal (evita sync parcial silencioso)
if ($prodState.StandaloneSubareas.Count -gt 0 -or $testState.StandaloneSubareas.Count -gt 0) {
    throw "SYNC_BLOCKED_STANDALONE_SUBAREA: Subarea(s) fora da raiz principal detectada(s) (PROD=[$($prodState.StandaloneSubareas -join '; ')], TEST=[$($testState.StandaloneSubareas -join '; ')]). O Sync automatizado exige todas as subareas sob a raiz AttachmentsStoragePath."
}

# Bloqueios de isolamento, symlinks/junctions (raiz e subáreas) e diretórios proibidos
foreach ($checkRoot in @($prodAttachments, $testAttachments)) {
    if (Test-IsSymlinkOrJunction $checkRoot) {
        throw "VALIDACAO FALHOU: Diretorio de anexos nao pode ser symlink/junction: $checkRoot"
    }
    foreach ($sub in @('suppliers', 'it-equipment', 'contracts', 'operations', 'operations\card-design')) {
        $subPath = Join-Path $checkRoot $sub
        if ((Test-Path -LiteralPath $subPath) -and (Test-IsSymlinkOrJunction $subPath)) {
            throw "VALIDACAO FALHOU: Subarea nao pode ser symlink/junction: $subPath"
        }
    }
}
if ($prodAttachments -notmatch 'attachments$') {
    throw "VALIDACAO FALHOU: O caminho resolvido de anexos da PROD deve terminar com 'attachments'. Caminho: $prodAttachments"
}
if ($testAttachments -notmatch 'attachments$') {
    throw "VALIDACAO FALHOU: O caminho resolvido de anexos do TEST deve terminar com 'attachments'. Caminho: $testAttachments"
}
if ([string]::Equals($prodAttachments, $testAttachments, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "VALIDACAO FALHOU: PROD e TEST nao podem compartilhar o mesmo diretorio fisico ($prodAttachments). Sync bloqueado."
}
if (("/" + $testAttachments.Replace('\', '/').Trim('/') + "/") -match '/prod/') {
    throw "VALIDACAO FALHOU: Destino de TEST nao pode apontar para um caminho contendo '/Prod/': $testAttachments"
}
if (("/" + $prodAttachments.Replace('\', '/').Trim('/') + "/") -match '/test/') {
    throw "VALIDACAO FALHOU: Origem de PROD nao pode apontar para um caminho contendo '/Test/': $prodAttachments"
}
if ($testState.Marker.Environment -ne 'TEST' -or $prodState.Marker.Environment -ne 'PROD') {
    throw "VALIDACAO FALHOU: Marcadores de ambiente divergentes (PROD='$($prodState.Marker.Environment)', TEST='$($testState.Marker.Environment)')."
}

$forbiddenPaths = @(
    "C:\", "D:\", "C:\Apps", "C:\Apps\AlplaPortal", "C:\Apps\AlplaPortal\Test",
    "C:\Windows", "C:\Program Files", "C:\Apps\AlplaPortal\Prod"
)
foreach ($path in $forbiddenPaths) {
    if ($testAttachments -eq $path -or $testAttachments -eq (Join-Path $path "data")) {
        throw "VALIDACAO FALHOU: O caminho de destino dos anexos nao pode ser um diretorio do sistema ou raiz: $path."
    }
}

# ─────────────────────────────────────────────────────────────────────────────
# 5. Interrupção do IIS App Pool do TEST
# ─────────────────────────────────────────────────────────────────────────────
Import-Module WebAdministration
$candidatePools = @(
    "AlplaPortal-Test-Api-Pool",
    "PortalGerencialTestApiPool",
    "PortalGerencialTestAppPool",
    "AlplaPortalTestPool",
    "PortalGerencial-Test-Api-Pool"
)

$stoppedPools = @()

foreach ($pool in $candidatePools) {
    $poolPath = "IIS:\AppPools\$pool"
    if (Test-Path $poolPath) {
        Write-Host ("Parando o App Pool do TEST ({0})..." -f $pool) -ForegroundColor Yellow
        Stop-WebAppPool -Name $pool -ErrorAction SilentlyContinue
        $stoppedPools += $pool
    }
}

if ($stoppedPools.Count -gt 0) {
    Start-Sleep -Seconds 3
} else {
    Write-Host "[WARN] Nenhum App Pool do TEST (candidatos: AlplaPortal-Test-Api-Pool, PortalGerencialTestApiPool, etc.) foi encontrado. Continuando sem parar o IIS." -ForegroundColor Yellow
}

# ─────────────────────────────────────────────────────────────────────────────
# 6. Criar Backups dos Bancos de Dados
# ─────────────────────────────────────────────────────────────────────────────
$backupDirDb = "C:\Apps\AlplaPortal\Test\backups\db"
if (-not (Test-Path $backupDirDb)) { New-Item -ItemType Directory -Path $backupDirDb -Force | Out-Null }

$timestamp = Get-Date -Format "yyyyMMdd_HHmmss"

function Get-SqlBackupClause {
    param(
        [System.Data.SqlClient.SqlConnection]$Connection,
        [string]$BackupName
    )

    # 1. Detectar edicao do SQL Server
    $editionCmd = $Connection.CreateCommand()
    $editionCmd.CommandText = "SELECT CAST(SERVERPROPERTY('Edition') AS NVARCHAR(200)) AS Edition"
    $edition = $editionCmd.ExecuteScalar()

    Write-Host ("Detected SQL Server Edition: {0}" -f $edition) -ForegroundColor Green

    # 2. Se a edicao contiver "Express", desabilitar compressao
    if ($edition -like "*Express*") {
        Write-Host "SQL Server Express detected. Backup compression is DISABLED." -ForegroundColor Yellow
        return "WITH FORMAT, NAME = N'{0}'" -f $BackupName
    } else {
        Write-Host "Backup compression is ENABLED." -ForegroundColor Green
        return "WITH FORMAT, COMPRESSION, NAME = N'{0}'" -f $BackupName
    }
}

# Backup do TEST Atual (Pre-Restore)
$testBackupFile = Join-Path $backupDirDb "${TestDbName}_${timestamp}_pre-sync.bak"
Write-Host "Gerando backup de seguranca do TEST em: $testBackupFile..." -ForegroundColor Yellow
$connTest = New-Object System.Data.SqlClient.SqlConnection($testConnStr)
$connTest.Open()
$testBackupClause = Get-SqlBackupClause -Connection $connTest -BackupName "Pre-Sync Backup"
$bkCmdTest = $connTest.CreateCommand()
$bkCmdTest.CommandTimeout = 300
$bkCmdTest.CommandText = "BACKUP DATABASE [$TestDbName] TO DISK = N'$testBackupFile' $testBackupClause"
$bkCmdTest.ExecuteNonQuery() | Out-Null
$connTest.Close()

# Backup da PROD Atual (Origem)
$prodBackupFile = Join-Path $backupDirDb "${ProdDbName}_${timestamp}_source.bak"
Write-Host "Gerando backup da PROD (Origem) em: $prodBackupFile..." -ForegroundColor Yellow
Write-Host "[ALERTA DE SEGURANCA] O backup '$prodBackupFile' CONTEM DADOS DE PRODUCAO. Acesso restrito obrigatorio!" -ForegroundColor Yellow
$connProd = New-Object System.Data.SqlClient.SqlConnection($prodConnStr)
$connProd.Open()
$prodBackupClause = Get-SqlBackupClause -Connection $connProd -BackupName "Source Backup"
$bkCmdProd = $connProd.CreateCommand()
$bkCmdProd.CommandTimeout = 300
$bkCmdProd.CommandText = "BACKUP DATABASE [$ProdDbName] TO DISK = N'$prodBackupFile' $prodBackupClause"
$bkCmdProd.ExecuteNonQuery() | Out-Null
$connProd.Close()

# ─────────────────────────────────────────────────────────────────────────────
# 7. Restaurar Backup da PROD sobre o TEST (Conectando ao banco MASTER)
# ─────────────────────────────────────────────────────────────────────────────
Write-Host ("Criando conexao administrativa ao banco master no servidor: {0}" -f $adminServer) -ForegroundColor Green
Write-Host "Database: master" -ForegroundColor Green

$connRestore = New-Object System.Data.SqlClient.SqlConnection($adminMasterConnStr)
$connRestore.Open()

# Script SQL Dinamico de Restore
$restoreSql = @"
DECLARE @BackupFile NVARCHAR(500) = N'$prodBackupFile';
DECLARE @LogicalData NVARCHAR(128), @LogicalLog NVARCHAR(128);
DECLARE @PhysicalData NVARCHAR(500), @PhysicalLog NVARCHAR(500);

-- Resgatar caminhos fisicos reais do banco TEST
SELECT @PhysicalData = physical_name FROM sys.master_files WHERE database_id = DB_ID('Portal-Gerencial-Test') AND type = 0;
SELECT @PhysicalLog = physical_name FROM sys.master_files WHERE database_id = DB_ID('Portal-Gerencial-Test') AND type = 1;

CREATE TABLE #FileList (
    LogicalName NVARCHAR(128), PhysicalName NVARCHAR(500), Type CHAR(1), FileGroupName NVARCHAR(128), Size NUMERIC(20,0),
    MaxSize NUMERIC(20,0), FileId BIGINT, CreateLSN NUMERIC(25,0), DropLSN NUMERIC(25,0), UniqueId UNIQUEIDENTIFIER,
    ReadOnlyLSN NUMERIC(25,0), ReadWriteLSN NUMERIC(25,0), BackupSizeInBytes BIGINT, SourceBlockSize INT, FileGroupId INT,
    LogGroupGUID UNIQUEIDENTIFIER, DifferentialBaseLSN NUMERIC(25,0), DifferentialBaseGUID UNIQUEIDENTIFIER, IsReadOnly BIT,
    IsPresent BIT, TDEThumbprint VARBINARY(32), SnapshotUrl NVARCHAR(360)
);

INSERT INTO #FileList EXEC('RESTORE FILELISTONLY FROM DISK = ''' + @BackupFile + '''');

SELECT @LogicalData = LogicalName FROM #FileList WHERE Type = 'D';
SELECT @LogicalLog = LogicalName FROM #FileList WHERE Type = 'L';

-- Desconectar usuarios do TEST (Comando executado a partir do master)
ALTER DATABASE [Portal-Gerencial-Test] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;

-- Restore com substituicao e mapeamento correto de caminhos fisicos
DECLARE @RestoreCommand NVARCHAR(MAX);
SET @RestoreCommand = N'RESTORE DATABASE [Portal-Gerencial-Test] FROM DISK = ''' + @BackupFile + ''' WITH REPLACE, ' +
                      N'MOVE ''' + @LogicalData + ''' TO ''' + @PhysicalData + ''', ' +
                      N'MOVE ''' + @LogicalLog + ''' TO ''' + @PhysicalLog + ''';';
EXEC sp_executesql @RestoreCommand;

ALTER DATABASE [Portal-Gerencial-Test] SET MULTI_USER;
DROP TABLE #FileList;
"@

Write-Host "Executando restore a partir do master..." -ForegroundColor Yellow
$rstCmd = $connRestore.CreateCommand()
$rstCmd.CommandTimeout = 600
$rstCmd.CommandText = $restoreSql
$rstCmd.ExecuteNonQuery() | Out-Null
$connRestore.Close()
Write-Host "OK - Banco de dados restaurado com sucesso." -ForegroundColor Green
# ─────────────────────────────────────────────────────────────────────────────
# 7.5 Remapear Usuário usr_portalgerencial_test no Banco de Dados TEST
# ─────────────────────────────────────────────────────────────────────────────
Write-Host "Mapeando o usuario usr_portalgerencial_test com o login correspondente..." -ForegroundColor Yellow
$connUserRemap = New-Object System.Data.SqlClient.SqlConnection($adminTestConnStr)
$connUserRemap.Open()

$remapSql = @"
IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = 'usr_portalgerencial_test')
BEGIN
    ALTER USER [usr_portalgerencial_test] WITH LOGIN = [usr_portalgerencial_test];
END
ELSE
BEGIN
    CREATE USER [usr_portalgerencial_test] FOR LOGIN [usr_portalgerencial_test];
END
ALTER ROLE db_owner ADD MEMBER [usr_portalgerencial_test];
"@

$remapCmd = $connUserRemap.CreateCommand()
$remapCmd.CommandText = $remapSql
$remapCmd.ExecuteNonQuery() | Out-Null
$connUserRemap.Close()
Write-Host "OK - Usuario de aplicacao remapeado e permissao db_owner concedida." -ForegroundColor Green

# ─────────────────────────────────────────────────────────────────────────────
# 8. Neutralização e Ajustes Pós-Restore no TEST (Comandos Condicionais com Conexão Admin)
# ─────────────────────────────────────────────────────────────────────────────
Write-Host "Executando comandos de neutralizacao pos-restore no TEST..." -ForegroundColor Yellow
$connAdjust = New-Object System.Data.SqlClient.SqlConnection($adminTestConnStr)
$connAdjust.Open()

$adjustSql = @"
-- 1. Cancelar e-mails pendentes/enviados da PROD na tabela de Outbox (Se existir)
IF OBJECT_ID('EmailOutbox', 'U') IS NOT NULL
BEGIN
    UPDATE EmailOutbox 
    SET Status = 'DEAD_LETTER', 
        LastError = 'Cancelled during PROD->TEST DB sync script' 
    WHERE Status IN ('PENDING', 'PROCESSING', 'FAILED');
    PRINT 'Tabela EmailOutbox neutralizada.';
END
ELSE
BEGIN
    PRINT 'Tabela EmailOutbox nao encontrada.';
END

-- 2. Forcar redirecionamento de e-mails para caixa segura no TEST (Se existir)
IF OBJECT_ID('SmtpSettings', 'U') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM SmtpSettings)
    BEGIN
        UPDATE SmtpSettings 
        SET AllowRealRecipientsInNonProduction = 0, 
            RedirectAllToTestRecipient = 1, 
            TestRecipientEmail = 'test-alerts@alpla.com',
            EnableSubjectPrefix = 1,
            SubjectPrefixText = '[TEST - IGNORE]',
            EnableBodyWarningBanner = 1,
            WarningBannerText = 'AMBIENTE DE TESTE - FAVOR IGNORAR ESTE E-MAIL',
            UpdatedAtUtc = GETUTCDATE();
        PRINT 'Configuracoes de SmtpSettings ajustadas para ambiente TEST.';
    END
END
ELSE
BEGIN
    PRINT 'Tabela SmtpSettings nao encontrada.';
END

-- 3. Desativar integracoes com sistemas externos no TEST (Evitar chamadas a PROD)
IF OBJECT_ID('IntegrationProviders', 'U') IS NOT NULL
BEGIN
    UPDATE IntegrationProviders SET IsEnabled = 0;
    PRINT 'Integracoes externas inativadas em IntegrationProviders.';
END
ELSE
BEGIN
    PRINT 'Tabela IntegrationProviders nao encontrada.';
END
"@

$adjCmd = $connAdjust.CreateCommand()
$adjCmd.CommandText = $adjustSql
$adjCmd.ExecuteNonQuery() | Out-Null
$connAdjust.Close()
Write-Host "OK - Ajustes de seguranca aplicados." -ForegroundColor Green

# ─────────────────────────────────────────────────────────────────────────────
# 8.5 Validar Conectividade da Connection String de TEST normal da aplicação
# ─────────────────────────────────────────────────────────────────────────────
Write-Host "Validando conectividade da connection string normal do TEST..." -ForegroundColor Yellow
try {
    $connTestVerify = New-Object System.Data.SqlClient.SqlConnection($testConnStr)
    $connTestVerify.Open()
    $verifyCmd = $connTestVerify.CreateCommand()
    $verifyCmd.CommandText = "SELECT SYSTEM_USER AS SysUser, DB_NAME() AS DbName"
    $readerVerify = $verifyCmd.ExecuteReader()
    if ($readerVerify.Read()) {
        Write-Host ("Sucesso - Conectado como: {0} no banco: {1}" -f $readerVerify["SysUser"], $readerVerify["DbName"]) -ForegroundColor Green
    }
    $readerVerify.Close()
    $connTestVerify.Close()
} catch {
    throw "ERRO DE CONECTIVIDADE POS-RESTORE: A connection string normal do TEST falhou ao conectar: $_"
}

# ─────────────────────────────────────────────────────────────────────────────
# 9. Sincronização de Anexos Físicos via Staging + Validação + Swap Atômico
#    - NÃO executa robocopy /MIR diretamente sobre o diretório ativo de TEST.
#    - Valida backup completo de TEST (backup-complete.marker) antes de qualquer troca.
#    - NUNCA copia .storage-environment.json de PROD para TEST.
#    - Em caso de falha durante staging/validação, TEST permanece intacto e o App Pool
#      NÃO é reiniciado em estado inconsistente.
# ─────────────────────────────────────────────────────────────────────────────
if ($prodAttachments -ne $testAttachments -and (Test-Path -LiteralPath $prodAttachments)) {
    $backupDirAttachments = Join-Path $TestBackupRoot "attachments"
    
    # 9.1 Backup independente dos anexos atuais do TEST em drive de dados (D:\Backups\AlplaPortal\Test\attachments)
    if (Test-Path -LiteralPath $testAttachments) {
        $attBackupFolder = Join-Path $backupDirAttachments "attachments_${timestamp}"
        New-Item -ItemType Directory -Path $attBackupFolder -Force | Out-Null
        
        Write-Host "Criando backup independente dos anexos do TEST em: $attBackupFolder..." -ForegroundColor Yellow
        $backupParams = @($testAttachments, $attBackupFolder, "/E", "/NFL", "/NDL", "/NJH", "/NJS")
        & robocopy.exe @backupParams
        if ($LASTEXITCODE -ge 8) {
            throw "Robocopy falhou com exit code $LASTEXITCODE ao gerar backup de anexos do TEST. Sync abortado."
        }
        Set-Content -LiteralPath (Join-Path $attBackupFolder "backup-complete.marker") -Value ("completed {0:o}" -f [DateTime]::UtcNow) -Encoding UTF8
        if (-not (Test-Path -LiteralPath (Join-Path $attBackupFolder "backup-complete.marker"))) {
            throw "VALIDACAO DE BACKUP FALHOU: backup-complete.marker nao confirmado em $attBackupFolder."
        }
    }

    # 9.2 Preparar staging isolado (PROD -> staging, sem /MIR sobre o diretório ativo de TEST)
    $testParent = Split-Path -Parent $testAttachments
    $testLeaf = Split-Path -Leaf $testAttachments
    $stagingDir = Join-Path $testParent "${testLeaf}_staging_${timestamp}"
    $previousDir = Join-Path $testParent "${testLeaf}_previous_${timestamp}"

    New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
    Write-Host "Copiando anexos de PROD para staging isolado ($stagingDir) excluindo '$MarkerFileName'..." -ForegroundColor Yellow
    $stageParams = @($prodAttachments, $stagingDir, "/E", "/XF", $MarkerFileName, "/COPY:DAT", "/R:2", "/W:2", "/NFL", "/NDL", "/NJH", "/NJS")
    & robocopy.exe @stageParams
    if ($LASTEXITCODE -ge 8) {
        throw "STAGING_COPY_FAILED: Robocopy falhou com exit code $LASTEXITCODE. Diretorio ativo de TEST permanece intacto; App Pool mantido parado para revisao."
    }

    # 9.3 Gravar e validar marcador exclusivo de TEST dentro do staging
    $stagingMarkerPath = Join-Path $stagingDir $MarkerFileName
    $testMarkerJson = (@{ environment = "TEST"; syncedFromProdAtUtc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json -Compress)
    [System.IO.File]::WriteAllText($stagingMarkerPath, $testMarkerJson, (New-Object System.Text.UTF8Encoding($false)))

    $stagingMarkerCheck = Read-StorageEnvironmentMarker $stagingDir
    if (-not $stagingMarkerCheck.Present -or $stagingMarkerCheck.Environment -ne 'TEST') {
        throw "STAGING_VALIDATION_FAILED: Marcador TEST invalido no staging ($stagingDir)."
    }

    # 9.4 Cutover atômico por renomeação (TEST ativo -> previous; staging -> TEST ativo)
    Write-Host "Realizando cutover atomico de staging para $testAttachments..." -ForegroundColor Yellow
    $swappedOld = $false
    try {
        if (Test-Path -LiteralPath $testAttachments) {
            [System.IO.Directory]::Move($testAttachments, $previousDir)
            $swappedOld = $true
        }
        [System.IO.Directory]::Move($stagingDir, $testAttachments)
    } catch {
        # Reverter renomeação caso o segundo Move falhe
        if ($swappedOld -and (Test-Path -LiteralPath $previousDir) -and -not (Test-Path -LiteralPath $testAttachments)) {
            [System.IO.Directory]::Move($previousDir, $testAttachments)
        }
        throw "SWAP_FAILED: Falha no cutover atomico de anexos de TEST: $($_.Exception.Message). Estado anterior preservado."
    }

    # 9.5 Pós-validação obrigatória do marcador TEST no diretório ativo
    $postTestMarker = Read-StorageEnvironmentMarker $testAttachments
    if (-not $postTestMarker.Present -or $postTestMarker.Environment -ne 'TEST') {
        throw "CRITICAL_MARKER_INTEGRITY_FAILURE: Apos o cutover, o marcador '$MarkerFileName' em TEST nao declara 'TEST' (encontrado: '$($postTestMarker.Environment)')."
    }
    Write-Host "OK - Anexos sincronizados via staging + cutover atomico e marcador TEST preservado. Anterior retido em: $previousDir" -ForegroundColor Green
}

# ─────────────────────────────────────────────────────────────────────────────
# 10. Reiniciar o IIS App Pool do TEST
# ─────────────────────────────────────────────────────────────────────────────
foreach ($pool in $stoppedPools) {
    $poolPath = "IIS:\AppPools\$pool"
    if (Test-Path $poolPath) {
        Write-Host ("Reiniciando o App Pool do TEST ({0})..." -f $pool) -ForegroundColor Yellow
        Start-WebAppPool -Name $pool -ErrorAction SilentlyContinue
    }
}
Write-Host "Processo concluido com sucesso!" -ForegroundColor Green
