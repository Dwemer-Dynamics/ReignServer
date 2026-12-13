#Requires -Version 5.1
# Explicit connection, or an update of an existing opted-in dedicated installation.
# A staged token is valid beside the current token. Never discard after an uncertain write.
[CmdletBinding()]
param(
    [ValidateSet('DwemerAI4Skyrim3')][string]$GlobalKeysDistro = 'DwemerAI4Skyrim3',
    [ValidateSet('ReignServer')][string]$Distro = 'ReignServer',
    [string]$InstallationFile = (Join-Path $env:USERPROFILE '.reign\installation.json'),
    [switch]$RefreshExisting,
    [switch]$LibraryOnly
)
$ErrorActionPreference = 'Stop'

function Get-ReignGrantList($Names) {
    if ($Names -isnot [array] -or $Names.Count -lt 1 -or $Names.Count -gt 32) { throw 'Invalid provider list.' }
    foreach ($name in $Names) {
        if ($name -isnot [string] -or $name -cnotmatch '\A[a-z0-9_]{1,32}\z') { throw 'Invalid provider ID.' }
    }
    if (@($Names | Sort-Object -Unique).Count -ne $Names.Count) { throw 'Duplicate provider ID.' }
    return ($Names -join ',')
}

function Read-ReignProductGrants([string]$Path) {
    try {
        $file = Get-Item -LiteralPath $Path -Force
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -gt 16384) { throw }
        $raw = [IO.File]::ReadAllText($Path)
        if (!$raw.TrimStart().StartsWith('{')) { throw }
        $manifest = $raw | ConvertFrom-Json
        if ($manifest.global_keys -isnot [pscustomobject]) { throw }
        if (($manifest.schema_version -isnot [int] -and $manifest.schema_version -isnot [long]) -or $manifest.schema_version -ne 1) { throw }
        return Get-ReignGrantList $manifest.global_keys.providers
    } catch { throw 'Invalid Reign distro-product.json. Repair the Reign installation before connecting Global API Keys.' }
}

function Test-ReignKeyDistro([string]$Name) {
    $root = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss'
    $matchesFound = @(Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue |
        Where-Object { (Get-ItemProperty -LiteralPath $_.PSPath).DistributionName -ceq $Name })
    return $matchesFound.Count -eq 1
}

function Invoke-ReignKeyCommand([string]$Name, [string[]]$Command, [string]$Stdin) {
    $PSNativeCommandUseErrorActionPreference = $false
    $wsl = Join-Path $env:SystemRoot 'System32\wsl.exe'
    $output = if ($Stdin) {
        $Stdin | & $wsl -d $Name -u root --exec @Command 2>$null
    } else {
        & $wsl -d $Name -u root --exec @Command 2>$null
    }
    return @{Code=$LASTEXITCODE; Text=($output -join [Environment]::NewLine).Trim()}
}

function Test-ReignStoreCatalog([string]$Store, [string]$Providers) {
    # Same public, root-owned catalog as DwemerDistro's ddistro_server. No key-store data.
    $check = @'
import os, re, stat, sys
path = "/opt/dwemerdistro-keys/Core/ApiKeyManager/ApiKeyManager.php"
info = os.stat(path)
if not stat.S_ISREG(info.st_mode) or info.st_uid != 0 or info.st_mode & 0o022:
    sys.exit(1)
with open(path, encoding="utf-8") as handle:
    block = re.search(r"const PROVIDERS = \[(.*?)\n\s*\];", handle.read(1048576), re.S)
known = set(re.findall(r"^\s*'([a-z0-9_]{1,32})' =>", block.group(1), re.M)) if block else set()
sys.exit(0 if set(sys.argv[1].split(",")) <= known else 1)
'@
    return (Invoke-ReignKeyCommand $Store @('/usr/bin/python3','-I','-', $Providers) $check).Code -eq 0
}

function Set-ReignStoreSelection([string]$Path, [string]$Original, $Record, [string]$Store) {
    if ($Record.globalKeysDistro -ceq $Store) { return }
    $Record | Add-Member -NotePropertyName globalKeysDistro -NotePropertyValue $Store -Force
    $temp = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($temp, ($Record | ConvertTo-Json -Depth 64), [Text.UTF8Encoding]::new($false))
        if ([IO.File]::ReadAllText($Path) -cne $Original) { throw 'Installation changed.' }
        [IO.File]::Replace($temp, $Path, [NullString]::Value)
    } finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force } }
}

