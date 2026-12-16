[CmdletBinding()]
param([switch]$OpenControlCenter, [switch]$LibraryOnly)
$ErrorActionPreference = 'Stop'

function Ensure-ReignServer {
    param([scriptblock]$Health, [scriptblock]$Recover, [scriptblock]$StartServer, [scriptblock]$OpenBrowser)
    $healthResult = & $Health
    if (-not $healthResult) {
        & $Recover | Out-Null
        & $StartServer | Out-Null
        $healthResult = & $Health
        if (-not $healthResult) { throw 'The restarted ReignServer did not become healthy.' }
    }
    & $OpenBrowser | Out-Null
    return $healthResult
}

function Test-ReignManagedHealth {
    param($Health, $Control, [string]$Version)
    # A healthy HTTP process can still be outside the managed service. Reusing
    # that process leaves Control Center unable to turn it off again.
    return ($Health -and $Health.ok -and $Health.service -eq 'BannerlordReignServer' -and
        $Health.protocolVersion -eq 1 -and $Health.serverVersion -eq $Version -and
        $Health.databaseName -eq 'reign' -and $Health.databaseSchemaUpToDate -eq $true -and
        $Control -and $Control.ok -and $Control.state -eq 'on')
}

function Resolve-ReignRecoveryPath {
    param([string]$Recovery)
    # --exec bypasses Linux shell parsing; slash form also preserves Windows paths.
    $windowsPath = $Recovery.Replace('\', '/')
    $linuxPath = (& wsl.exe -d ReignServer --exec /usr/bin/wslpath -u $windowsPath | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or -not $linuxPath.StartsWith('/mnt/')) {
        throw 'The Reign recovery helper could not be resolved in WSL.'
    }
    return $linuxPath
}

function Reset-ReignFailureIfNeeded {
    param(
        [scriptblock]$IsFailed = {
            & wsl.exe -d ReignServer -u root -- systemctl is-failed --quiet reignserver.service
            return $LASTEXITCODE -eq 0
        },
        [scriptblock]$Reset = {
            & wsl.exe -d ReignServer -u root -- systemctl reset-failed reignserver.service
            if ($LASTEXITCODE -ne 0) { throw 'The Reign service failure state could not be reset.' }
        }
    )
    # An inactive unit may have been unloaded by systemd; it has nothing to reset.
    if (& $IsFailed) { & $Reset | Out-Null }
}

function Initialize-ReignWindowInterop {
    if ('ReignLauncherWindow' -as [type]) { return }
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    Add-Type -ReferencedAssemblies 'System.dll', ([Windows.Automation.AutomationElement].Assembly.Location), ([Windows.Automation.ControlType].Assembly.Location) -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
public static class ReignLauncherWindow {
    delegate bool WindowVisitor(IntPtr hwnd, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowVisitor visitor, IntPtr state);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    public static bool IsReignTab(string name) {
        return name == "REIGN" || (name != null && name.StartsWith("REIGN - Memory usage -", StringComparison.Ordinal));
    }
    static bool LocalAddress(AutomationElement window) {
        // Inspect browser chrome only; never read website inputs or credentials.
        var toolbar = window.FindFirst(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolBar),
                             new PropertyCondition(AutomationElement.AutomationIdProperty, "view_1000")));
        if (toolbar == null) return false;
        var address = toolbar.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "view_1012"));
        object pattern;
        if (address == null || !address.TryGetCurrentPattern(ValuePattern.Pattern, out pattern)) return false;
        string value = ((ValuePattern)pattern).Current.Value;
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) value = "http://" + value;
        Uri uri;
        return Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme == "http" &&
            (uri.Host == "127.0.0.1" || uri.Host == "localhost") && uri.Port == 8089 && uri.AbsolutePath == "/";
    }
    public static IntPtr FindExisting() {
        var windows = new List<IntPtr>();
        EnumWindows(delegate(IntPtr hwnd, IntPtr state) {
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            try {
                // Chrome is the selected local default browser. Do not revive Edge.
                if (IsWindowVisible(hwnd) && Process.GetProcessById((int)pid).ProcessName == "chrome") windows.Add(hwnd);
            } catch (ArgumentException) { }
            return true;
        }, IntPtr.Zero);
        foreach (IntPtr hwnd in windows) {
            try {
                var window = AutomationElement.FromHandle(hwnd);
                if (LocalAddress(window)) return hwnd;
                var strip = window.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "view_21"));
                if (strip == null) continue;
                var tabs = strip.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
                foreach (AutomationElement tab in tabs) {
                    if (!IsReignTab(tab.Current.Name)) continue;
                    object pattern;
                    if (!tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern)) continue;
                    ((SelectionItemPattern)pattern).Select();
                    // Chrome may publish its address-bar update after selection returns.
                    for (int attempt = 0; attempt < 5; attempt++) {
                        if (LocalAddress(window)) return hwnd;
                        System.Threading.Thread.Sleep(100);
                    }
                }
            } catch (ElementNotAvailableException) { }
              catch (InvalidOperationException) { }
        }
        return IntPtr.Zero;
    }
    public static void Activate(IntPtr hwnd) {
        if (IsIconic(hwnd)) ShowWindowAsync(hwnd, 9);
        SetForegroundWindow(hwnd);
    }
}
'@
}

