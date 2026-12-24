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
Assert-Same 'password: example not offered' ($asked -like '*keeps the one*').Count 0
Assert-Same 'password: asked until one came' (Get-EnvValue 'DB_PASSWORD') 'my own'
$ingest['check-setup database'] = { 3 }
foreach ($answer in 1..20) { $answers.Enqueue('') }
$asked.Clear()
Assert-Same 'password: no answer' ((Get-Stop { Step-Database $false }) -like 'No connection*') $true
Assert-Same 'password: own offered' ($asked -like '*keeps the one*').Count 5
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
$Root = $realRoot

exit $bad
