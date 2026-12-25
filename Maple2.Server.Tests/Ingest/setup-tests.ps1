# Tests of setup.ps1's own functions, run by SetupScriptTests in Windows PowerShell 5.1 or PowerShell 7. Everything is
# written into one new folder below $Scratch. Plain ASCII, as setup.ps1. Exit code: the number of failed checks.
param([string] $Script, [string] $Scratch)

. $Script
$EnvFile = Join-Path $Scratch '.env'
$bad = 0
function Assert-Same([string] $What, $Is, $Want) {
    if ("$Is" -cne "$Want") { $script:bad++; Write-Output "FAIL $What : '$Is' and not '$Want'" }
}
function Write-Env([string[]] $Lines) { [IO.File]::WriteAllLines($EnvFile, $Lines) }

# The questions and the ingest are played by these.
$answers = New-Object Collections.Generic.Queue[string]
$asked = New-Object Collections.Generic.List[string]
function Read-Host { param([string] $Prompt, [switch] $AsSecureString)
    $asked.Add($Prompt)
    if ($answers.Count -eq 0) { throw "asked without an answer: $Prompt" }
    $answer = $answers.Dequeue()
    if (-not $AsSecureString) { return $answer }
    $secure = New-Object Security.SecureString
    foreach ($char in $answer.ToCharArray()) { $secure.AppendChar($char) }
    return $secure
}
function Write-Host { }
$ingest = @{}   # "check-setup database" -> a script that gives the exit code
function Invoke-Ingest([string[]] $Arguments) {
    if ("$Arguments" -eq 'check-setup names') { 'a warning'; 'DATA_DB_NAME=maple-data'; 'GAME_DB_NAME=maple' }
    $global:LASTEXITCODE = & $ingest["$Arguments"]
}
function Get-Stop([scriptblock] $Run) {
    try { $null = & $Run } catch [System.OperationCanceledException] { return $_.Exception.Message }
    return ''
}

# One name for both databases, or swapped names: asked, written and tried again.
$ingest['check-setup database'] = { if ((Get-EnvValue 'DATA_DB_NAME') -eq 'maple') { 5 } else { 0 } }
$ingest['check-setup names'] = { 0 }
Write-Env 'DATA_DB_NAME=maple', 'GAME_DB_NAME=maple', 'DB_PASSWORD=p'
$answers.Enqueue('')
Step-Database $false
Assert-Same 'names: data' (Get-EnvValue 'DATA_DB_NAME') 'maple-data'
Assert-Same 'names: game' (Get-EnvValue 'GAME_DB_NAME') 'maple'
Assert-Same 'names: result' $LASTEXITCODE 0
Write-Env 'DATA_DB_NAME=maple', 'GAME_DB_NAME=maple', 'DB_PASSWORD=p'
$answers.Enqueue('n')
Assert-Same 'names: refused' ((Get-Stop { Step-Database $false }) -like '*were kept*') $true
Assert-Same 'names: refused, kept' (Get-EnvValue 'DATA_DB_NAME') 'maple'

# A run that stopped before MySQL left the example's password in .env: it is not offered as the operator's own.
$ingest['check-setup database'] = { if ((Get-EnvValue 'DB_PASSWORD') -ceq 'my own') { 0 } else { 4 } }
Write-Env 'DB_IP=localhost', 'DB_PORT=3306', 'DB_USER=root', "DB_PASSWORD=$(Get-EnvValue 'DB_PASSWORD' (Join-Path $Root '.env.example'))", 'DATA_DB_NAME=d', 'GAME_DB_NAME=g'
foreach ($answer in '', '', '', '', '', '', '', 'my own') { $answers.Enqueue($answer) }
$asked.Clear()
Step-Database $false
Assert-Same 'login: example not offered' ($asked -like '*keeps the one*').Count 0
Assert-Same 'login: asked until one came' (Get-EnvValue 'DB_PASSWORD') 'my own'
$ingest['check-setup database'] = { 3 }
foreach ($answer in 1..20) { $answers.Enqueue('') }
$asked.Clear()
Assert-Same 'login: no answer' ((Get-Stop { Step-Database $false }) -like 'No connection*') $true
Assert-Same 'login: own offered' ($asked -like '*keeps the one*').Count 5
$answers.Clear()