function Show-ReignControlCenter {
    param(
        [scriptblock]$FindExisting = { Initialize-ReignWindowInterop; [ReignLauncherWindow]::FindExisting() },
        [scriptblock]$Activate = { param($window) [ReignLauncherWindow]::Activate($window) },
        [scriptblock]$OpenNew = { Start-Process 'http://127.0.0.1:8089/' }
    )
    $existingWindow = & $FindExisting
    if ($existingWindow -and $existingWindow -ne [IntPtr]::Zero) {
        & $Activate $existingWindow | Out-Null
    } else {
        & $OpenNew | Out-Null
    }
}

# Local Reign setup uses the shared key broker. Its "hold" command starts
# the socket alone. Only the installed, automatic Dwemer cluster may start here.
function Invoke-ReignKeyDatabaseCommand {
    param([ValidateSet('List','Policy','Ready','Start')][string]$Operation)
    $wsl = Join-Path $env:SystemRoot 'System32\wsl.exe'
    $command = switch ($Operation) {
        'List'   { '/usr/bin/pg_lsclusters','--no-header' }
        'Policy' { '/usr/bin/cat','/etc/postgresql/17/dwemer/start.conf' }
        'Ready'  { '/usr/bin/pg_isready','-q','-h','/var/run/postgresql','-p','5432','-U','postgres','-d','postgres','-t','2' }
        'Start'  { '/usr/bin/pg_ctlcluster','17','dwemer','start' }
    }
    $PSNativeCommandUseErrorActionPreference = $false
    $lines = @(& $wsl -d DwemerAI4Skyrim3 -u root --exec @command 2>$null)
    return @{ Code=$LASTEXITCODE; Lines=$lines }
}

function Test-ReignKeyDatabase {
    $listing = Invoke-ReignKeyDatabaseCommand List
    if ($listing.Code -ne 0) { return $false }
    $rows = @($listing.Lines | Where-Object {
        $_ -cmatch '^\s*17\s+dwemer\s+5432\s+(down|online)\s+postgres\s+/var/lib/postgresql/17/dwemer\s+'
    })
    if ($rows.Count -ne 1) { return $false }
    if ($rows[0] -cmatch '\sdown\s') {
        if (@($listing.Lines | Where-Object { $_ -cmatch '^\s*\S+\s+\S+\s+5432\s+online' }).Count) { return $false }
        $policy = Invoke-ReignKeyDatabaseCommand Policy
        $setting = @($policy.Lines | ForEach-Object { ($_ -split '#',2)[0].Trim() } | Where-Object { $_ })
        if ($policy.Code -ne 0 -or $setting.Count -ne 1 -or $setting[0] -cne 'auto') { return $false }
        # Exit 2 means no response. A responding or starting peer must be left alone.
        $probe = Invoke-ReignKeyDatabaseCommand Ready
        if ($probe.Code -eq 2) {
            $start = Invoke-ReignKeyDatabaseCommand Start
            if ($start.Code -notin @(0,2)) { return $false }
        } elseif ($probe.Code -notin @(0,1)) { return $false }
        $listing = Invoke-ReignKeyDatabaseCommand List
        if ($listing.Code -ne 0 -or @($listing.Lines | Where-Object {
            $_ -cmatch '^\s*17\s+dwemer\s+5432\s+online\s+postgres\s+/var/lib/postgresql/17/dwemer\s+'
        }).Count -ne 1) { return $false }
    }
    return ((Invoke-ReignKeyDatabaseCommand Ready).Code -eq 0)
}

