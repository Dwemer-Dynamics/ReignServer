#Requires -Version 5.1
# Disposable, disconnected contract. No registry query, WSL launch, socket or credential access.
[CmdletBinding()]
param([string]$FixtureParent = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Connect-GlobalKeys.ps1') -LibraryOnly
$root = Join-Path $FixtureParent ("reign-keys-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root -ErrorAction Stop | Out-Null
$path = Join-Path $root 'installation.json'
$product = Join-Path $root 'distro-product.json'
$storeName = 'DwemerAI4Skyrim3'
$serverName = 'ReignServer'
$script:cases = 0
$script:mock = @{}
$fixtureValue = [guid]::NewGuid().ToString('N')

function Require([bool]$Condition, [string]$Case) {
    if (!$Condition) { throw "Global keys contract failed ($Case)." }
    $script:cases++
}
function Reset-Store([string]$Fault='') {
    $script:mock = @{fault=$Fault;state='stale';commands=@();grants=@();registrations=0;commits=0;discards=0;writes=0}
}
function Test-ReignKeyDistro([string]$Name) { return $mock.fault -ne 'missing' }
function Invoke-ReignKeyCommand([string]$Name,[string[]]$Command,[string]$Stdin) {
    $op = $Command[1]
    $mock.commands += $op
    $result = @{Code=0;Text=''}
    if (($Command -join ' ').Contains($fixtureValue)) { throw 'Sensitive argv.' }
    if ($Command[0] -eq '/usr/local/bin/reignctl') {
        if ($Name -cne $serverName) { throw 'Foreign server.' }
    } elseif ($Name -cne $storeName) { throw 'Foreign store.' }
    switch ($op) {
        'global-keys-status' {
            if ($mock.fault -eq 'offline') { $result.Code=1 }
            $result.Text=$mock.state
        }
        '-c' { $result.Text=if ($mock.fault -eq 'ownership') {'5 777'} elseif ($mock.fault -eq 'writable') {'0 725'} else {'0 755'} }
        '-I' {
            if ($mock.fault -eq 'catalog' -or !$Stdin.Contains('ApiKeyManager.php')) { $result.Code=1 }
        }
        'ensure' { if ($mock.fault -eq 'ensure') { $result.Code=1 } }
        'register' {
            $mock.registrations++
            if ($Command[2] -cne 'reign' -or $Command[3] -cne '--providers') { throw 'Foreign registration.' }
            $mock.grants = $Command[4].Split(',')
            $names = @($mock.grants | Sort-Object)
            if ($mock.fault -eq 'pending') { $result.Code=1; break }
            if ($mock.fault -eq 'invalid') { $result.Text='{'+$fixtureValue; break }
            if ($mock.fault -eq 'mismatch') { $names+=@('extra') }
            $result.Text = @{client='reign'; stage='1234567890abcdef'; socket='/mnt/wsl/dwemerdistro-keys/keys.sock';
                providers=$names; token=$fixtureValue} | ConvertTo-Json -Compress
        }
        'global-keys-enroll' {
            $body = $Stdin | ConvertFrom-Json
            if ($body.token -cne $fixtureValue -or $body.providers -cne ($mock.grants -join ',')) { throw 'Invalid stdin.' }
            $mock.refresh=$body.refreshExisting
            if ($mock.fault -eq 'refused') { $result.Code=3; $result.Text='reign-keys-not-written'; break }
            $mock.writes++
            if ($mock.fault -eq 'unknown') { $result.Code=1; break }
            $result.Text='stored'
        }
        'commit' {
            if ($Command[2] -cne 'reign' -or $Command[4] -cne '1234567890abcdef') { throw 'Foreign commit.' }
            if ($mock.fault -eq 'commit') { $result.Code=1; break }
            $mock.commits++
            $mock.state='current'
        }
        'discard' {
            if ($Command[2] -cne 'reign' -or $Command[4] -cne '1234567890abcdef') { throw 'Foreign discard.' }
            $mock.discards++
            if ($mock.fault -eq 'discard') { $result.Code=1 }
        }
        default { throw 'Unexpected command.' }
    }
    return $result
}
function Connect-Fixture([bool]$Refresh=$true) {
    Invoke-ReignGlobalKeyConnection $storeName $serverName $path $product $Refresh
}
function Expect-Failure([string]$Reason) {
    $failure=$null
    try { Connect-Fixture | Out-Null } catch { $failure=$_.Exception.Message }
    Require ($failure -and !$failure.Contains($fixtureValue)) $Reason
}
try {
    $source=Join-Path (Split-Path $PSScriptRoot -Parent) 'distro-product.json'
    Copy-Item -LiteralPath $source -Destination $product
    $grants=Read-ReignProductGrants $product
    Require ($grants.Split(',') -ccontains 'ploofy') 'approved catalog'
    Reset-Store
    Require ((Connect-Fixture) -eq 'not-selected' -and !$mock.commands.Count) 'missing installation'
    $fixtureRecord=[ordered]@{schema='reign-installation-v1';serverMode='dwemerdistro-wsl';wslDistro=$serverName;
        preserved=@{profile='sample';origin='https://example.invalid';binding='fixture-choice'}}
    [IO.File]::WriteAllText($path,($fixtureRecord|ConvertTo-Json))
    Require ((Connect-Fixture) -eq 'not-selected' -and !$mock.commands.Count) 'no existing store opt-in'
    Require ((Connect-Fixture $false) -eq 'connected' -and !$mock.refresh -and $mock.commits -eq 1) 'explicit fresh enrollment'
    $record=[IO.File]::ReadAllText($path)
    $reloaded=$record|ConvertFrom-Json
    Require ($reloaded.globalKeysDistro -ceq $storeName -and $reloaded.preserved.profile -eq 'sample' -and
        $reloaded.preserved.binding -eq 'fixture-choice' -and $reloaded.preserved.origin -eq 'https://example.invalid' -and
        !$record.Contains($fixtureValue)) 'atomic record replacement and preservation'
    Reset-Store
    Require ((Connect-Fixture) -eq 'connected' -and $mock.refresh -and $mock.registrations -eq 1 -and
        ($mock.grants -join ',') -ceq $grants -and $mock.writes -eq 1 -and $mock.commits -eq 1) 'stale manifest upgrade'
    Require ((Connect-Fixture) -eq 'current' -and $mock.registrations -eq 1 -and $mock.commits -eq 1) 'repeat no-op'
    Require ([IO.File]::ReadAllText($path) -ceq $record) 'refresh leaves record byte-identical'
    Reset-Store
    $mock.state='absent'
    Require ((Connect-Fixture) -eq 'absent' -and !$mock.registrations) 'no local enrollment'
    $mock.state='custom'
    Expect-Failure 'restricted grant'
    Require (!$mock.registrations) 'no custom grant expansion'
    foreach($fault in @('missing','offline','ownership','writable','catalog','ensure','pending','invalid','mismatch','refused','unknown','commit')){
        Reset-Store $fault
        Expect-Failure $fault
        Require (!$mock.commits -and $mock.discards -eq [int]($fault -in 'refused','mismatch') -and
            $mock.writes -eq [int]($fault -in 'unknown','commit') -and
            $mock.registrations -eq [int]($fault -in 'pending','invalid','mismatch','refused','unknown','commit') -and
            [IO.File]::ReadAllText($path) -ceq $record) ("preserved: "+$fault)
    }
    Reset-Store
    [IO.File]::WriteAllText($path,$record.Replace($storeName,'another-store'))
    Expect-Failure 'mismatched store'
    [IO.File]::WriteAllText($path,$record.Replace($serverName,'another-server'))
    Expect-Failure 'mismatched server'
    [IO.File]::WriteAllText($path,$record.Replace($storeName,''))
    Require ((Connect-Fixture) -eq 'not-selected' -and !$mock.commands.Count) 'opt-out'
    [IO.File]::WriteAllText($path,$record)
    foreach ($bad in @('[]','["a","a"]','["bad-id"]','"only"','["a",42]')){
        [IO.File]::WriteAllText($product,'{"schema_version":1,"global_keys":{"providers":'+$bad+'}}')
        Expect-Failure 'invalid manifest'
    }
    Require (!$mock.commands.Count) 'no calls on malformed manifest'
    [IO.File]::WriteAllText($product,'[{"schema_version":1,"global_keys":{"providers":["unexpected"]}}]')
    Expect-Failure 'manifest root must be an object'
    Require (!$mock.commands.Count) 'no calls on invalid root'
    $future=Get-Content $source -Raw | ConvertFrom-Json
    $future.global_keys.providers+=@('future_approved')
    [IO.File]::WriteAllText($product,($future|ConvertTo-Json -Depth 5))
    Require ((Connect-Fixture) -eq 'connected' -and $mock.grants[-1] -ceq 'future_approved') 'manifest extension'
    $unrelated=$record+' '
    [IO.File]::WriteAllText($path,$unrelated)
    $failed=$false
    $reloaded.globalKeysDistro=''
    try { Set-ReignStoreSelection $path $record $reloaded $storeName } catch { $failed=$true }
    Require ($failed -and [IO.File]::ReadAllText($path) -ceq $unrelated) 'concurrent record preserved'
    foreach ($hook in @('Deploy-LocalWsl.ps1','Start-ReignServer-Wsl.ps1','tester-package\Start-Reign.ps1','tester-package\Install-Reign.ps1')) {
        $code=[IO.File]::ReadAllText((Join-Path $PSScriptRoot $hook))
        Require ($code.Contains('Connect-GlobalKeys.ps1') -and $code.Contains('-RefreshExisting -InstallationFile')) $hook
    }
    # The launcher tests replace all native calls and key metadata queries.
    & {
        . (Join-Path $PSScriptRoot 'Start-ReignServer-Wsl.ps1') -LibraryOnly
        Require ((Get-ReignRegistrationRoot '\\?\D:\WSL\ReignServer') -ceq 'D:\WSL\ReignServer') 'extended path'
        Require ((Get-ReignRegistrationRoot '\\?\UNC\host\share\root') -ceq '\\host\share\root') 'extended network path'
        $on='17 dwemer 5432 online postgres /var/lib/postgresql/17/dwemer /var/log/db.log'
        $off=$on.Replace(' online ',' down ')
        function Invoke-ReignKeyDatabaseCommand {
            param($Operation)
            switch ($Operation) {
                List {return @{Code=0;Lines=$script:rows}}
                Policy {return @{Code=0;Lines=@('# test',$script:policy)}}
                Ready {return @{Code=$script:probe}}
                Start {
                    $script:starts++
                    if (!$script:staysDown) { $script:rows=@($on); $script:probe=0 }
                    return @{Code=$script:result}
                }
            }
            throw 'Unknown operation'
        }
        function Check-Database($label,$records,$outcome,$expected,$expectedStarts,$code=0,$mode='auto',$unchanged=$false) {
            $script:rows=@($records);$script:probe=$outcome;$script:starts=0;$script:policy=$mode;$script:result=$code;$script:staysDown=$unchanged
            $ok = Test-ReignKeyDatabase
            Require ($ok -eq $expected -and $script:starts -eq $expectedStarts) $label
        }
        Check-Database 'warm' $on 0 $true 0
        Check-Database 'cold' $off 2 $true 1
        Check-Database 'startup-race' $off 2 $true 1 2
        Check-Database 'start-failure' $off 2 $false 1 1
        Check-Database 'postcheck-failure' $off 2 $false 1 0 auto $true
        Check-Database 'wrong-cluster' ($off.Replace('dwemer','other')) 2 $false 0
        Check-Database 'duplicate' @($off,$off) 2 $false 0
        Check-Database 'other-online' @($off,$on.Replace('dwemer','other')) 2 $false 0
        Check-Database 'manual' $off 2 $false 0 0 manual
        Check-Database 'disabled' $off 2 $false 0 0 disabled
        Check-Database 'port-occupied' $off 0 $false 0
        Check-Database 'already-starting' $off 1 $false 0
        Check-Database 'readiness-error' $off 3 $false 0
        Check-Database 'declared-online-but-unavailable' $on 2 $false 0
        $key=@{keyId='saved';configured=$true}
        $bound=@{bound=$true;source='global_bound';binding=@{keyId='saved';originMatches=$true};keys=@($key)}
        $auto=@{bound=$false;source='global_auto';autoCandidates=1;autoKey=$key;keys=@($key)}
        $script:fixture=@{ok=$true;enrolled=$true;available=$true;outcome='listed';slots=@($bound,$auto,@{source='none'})}
        Require (Test-ReignKeySelection $script:fixture) 'saved-and-auto'
        $bound.binding.originMatches=$false
        Require (!(Test-ReignKeySelection $script:fixture)) 'origin-mismatch'
        $bound.binding.originMatches=$true
        $bound.binding.keyId='other'
        Require (!(Test-ReignKeySelection $script:fixture)) 'different-key'
        $bound.binding.keyId='saved'
        $key.configured=$false
        Require (!(Test-ReignKeySelection $script:fixture)) 'not-configured'
        $key.configured=$true
        $auto.autoCandidates=2
        Require (!(Test-ReignKeySelection $script:fixture)) 'ambiguous'
        $auto.autoCandidates=1
        $script:fixture.available=$false
        Require (!(Test-ReignKeySelection $script:fixture)) 'unavailable'
        $script:fixture.available=$true
        $script:fixture.slots=@(@{source='none'})
        Require (!(Test-ReignKeySelection $script:fixture)) 'unselected'
        $script:fixture.slots=@($bound)
        function Start-Sleep {param($Milliseconds)}
        function Invoke-RestMethod {
            param($Uri,$TimeoutSec,$MaximumRedirection,$ErrorAction)
            if ($Uri -ne 'http://127.0.0.1:8089/api/global-keys' -or $TimeoutSec -ne 4 -or $MaximumRedirection -ne 0) { throw 'unexpected metadata query' }
            $script:tries++
            if ($script:tries -le $script:failures) {throw 'starting'}
            return $script:fixture
        }
        $script:tries=0;$script:failures=2
        Require ((Confirm-ReignKeySelection) -and $script:tries -eq 3) 'retry-transient'
        $script:tries=0;$script:failures=9
        Require (!(Confirm-ReignKeySelection) -and $script:tries -eq 3) 'bounded-retry'
    }
    [ordered]@{schema='reign-global-grants-ps-v1';passed=$script:cases;engine=$PSVersionTable.PSVersion.ToString();nativeCalls=0} | ConvertTo-Json -Compress
} finally {
    foreach($item in @($product,$path,$root)) { if(Test-Path -LiteralPath $item){ Remove-Item -LiteralPath $item -Force } }
}