# .env: nobody else reads it, and a change keeps it so.
function Get-Others {
    if ($env:OS -eq 'Windows_NT') {
        $own = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value, 'S-1-5-32-544', 'S-1-5-18'
        $rules = [IO.File]::GetAccessControl($EnvFile).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
        return @($rules | Where-Object { $own -notcontains $_.IdentityReference.Value }).Count
    }
    return (& stat -c '%a' $EnvFile).Substring(1)
}
$nobody = '00'
if ($env:OS -eq 'Windows_NT') { $nobody = '0' }
Remove-Item -LiteralPath $EnvFile -Force
Step-EnvFile
Assert-Same 'rights: new file' (Get-Others) $nobody
Set-EnvValue 'DB_PASSWORD' 'x'
Assert-Same 'rights: kept' (Get-Others) $nobody
if ($env:OS -eq 'Windows_NT') { $null = & icacls.exe $EnvFile /grant '*S-1-1-0:R' } else { & chmod 644 $EnvFile }
Step-EnvFile
Assert-Same 'rights: file of an older setup' (Get-Others) $nobody
Assert-Same 'rights: no file left' (Test-Path -LiteralPath "$EnvFile.new") $false

# A setting that came with an update is named without its value.
$said = New-Object Collections.Generic.List[string]
function Write-Host { param($Object, $ForegroundColor) $said.Add("$Object") }
Write-Env 'DB_IP=here'
Step-EnvFile
Assert-Same 'added: named' @($said -like 'Added DB_PASSWORD*').Count 1
Assert-Same 'added: no value' @($said -like '*maplestory*').Count 0
Assert-Same 'added: own line kept' (Get-EnvValue 'DB_IP') 'here'

# A running server is seen by its file.
$realRoot = $Root
$Root = Join-Path $Scratch 'server [1]'
$dll = Join-Path $Root 'Maple2.Server.Game/bin/Release/net8.0/Maple2.Server.Game.dll'
$null = New-Item -ItemType Directory -Force -Path (Split-Path $dll -Parent)
[IO.File]::WriteAllText($dll, 'x')
Assert-Same 'running: none' "$(Get-RunningServers)" ''
$open = [IO.File]::Open($dll, 'Open', 'Read', 'Read')
Assert-Same 'running: Game' "$(Get-RunningServers)" 'Game'
$open.Dispose()

# No navigation meshes (-NoNavmesh with the folder a ZIP leaves empty, or without the folder): said, with what to do.
$meshes = Join-Path $Root 'Maple2.Server.Game/Navmeshes'
Assert-Same 'navmesh: no folder' ((Get-NavmeshWarning) -like '*will not start*without -NoNavmesh*git submodule update --init*') $true
$null = New-Item -ItemType Directory -Force -Path $meshes
[IO.File]::WriteAllText((Join-Path $meshes 'README.md'), 'x')
Assert-Same 'navmesh: none' ((Get-NavmeshWarning) -like '*will not start*') $true
[IO.File]::WriteAllText((Join-Path $meshes '02000001_tw_a.navmesh'), 'x')
Assert-Same 'navmesh: some' (Get-NavmeshWarning) ''

