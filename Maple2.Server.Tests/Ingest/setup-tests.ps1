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

exit $bad