function Test-ReignKeySelection {
    param($Status)
    if (!$Status -or $Status.ok -ne $true -or $Status.enrolled -ne $true -or
        $Status.available -ne $true -or $Status.outcome -cne 'listed' -or !$Status.slots) { return $false }
    $count = 0
    foreach ($slot in $Status.slots) {
        if ($slot.bound -eq $true) {
            if ($slot.source -cne 'global_bound' -or $slot.binding.originMatches -ne $true) { return $false }
            $id = $slot.binding.keyId
        } elseif ($slot.source -ceq 'global_auto') {
            if ($slot.autoCandidates -ne 1) { return $false }
            $id = $slot.autoKey.keyId
        } elseif ($slot.source -ceq 'none') { continue }
        else { return $false }
        # Reign filters this list to keys for the slot's provider and destination.
        if ([string]::IsNullOrWhiteSpace($id) -or @($slot.keys | Where-Object {
            $_.keyId -ceq $id -and $_.configured -eq $true
        }).Count -ne 1) { return $false }
        $count++
    }
    return ($count -gt 0)
}

function Confirm-ReignKeySelection {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        try {
            $status = Invoke-RestMethod -Uri 'http://127.0.0.1:8089/api/global-keys' -TimeoutSec 4 -MaximumRedirection 0 -ErrorAction Stop
            if (Test-ReignKeySelection $status) { return $true }
        } catch { }
        if ($attempt -lt 2) { Start-Sleep -Milliseconds 600 }
    }
    return $false
}