# The data pack: a folder's [ is no pattern, a wrong file never gets its name and is not tried for ever.
$from = Join-Path $Scratch 'web'
$to = Join-Path $Scratch 'data [1]'
$null = New-Item -ItemType Directory -Force -Path $from, $to
[IO.File]::WriteAllText((Join-Path $from 'Server.m2d'), 'abc')
$PackUrl = 'file:///' + $from.Replace('\', '/').TrimStart('/')
$PackFiles = @(@{ Name = 'Server.m2d'; Sha256 = 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad' })
Save-Pack $to
Assert-Same 'pack: there' (Test-Path -LiteralPath (Join-Path $to 'Server.m2d')) $true
$PackFiles = @(@{ Name = 'Server.m2d'; Sha256 = ('0' * 64) })
Remove-Item -LiteralPath (Join-Path $to 'Server.m2d')
Assert-Same 'pack: wrong' ((Get-Stop { Save-Pack $to }) -like '*not the right one*') $true
Assert-Same 'pack: wrong, no name' (Test-Path -LiteralPath (Join-Path $to 'Server.m2d')) $false

# Folders the server or its data should not be in.
Assert-Same 'folder: may write' (Get-Stop { Assert-Writable $to 'no' }) ''
Assert-Same 'folder: may not' ((Get-Stop { Assert-Writable (Join-Path $Scratch 'none') 'Go elsewhere.' }) -like '*Go elsewhere.') $true
$before = $env:OneDrive
$env:OneDrive = Join-Path $Scratch 'One'
Assert-Same 'onedrive: in it' (Test-InOneDrive (Join-Path $env:OneDrive 'Maple2')) $true
Assert-Same 'onedrive: itself' (Test-InOneDrive $env:OneDrive) $true
Assert-Same 'onedrive: beside it' (Test-InOneDrive (Join-Path $Scratch 'OneMore')) $false
$Root = Join-Path $Scratch 'Maple2'
Assert-Same 'data folder: beside' (Get-DefaultDataFolder) (Join-Path $Scratch 'Maple2-data')
$Root = Join-Path $env:OneDrive 'Maple2'
Assert-Same 'data folder: not in OneDrive' (Test-InOneDrive (Get-DefaultDataFolder)) $false
$env:OneDrive = $before
$Root = [IO.Path]::GetPathRoot($Scratch)
Assert-Same 'data folder: of a drive' (Get-DefaultDataFolder) (Join-Path $Root 'Maple2-data')
$Root = $realRoot

Assert-Same 'dotnet: 32-bit' (Test-Dotnet32 'C:\Program Files (x86)\dotnet\dotnet.exe') $true
Assert-Same 'dotnet: 64-bit' (Test-Dotnet32 'C:\Program Files\dotnet\dotnet.exe') $false

# wait-world.ps1 asks where World listens: at GRPC_BIND_IP alone when .env sets it.
$tools = Join-Path $Scratch 'server/tools/windows'
$null = New-Item -ItemType Directory -Force -Path $tools
Copy-Item -LiteralPath (Join-Path (Split-Path $Script -Parent) 'tools/windows/wait-world.ps1') -Destination $tools
function Get-WaitCode([string] $Setting) {
    [IO.File]::WriteAllLines((Join-Path $Scratch 'server/.env'), [string[]] @("GRPC_WORLD_PORT=$worldPort", $Setting))
    $null = & (Join-Path $tools 'wait-world.ps1') -Seconds 2
    return $LASTEXITCODE
}
foreach ($case in @(
        @{ At = '127.0.0.2'; Setting = 'GRPC_BIND_IP=127.0.0.2'; Code = 0 },
        @{ At = '127.0.0.2'; Setting = '# GRPC_BIND_IP=127.0.0.2'; Code = 1 },
        @{ At = '0.0.0.0'; Setting = 'GRPC_BIND_IP=0.0.0.0'; Code = 0 },
        @{ At = '127.0.0.1'; Setting = 'GRPC_BIND_IP=bad'; Code = 0 })) {
    $listener = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Parse($case.At)), 0
    $listener.Start()
    $worldPort = $listener.LocalEndpoint.Port
    Assert-Same "wait-world: $($case.Setting) at $($case.At)" (Get-WaitCode $case.Setting) $case.Code
    $listener.Stop()
}

exit $bad