function Invoke-ReignGlobalKeyConnection([string]$Store, [string]$Server, [string]$RecordPath, [string]$ProductPath, [bool]$Refresh) {
    $helper = '/usr/local/bin/ddistro_keys_api'
    $control = '/usr/local/bin/reignctl'
    $record = $null
    if ($Store -cne 'DwemerAI4Skyrim3' -or $Server -cne 'ReignServer') { throw 'Unsupported Global API Keys installation.' }
    if (Test-Path -LiteralPath $RecordPath -PathType Leaf) {
        try {
            $original = [IO.File]::ReadAllText($RecordPath)
            if (!$original.TrimStart().StartsWith('{')) { throw }
            $record = $original | ConvertFrom-Json
        } catch { throw 'Unreadable Reign installation record. No enrollment changes made.' }
        if ($record.schema -isnot [string] -or $record.schema -cne 'reign-installation-v1' -or
            $record.serverMode -isnot [string] -or $record.serverMode -cne 'dwemerdistro-wsl' -or
            $record.wslDistro -isnot [string] -or $record.wslDistro -cne $Server -or
            ($record.globalKeysDistro -and ($record.globalKeysDistro -isnot [string] -or $record.globalKeysDistro -cne $Store))) {
            throw 'Reign installation or key store differs. Existing selection preserved.'
        }
    }
    if ($Refresh -and (!$record -or $record.globalKeysDistro -isnot [string] -or $record.globalKeysDistro -cne $Store)) { return 'not-selected' }
    $providers = Read-ReignProductGrants $ProductPath
    foreach ($name in @($Store, $Server)) {
        if (!(Test-ReignKeyDistro $name)) { throw 'Selected WSL distro unavailable. Enrollment preserved.' }
    }
    if ($Refresh) {
        $status = Invoke-ReignKeyCommand $Server @($control,'global-keys-status',$providers)
        if ($status.Code -ne 0) { throw 'Cannot verify the existing Global API Keys connection. Start or update DwemerDistro and retry.' }
        if ($status.Text -cin @('current','absent')) { return $status.Text }
        if ($status.Text -cne 'stale') { throw 'Unrecognized or restricted Global API Keys grant. Review the connection manually.' }
    }
    $owner = Invoke-ReignKeyCommand $Store @('/usr/bin/stat','-c','%u %a',$helper)
    if ($owner.Code -ne 0 -or $owner.Text -cnotmatch '^0 7[0145][0145]$' -or !(Test-ReignStoreCatalog $Store $providers)) {
        throw 'Global API Keys helper or provider catalog incompatible. Update DwemerDistro first.'
    }
    if ((Invoke-ReignKeyCommand $Store @($helper,'ensure')).Code -ne 0) { throw 'Global API Keys socket unavailable. Enrollment preserved.' }
    if ($record -and [IO.File]::ReadAllText($RecordPath) -cne $original) { throw 'Reign installation changed. Connection canceled.' }

    $stage = $null
    $mayHaveStored = $false
    try {
        $registration = Invoke-ReignKeyCommand $Store @($helper,'register','reign','--providers',$providers)
        if ($registration.Code -ne 0) { throw }
        $parsed = $registration.Text | ConvertFrom-Json
        if ($parsed.stage -isnot [string] -or $parsed.stage -cnotmatch '\A[0-9a-f]{16}\z') { throw }
        $stage = $parsed.stage
        if ($parsed.client -cne 'reign' -or $parsed.socket -cne '/mnt/wsl/dwemerdistro-keys/keys.sock' -or
            $parsed.token -isnot [string] -or $parsed.token -cnotmatch '\A[A-Za-z0-9_-]{20,128}\z' -or
            (Compare-Object ($providers.Split(',')) ((Get-ReignGrantList $parsed.providers).Split(',')) -CaseSensitive)) { throw }
        $enrollment = [ordered]@{client=$parsed.client;token=$parsed.token;socket=$parsed.socket;providers=$providers}
        if ($Refresh) { $enrollment.refreshExisting = $true }
        $body = $enrollment | ConvertTo-Json -Compress
        $mayHaveStored = $true
        $result = Invoke-ReignKeyCommand $Server @($control,'global-keys-enroll') $body
        if ($result.Code -eq 3 -and $result.Text -ceq 'reign-keys-not-written') { $mayHaveStored = $false; throw }
        $legacyAck = !$Refresh -and $result.Text -ceq 'Global API Keys enrollment saved.'
        if ($result.Code -ne 0 -or ($result.Text -cne 'stored' -and !$legacyAck)) { throw }
    } catch {
        if ($mayHaveStored) { throw "Global API Keys write is uncertain. Preserve stage $stage and verify the stored enrollment before committing or discarding." }
        if ($stage -and (Invoke-ReignKeyCommand $Store @($helper,'discard','reign','--stage',$stage)).Code -ne 0) {
            throw "Reign kept the existing connection. The unused stage $stage still needs cleanup."
        }
        throw 'Reign could not stage or verify its Global API Keys connection. Previous enrollment preserved. Check for a pending registration.'
    } finally { $registration = $parsed = $enrollment = $body = $null }

    if ((Invoke-ReignKeyCommand $Store @($helper,'commit','reign','--stage',$stage)).Code -ne 0) {
        throw "Global API Keys commit unconfirmed. Keep the working stage and confirm with ddistro_keys_api commit reign --stage $stage."
    }
    if (!$Refresh -and $record) {
        try { Set-ReignStoreSelection $RecordPath $original $record $Store }
        catch { throw 'Global API Keys connected but launcher selection was not saved. Check installation.json permissions and reconnect.' }
    }
    return 'connected'
}

if ($LibraryOnly) { return }
try {
    $product = Join-Path (Split-Path -Parent $PSScriptRoot) 'distro-product.json'
    $outcome = Invoke-ReignGlobalKeyConnection $GlobalKeysDistro $Distro $InstallationFile $product $RefreshExisting.IsPresent
    if ($outcome -eq 'connected') { Write-Output "Reign is connected to Global API Keys in $GlobalKeysDistro." }
    if ($outcome -eq 'absent') { Write-Warning 'Reign has no local Global API Keys enrollment. Run Connect-GlobalKeys.ps1 explicitly to connect.' }
} catch {
    if (!$RefreshExisting) { throw }
    Write-Warning "Reign Global API Keys refresh deferred. $($_.Exception.Message)"
}