# WSL registrations can use extended Windows paths, which Windows PowerShell's
# filesystem provider cannot resolve with Join-Path.
function Get-ReignRegistrationRoot([string]$Path) {
    if ($Path.StartsWith('\\?\UNC\', [StringComparison]::OrdinalIgnoreCase)) {
        $Path = '\\' + $Path.Substring(8)
    } elseif ($Path.StartsWith('\\?\', [StringComparison]::Ordinal)) {
        $Path = $Path.Substring(4)
    }
    return [IO.Path]::GetFullPath($Path)
}

if ($LibraryOnly) { return }

function Get-ReignServerHealth {
    try {
        $health = Invoke-RestMethod -Uri 'http://127.0.0.1:8089/health' -TimeoutSec 3
        $control = Invoke-RestMethod -Uri 'http://127.0.0.1:8089/reign-control/status' -TimeoutSec 3
    }
    catch { return $null }
    if (Test-ReignManagedHealth -Health $health -Control $control -Version $record.version) { return $health }
    return $null
}

$mutex = $null
$hasMutex = $false
try {
$recordPath = Join-Path $env:USERPROFILE '.reign\installation.json'
if (-not (Test-Path -LiteralPath $recordPath -PathType Leaf)) { throw 'The Reign installation record is missing.' }
$record = Get-Content -LiteralPath $recordPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($record.schema -ne 'reign-installation-v1' -or $record.protocolVersion -ne 1 -or
    $record.serverMode -ne 'dwemerdistro-wsl' -or $record.wslDistro -cne 'ReignServer') {
    throw 'The Reign installation record must select the dedicated ReignServer WSL distro.'
}

$registrations = @(Get-ChildItem 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss' | ForEach-Object { Get-ItemProperty $_.PSPath })
$selected = @($registrations | Where-Object { $_.DistributionName -ceq 'ReignServer' })
if ($selected.Count -ne 1) {
    throw 'The separate ReignServer WSL registration or its virtual disk is missing.'
}
$selectedRoot = Get-ReignRegistrationRoot $selected[0].BasePath
if (-not (Test-Path -LiteralPath ([IO.Path]::Combine($selectedRoot, 'ext4.vhdx')) -PathType Leaf)) {
    throw 'The separate ReignServer WSL registration or its virtual disk is missing.'
}
if (@($registrations | Where-Object { $_.DistributionName -cne 'ReignServer' -and
    (Get-ReignRegistrationRoot $_.BasePath) -eq $selectedRoot }).Count -ne 0) {
    throw 'ReignServer shares a WSL storage root with another distro.'
}

$mutex = New-Object Threading.Mutex($false, 'Local\Reign.Server.Startup')
try { $hasMutex = $mutex.WaitOne(120000) } catch [Threading.AbandonedMutexException] { $hasMutex = $true }
if (-not $hasMutex) { throw 'Another Reign startup is still running. Wait for it to finish and retry.' }

# WSL can power down a systemd distro after the final Windows WSL client exits.
# Keep one hidden session attached; flock makes repeated shortcut launches harmless.
$keepAlive = @('-d','ReignServer','-u','reign','--','/usr/bin/flock','-n',
    '/var/www/html/ReignServer/data/launcher-keepalive.lock','/bin/sleep','infinity')
Start-Process -FilePath "$env:SystemRoot\System32\wsl.exe" -ArgumentList $keepAlive -WindowStyle Hidden
# Connected Global API Keys live in the DwemerDistro distro; hold (flock-guarded) keeps it and its key socket running.
$usesReignKeyStore = $record.PSObject.Properties['globalKeysDistro'] -and $record.globalKeysDistro -ceq 'DwemerAI4Skyrim3'
if ($usesReignKeyStore) {
    Start-Process -FilePath "$env:SystemRoot\System32\wsl.exe" -WindowStyle Hidden `
        -ArgumentList @('-d','DwemerAI4Skyrim3','-u','root','--exec','/usr/local/bin/ddistro_keys_api','hold')
    try { $storeReady = Test-ReignKeyDatabase } catch { $storeReady = $false }
    if (!$storeReady) { Write-Warning 'Could not confirm the DwemerDistro key database. Checking saved keys after startup.' }
}

& wsl.exe -d ReignServer -u root -- systemctl start postgresql apache2
if ($LASTEXITCODE -ne 0) { throw 'ReignServer PostgreSQL or web proxy could not start.' }
$health = Ensure-ReignServer -Health { Get-ReignServerHealth } -Recover {
    $recovery = Join-Path $PSScriptRoot 'reign-recover.py'
    if (-not (Test-Path -LiteralPath $recovery -PathType Leaf)) { throw 'The Reign recovery helper is missing. Repair the launcher installation.' }
    # Stop the managed unit first so its restart policy cannot race recovery.
    & wsl.exe -d ReignServer -u root -- systemctl stop reignserver.service
    # A failed stop of an unhealthy unit is followed by exact owned-process recovery.
    $recoveryWsl = Resolve-ReignRecoveryPath $recovery
    & wsl.exe -d ReignServer -u root --exec /usr/bin/python3 -B $recoveryWsl
    if ($LASTEXITCODE -ne 0) { throw 'Reign process recovery failed; see the launcher error output. No unrelated process was selected.' }
    Reset-ReignFailureIfNeeded
} -StartServer {
    & wsl.exe -d ReignServer -u root -- systemctl start reignserver.service
    if ($LASTEXITCODE -ne 0) { throw 'The dedicated ReignServer service did not start. Check its service log.' }
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while (-not (Get-ReignServerHealth)) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'ReignServer did not become healthy within 60 seconds.' }
        Start-Sleep -Milliseconds 500
    }
} -OpenBrowser {
    if ($usesReignKeyStore) {
        try { & (Join-Path $PSScriptRoot 'Connect-GlobalKeys.ps1') -RefreshExisting -InstallationFile $recordPath }
        catch { Write-Warning 'Global API Keys refresh deferred. Check the installed connection helper.' }
        if (Confirm-ReignKeySelection) {
            Write-Output 'Global API Keys are available and the selected keys are configured.' | Out-Host
        } else {
            Write-Warning 'Reign is running, but the selected Global API Keys could not be confirmed. Check DwemerDistro and API Settings before sending dialogue. No keys were changed.'
        }
    }
    if ($OpenControlCenter) { Show-ReignControlCenter }
}
Write-Output "ReignServer $($health.serverVersion) is running in its own WSL distro."
} catch {
    $message = $_.Exception.Message
    Write-Error -Message $message -ErrorAction Continue
    Add-Type -AssemblyName System.Windows.Forms
    [void][Windows.Forms.MessageBox]::Show($message, 'Reign startup failed', 'OK', 'Error')
    exit 1
} finally {
    if ($hasMutex) { $mutex.ReleaseMutex() }
    if ($null -ne $mutex) { $mutex.Dispose() }
}
