# Sets the server up on Windows, from the client's files to the filled databases. Start it with setup.bat.
# Works in Windows PowerShell 5.1 (the one Windows has) and in PowerShell 7. A step that fails stops the script and says
# why. Run it again after that: finished steps are skipped and the answers in .env are offered again.
# This file is plain ASCII: Windows PowerShell 5.1 reads any other character in it wrongly.
param(
    [string] $Client,      # MapleStory2.exe, the client's folder or its Data folder (asked for when not given)
    [string] $DataFolder,  # where the server's own copy of the client files goes
    [string] $Region,      # KR, NA, CN, JP, TH, TW
    [string] $DbHost,
    [string] $DbPort,
    [string] $DbUser,
    [switch] $NoNavmesh,   # leave the navigation meshes as they are (a map without one cannot be entered; with none at all the Game server does not start)
    [switch] $NoIngest     # stop before the ingest
)

$ErrorActionPreference = 'Stop'

$Root = $PSScriptRoot
$EnvFile = Join-Path $Root '.env'
$Regions = 'KR', 'NA', 'CN', 'JP', 'TH', 'TW'

# The data pack this server is built and tested with. Not releases/latest: the newest release has no Server.m2d.
$PackUrl = 'https://github.com/MS2Community/MapleStory2-XML/releases/download/v1.3.2'
$PackFiles = @(
    @{ Name = 'Server.m2d'; Sha256 = '37a46cc144d766bcad007f14e4995f76f6be023454df682af08ed47f516e6ba6' }
    @{ Name = 'Server.m2h'; Sha256 = '244e6a8b2a50c30769cbd07ffa722932fa30d1eef4caf5245163c900c95c2d3c' }
    @{ Name = 'Xml.m2d'; Sha256 = '7ce8b08c0d93e26fc600adbe1d38266d5027341eabd4536015e53307313f1bff' }
    @{ Name = 'Xml.m2h'; Sha256 = '34c245de4cf34f427a4b0817b32c64d23a17ba6a3d708de33b678e03b5ed38ab' }
)
$PackBytes = 240MB

# What the ingest reads from the client itself, each with its .m2h (the same list as DataPack.cs).
$ClientPacks = @(
    'Resource/Exported', 'Resource/Library',
    'Resource/Model/Map', 'Resource/Model/Effect', 'Resource/Model/Camera', 'Resource/Model/Tool', 'Resource/Model/Item',
    'Resource/Model/Npc', 'Resource/Model/Path', 'Resource/Model/Character', 'Resource/Model/Textures'
)
$ClientFiles = $ClientPacks | ForEach-Object { "$_.m2d"; "$_.m2h" }

# This script writes only into a data folder it made itself, which has this file.
$Marker = 'maple2-server-data.txt'

function Write-Step([string] $Text) {
    Write-Host ''
    Write-Host "== $Text" -ForegroundColor Cyan
}

function Stop-Setup([string] $Reason) {
    throw (New-Object System.OperationCanceledException $Reason)
}

# Asks with the present value as the answer to a plain Enter.
function Read-Answer([string] $Question, [string] $Default) {
    if ($Default) {
        $answer = Read-Host "$Question [$Default]"
    } else {
        $answer = Read-Host $Question
    }
    if ([string]::IsNullOrWhiteSpace($answer)) { return $Default }
    return $answer.Trim()
}

# ---- .env ----

function Get-EnvLines([string] $Path = $EnvFile) {
    # .NET and not Get-Content/Set-Content: 5.1 would read and write the file in the system's old code page.
    return , [IO.File]::ReadAllLines($Path)
}

# Written beside it and then put in its place; who may read the file stays as it was (on Windows Replace keeps that, on
# Linux the copy).
function Save-EnvLines([string[]] $Lines) {
    $new = "$EnvFile.new"
    Copy-Item -LiteralPath $EnvFile -Destination $new -Force
    [IO.File]::WriteAllLines($new, $Lines, (New-Object Text.UTF8Encoding $false))
    try {
        [IO.File]::Replace($new, $EnvFile, [NullString]::Value)
    } catch [IO.IOException], [UnauthorizedAccessException] {
        Move-Item -LiteralPath $new -Destination $EnvFile -Force   # a drive that cannot replace a file
        Protect-EnvFile
    }
}

# The MySQL password is in .env, so only this user, the administrators and the system may read the file. A drive without
# such rights (FAT, some network folders) leaves it as it is.
function Protect-EnvFile {
    $ErrorActionPreference = 'Continue'   # 5.1 would stop at a line icacls writes to its error output
    if ($env:OS -eq 'Windows_NT') {
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $null = & icacls.exe $EnvFile /inheritance:r /grant:r "*${me}:F" '*S-1-5-32-544:F' '*S-1-5-18:F' 2>&1
    } else {
        $null = & chmod go-rwx $EnvFile 2>&1
    }
}

# The value as the servers read it (Dotenv.cs): the last line counts, without the spaces and one pair of quotes around it.
function Get-EnvValue([string] $Name, [string] $Path = $EnvFile) {
    $value = ''
    foreach ($line in (Get-EnvLines $Path)) {
        if ($line -match "^\s*$Name\s*=(.*)$") { $value = $Matches[1].Trim() }
    }
    if ($value.Length -ge 2 -and ($value[0] -eq "'" -or $value[0] -eq '"') -and $value[$value.Length - 1] -eq $value[0]) {
        $value = $value.Substring(1, $value.Length - 2)
    }
    return $value
}

# Changes the line in its place; a setting that is only there as a comment gets its line below that, a new one goes to the end.
function Set-EnvValue([string] $Name, [string] $Value) {
    $text = $Value
    if ($Value -match "^[\s'`"]|[\s'`"]`$|[`$#]") { $text = "'$Value'" }
    $result = New-Object Collections.Generic.List[string]
    $found = $false
    foreach ($line in (Get-EnvLines)) {
        if ($line -match "^\s*$Name\s*=") {
            $result.Add("$Name=$text")
            $found = $true
        } else {
            $result.Add($line)
        }
    }
    if (-not $found) {
        $comment = $result.FindIndex([Predicate[string]] { param($line) $line -match "^\s*#\s*$Name\s*=" })
        if ($comment -ge 0) { $result.Insert($comment + 1, "$Name=$text") } else { $result.Add("$Name=$text") }
    }
    Save-EnvLines $result.ToArray()
}

# Turns a setting off and keeps its line as a comment.
function Clear-EnvValue([string] $Name) {
    Save-EnvLines ((Get-EnvLines) | ForEach-Object { if ($_ -match "^\s*$Name\s*=") { "# $($_.Trim())" } else { $_ } })
}

# ---- files ----

function Test-SamePath([string] $A, [string] $B) {
    if (-not $A -or -not $B) { return $false }
    $trim = [char[]] '\/'
    return [IO.Path]::GetFullPath($A).TrimEnd($trim) -eq [IO.Path]::GetFullPath($B).TrimEnd($trim)
}

# C:\Program Files and the like are closed to a program without administrator rights.
function Assert-Writable([string] $Folder, [string] $Advice) {
    $file = Join-Path $Folder "setup-$([Guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($file, '')
        [IO.File]::Delete($file)
    } catch {
        Stop-Setup "This user may not write into $Folder ($($_.Exception.GetBaseException().Message)). $Advice"
    }
}

function Test-InOneDrive([string] $Path) {
    $slash = [string] [IO.Path]::DirectorySeparatorChar
    $full = [IO.Path]::GetFullPath($Path) + $slash
    foreach ($folder in $env:OneDrive, $env:OneDriveConsumer, $env:OneDriveCommercial) {
        if ($folder -and $full.StartsWith($folder.TrimEnd('\', '/') + $slash, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

# Beside the server's folder; not in OneDrive, which would upload it, and not above a drive.
function Get-DefaultDataFolder {
    $parent = [IO.Path]::GetDirectoryName($Root)   # nothing for a drive itself
    if ($parent -and -not (Test-InOneDrive $parent)) { return Join-Path $parent 'Maple2-data' }
    if ($parent) { return "$env:SystemDrive\Maple2-data" }
    return Join-Path $Root 'Maple2-data'
}

function Test-Sha256([string] $Path, [string] $Sha256) {
    return (Test-Path -LiteralPath $Path) -and ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Sha256)
}

# The copy has the size and the date of its source: nothing to do.
function Test-Copied([string] $From, [string] $To) {
    if (-not (Test-Path -LiteralPath $To)) { return $false }
    $a = Get-Item -LiteralPath $From -Force
    $b = Get-Item -LiteralPath $To -Force
    return $a.Length -eq $b.Length -and [Math]::Abs(($a.LastWriteTimeUtc - $b.LastWriteTimeUtc).TotalSeconds) -lt 3
}

# Written under another name first, so that a stopped copy is never taken for a finished one.
function Copy-ClientFile([string] $From, [string] $To) {
    if (Test-Copied $From $To) { return }
    Write-Host ("  {0} ({1:N0} MB)" -f (Split-Path $To -Leaf), ((Get-Item -LiteralPath $From -Force).Length / 1MB))
    $null = New-Item -ItemType Directory -Force -Path (Split-Path $To -Parent)
    Copy-Item -LiteralPath $From -Destination "$To.partial" -Force
    # The ingest opens a pack for writing too, which a read-only file refuses.
    (Get-Item -LiteralPath "$To.partial" -Force).IsReadOnly = $false
    Move-Item -LiteralPath "$To.partial" -Destination $To -Force
}

# The Data folder for what was picked: MapleStory2.exe (in the client's folder or in its x64 folder), the client's folder
# or the Data folder itself.
function Find-ClientData([string] $Picked) {
    $Picked = $Picked.Trim().Trim('"')
    if (-not (Test-Path -LiteralPath $Picked)) { return '' }
    $folder = (Get-Item -LiteralPath $Picked -Force).FullName
    if (Test-Path -LiteralPath $folder -PathType Leaf) { $folder = Split-Path $folder -Parent }
    foreach ($candidate in @($folder, (Join-Path $folder 'Data'), (Join-Path (Join-Path $folder '..') 'Data'))) {
        if (Test-Path -LiteralPath (Join-Path (Join-Path $candidate 'Resource') 'Exported.m2d')) {
            return [IO.Path]::GetFullPath($candidate)
        }
    }
    return ''
}

function Select-Client {
    Write-Host 'Choose the MapleStory2.exe of the client you play.'
    try {
        Add-Type -AssemblyName System.Windows.Forms
        $dialog = New-Object System.Windows.Forms.OpenFileDialog -Property @{
            Filter = 'MapleStory2.exe|MapleStory2.exe|Programs|*.exe'
            Title = 'The MapleStory2.exe of the client you play'
        }
        $null = $dialog.ShowDialog((New-Object System.Windows.Forms.Form -Property @{ TopMost = $true }))
        return $dialog.FileName
    } catch {
        return Read-Host 'Path of the client (its folder or its MapleStory2.exe)'
    }
}

function Get-FreeBytes([string] $Path) {
    try {
        return (New-Object IO.DriveInfo ([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($Path)))).AvailableFreeSpace
    } catch {
        return [long]::MaxValue   # a network folder: not known
    }
}

# May this script write into the folder? Yes when it is new, empty or made by this script.
function Test-OwnFolder([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $true }
    if (Test-Path -LiteralPath (Join-Path $Path $Marker)) { return $true }
    return -not (Get-ChildItem -LiteralPath $Path -Force | Select-Object -First 1)
}

# A folder the operator filled by hand (README) with everything in it: used as it is, nothing is written.
function Test-CompleteFolder([string] $Path) {
    foreach ($file in $ClientFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $Path $file))) { return $false }
    }
    foreach ($file in $PackFiles) {
        if (-not (Test-Sha256 (Join-Path $Path $file.Name) $file.Sha256)) { return $false }
    }
    return $true
}

# ---- the steps ----

# dotnet --list-sdks and --list-runtimes print "8.0.428 [folder]" and "Microsoft.NETCore.App 8.0.34 [folder]".
function Test-Dotnet([string[]] $Sdks, [string[]] $Runtimes) {
    $majors = @($Sdks | Where-Object { $_ -match '^(\d+)\.\d+\.\d+' } | ForEach-Object { [int] ($_ -replace '^(\d+)\..*$', '$1') })
    if ($majors -contains 8) { return $true }
    # A newer SDK builds the server too, but it runs only with the .NET 8 runtimes.
    return @($majors | Where-Object { $_ -gt 8 }).Count -gt 0 -and
        @($Runtimes | Where-Object { $_ -match '^Microsoft\.NETCore\.App 8\.' }).Count -gt 0 -and
        @($Runtimes | Where-Object { $_ -match '^Microsoft\.AspNetCore\.App 8\.' }).Count -gt 0
}

function Test-Dotnet32([string] $Path) {
    return $Path -match '[\\/]Program Files \(x86\)[\\/]'
}

function Step-Dotnet {
    Write-Step '1 of 7: .NET 8'
    $link = 'https://dotnet.microsoft.com/download/dotnet/8.0'
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Stop-Setup "The .NET 8 SDK is not installed (or this window was opened before it was). Get the SDK from $link, then open a new window and run setup again."
    }
    # Installed beside the 64-bit one, the 32-bit .NET is often the one a window finds first, and it does not see the other's SDK.
    $path = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    if (Test-Dotnet32 $path) {
        Stop-Setup "The dotnet that is found first is the 32-bit one ($path); the server needs the 64-bit .NET 8 SDK (x64), from $link. Remove the 32-bit .NET in the Windows settings (Apps), open a new window and run setup again."
    }
    $sdks = @(& dotnet --list-sdks)
    if (-not (Test-Dotnet $sdks @(& dotnet --list-runtimes))) {
        $have = 'none'
        if ($sdks.Count -gt 0) { $have = ($sdks | ForEach-Object { ($_ -split ' ')[0] }) -join ', ' }
        Stop-Setup "The .NET 8 SDK is missing (SDKs here: $have). Get the SDK, not only the runtime, from $link and run setup again."
    }
    Write-Host 'Found.' -ForegroundColor Green
}

function Step-EnvFile {
    Write-Step '2 of 7: settings file (.env)'
    $example = Join-Path $Root '.env.example'
    if (-not (Test-Path -LiteralPath $EnvFile)) {
        Copy-Item -LiteralPath $example -Destination $EnvFile
        Protect-EnvFile
        Write-Host 'Made from .env.example.' -ForegroundColor Green
        return
    }
    Protect-EnvFile   # one made by hand or by an older setup is open to every user
    # Settings that came with an update.
    foreach ($line in [IO.File]::ReadAllLines($example)) {
        if ($line -match '^([A-Z][A-Z0-9_]*)=(.*)$') {
            $name = $Matches[1]
            $value = $Matches[2]
            if (-not ((Get-EnvLines) -match "^\s*$name\s*=")) {
                Set-EnvValue $name $value
                Write-Host "Added $name (the value of .env.example)."
            }
        }
    }
    Write-Host 'Yours is kept.' -ForegroundColor Green
}

function Invoke-Ingest([string[]] $Arguments) {
    # Not into a variable: the output goes straight to the window. The exit code is in $LASTEXITCODE.
    & dotnet run --project (Join-Path $Root 'Maple2.File.Ingest') -c Release --no-build -- $Arguments
}

# The programs of this folder that run now. start.bat starts them as "dotnet <file>.dll", so no process has their name; the
# files say it: Windows opens the file of a running program for nobody who wants to write.
function Get-RunningServers {
    foreach ($name in 'World', 'Login', 'Web', 'Game') {
        $dll = Join-Path $Root "Maple2.Server.$name/bin/Release/net8.0/Maple2.Server.$name.dll"
        if (-not (Test-Path -LiteralPath $dll)) { continue }
        try {
            [IO.File]::Open($dll, 'Open', 'ReadWrite', 'None').Dispose()
        } catch [IO.IOException] {
            $name
        } catch [UnauthorizedAccessException] {
            continue   # not writable for another reason; the build says which
        }
    }
}

function Step-Build {
    Write-Step '3 of 7: build the server'
    $running = @(Get-RunningServers)
    if ($running.Count -gt 0) {
        Stop-Setup "The server is still running ($($running -join ', ')), and Windows does not replace the files of a running program. Stop it (Ctrl+C in its windows, Game before World) and run setup again."
    }
    & dotnet build (Join-Path $Root 'Maple2.sln') -c Release -v minimal -nologo -clp:ErrorsOnly
    if ($LASTEXITCODE -ne 0) {
        Stop-Setup 'The build failed; the first line with "error" above says why. If the server is still running, close its windows first. The first build needs the internet (NuGet packages).'
    }
    Invoke-Ingest 'check-setup', 'tools'
    if ($LASTEXITCODE -ne 0) { Stop-Setup 'dotnet-ef, the tool that makes the tables of the game database, does not run (see above).' }
    Write-Host 'Built.' -ForegroundColor Green
}

function Read-Password([bool] $HasOne) {
    $question = 'MySQL password'
    if ($HasOne) { $question = 'MySQL password (Enter keeps the one in .env)' }
    $secure = Read-Host $question -AsSecureString
    if ($secure.Length -eq 0) { return '' }
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
    } finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
    }
}

# Tries the database settings; the result is in $LASTEXITCODE. One name for both databases, or a game database under the
# other name, is mended with a question here: the ingest would drop that database when its layout changes.
function Invoke-DatabaseCheck {
    Invoke-Ingest 'check-setup', 'database'
    if ($LASTEXITCODE -ne 5) { return }
    $names = [ordered] @{}
    Invoke-Ingest 'check-setup', 'names' | ForEach-Object {
        if ($_ -match '^(DATA_DB_NAME|GAME_DB_NAME)=(.+)$') { $names[$Matches[1]] = $Matches[2] } else { Write-Host $_ }
    }
    if ($LASTEXITCODE -ne 0 -or $names.Count -ne 2) { Stop-Setup 'The database names in .env are not right (see above). Change them there and run setup again.' }
    Write-Host 'These names keep every account and character:'
    foreach ($name in $names.Keys) { Write-Host "  $name=$($names[$name])  (now: $(Get-EnvValue $name))" }
    if ((Read-Answer 'Write them into .env? No database is deleted or renamed. (y/n)' 'y') -notmatch '^[yY]') {
        Stop-Setup 'The database names in .env were kept, and the server does not run with them. Change them there and run setup again.'
    }
    foreach ($name in $names.Keys) { Set-EnvValue $name $names[$name] }
    Invoke-Ingest 'check-setup', 'database'
}

function Step-Database([bool] $FirstRun) {
    Write-Step '4 of 7: MySQL'
    if ($DbHost) { Set-EnvValue 'DB_IP' $DbHost }
    if ($DbPort) { Set-EnvValue 'DB_PORT' $DbPort }
    if ($DbUser) { Set-EnvValue 'DB_USER' $DbUser }
    if (-not $FirstRun) {
        Invoke-DatabaseCheck
        if ($LASTEXITCODE -eq 0) { return }
    }
    Write-Host 'The server needs MySQL 8 (https://dev.mysql.com/downloads/installer/). Enter takes the value in [ ].'
    # Until a password was typed in, .env has the one of .env.example, which is nobody's.
    $typed = Get-EnvValue 'DB_PASSWORD'
    $hasOwn = $typed -and $typed -cne (Get-EnvValue 'DB_PASSWORD' (Join-Path $Root '.env.example'))
    for ($try = 1; $try -le 5; $try++) {
        Set-EnvValue 'DB_IP' (Read-Answer 'MySQL host' (Get-EnvValue 'DB_IP'))
        Set-EnvValue 'DB_PORT' (Read-Answer 'MySQL port' (Get-EnvValue 'DB_PORT'))
        Set-EnvValue 'DB_USER' (Read-Answer 'MySQL user' (Get-EnvValue 'DB_USER'))
        $typed = Read-Password $hasOwn
        if ($typed) {
            Protect-EnvFile
            Set-EnvValue 'DB_PASSWORD' $typed
            $hasOwn = $true
        } elseif (-not $hasOwn) {
            Write-Host 'The server needs a MySQL user with a password.' -ForegroundColor Yellow
            continue
        }
        Invoke-DatabaseCheck
        if ($LASTEXITCODE -eq 0) { return }
        if ($LASTEXITCODE -eq 3) {
            Write-Host 'Is MySQL installed and its service started (services.msc, MySQL80)?' -ForegroundColor Yellow
        }
    }
    Stop-Setup 'No connection to MySQL (see above).'
}

function Step-Client {
    Write-Step '5 of 7: the client'
    $data = ''
    if ($Client) {
        $data = Find-ClientData $Client
        if (-not $data) { Stop-Setup "There is no client at $Client (no Data folder with Resource\Exported.m2d)." }
    } else {
        $known = Get-EnvValue 'MS2_CLIENT_DATA_FOLDER'
        if ($known -and (Test-Path -LiteralPath $known)) {
            Write-Host "Client of the last run: $known"
            if ((Read-Answer 'Use it again? (y/n)' 'y') -match '^[yY]') { $data = Find-ClientData $known }
        }
        if (-not $data) {
            $picked = Select-Client
            if (-not $picked) { Stop-Setup 'No client was chosen.' }
            $data = Find-ClientData $picked
            if (-not $data) { Stop-Setup "There is no Data folder with Resource\Exported.m2d beside $picked. Choose the MapleStory2.exe of an installed client." }
        }
    }
    $missing = @($ClientFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $data $_)) })
    if ($missing.Count -gt 0) { Stop-Setup "The client's Data folder ($data) lacks $($missing -join ', '). Is the client fully installed?" }
    Set-EnvValue 'MS2_CLIENT_DATA_FOLDER' $data
    Write-Host "Client files: $data" -ForegroundColor Green

    $region = $Region
    if (-not $region) {
        $region = Read-Answer "Region of this client ($($Regions -join ', '); KR = the Korean client, NA = the global one)" (Get-EnvValue 'LOCALE')
    }
    $region = $region.ToUpperInvariant()
    if ($Regions -notcontains $region) { Stop-Setup "'$region' is not one of $($Regions -join ', ')." }
    Set-EnvValue 'LOCALE' $region
    return $data
}

function Step-Data([string] $ClientData) {
    Write-Step '6 of 7: the server''s own copy of the client files'
    $target = $DataFolder
    if (-not $target) {
        $target = Get-DefaultDataFolder
        $known = Get-EnvValue 'MS2_DATA_FOLDER'
        if ($known -and (Test-Path -LiteralPath $known) -and -not (Test-SamePath $known $ClientData)) {
            if ((Test-OwnFolder $known) -or (Test-CompleteFolder $known)) { $target = $known }
        }
        $target = (Read-Answer 'Folder for the copy' $target).Trim('"')
    }
    $target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($target)
    if (Test-SamePath $target $ClientData) {
        Stop-Setup 'The server needs a folder of its own: its data pack replaces Xml.m2d, and the client you play would no longer be the same.'
    }

    if (-not (Test-OwnFolder $target)) {
        if (-not (Test-CompleteFolder $target)) {
            Stop-Setup "$target has other files in it. This script writes only into a new or an empty folder; choose another one."
        }
        Write-Host 'The folder has every file already; nothing is copied.'
    } else {
        $playedXml = Join-Path $ClientData 'Xml.m2d'
        $sources = @($ClientFiles | Where-Object { -not (Test-Copied (Join-Path $ClientData $_) (Join-Path $target $_)) } | ForEach-Object { Join-Path $ClientData $_ })
        $need = 0
        if (@($PackFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $target $_.Name)) }).Count -gt 0) { $need = $PackBytes }
        foreach ($file in $sources) { $need += (Get-Item -LiteralPath $file -Force).Length }
        if ((Test-Path -LiteralPath $playedXml) -and -not (Test-Copied $playedXml (Get-PlayedCopy $target))) { $need += (Get-Item -LiteralPath $playedXml -Force).Length }
        $free = Get-FreeBytes $target
        if ($need -gt 0) { Write-Host ("Needs up to {0:N1} GB in {1}." -f ($need / 1GB), $target) }
        if ($free -lt $need) { Stop-Setup ("Only {0:N1} GB are free there. Make room or choose a folder on another drive." -f ($free / 1GB)) }

        try {
            $null = New-Item -ItemType Directory -Force -Path $target
        } catch {
            Stop-Setup "The folder $target cannot be made ($($_.Exception.Message)). Choose another one."
        }
        Assert-Writable $target 'Choose another folder for the copy.'
        [IO.File]::WriteAllText((Join-Path $target $Marker), "The Maple2 server's copy of client files, made by setup.ps1. The client does not use it.`r`n")
        foreach ($file in $ClientFiles) { Copy-ClientFile (Join-Path $ClientData $file) (Join-Path $target $file) }
        Save-Pack $target
    }
    Set-EnvValue 'MS2_DATA_FOLDER' $target
    Set-PlayedClient $ClientData $target
    Invoke-Ingest 'check-setup', 'data'
    if ($LASTEXITCODE -ne 0) { Stop-Setup 'The data does not fit together (see above).' }
}

# The four files of the data pack, each checked before it gets its name.
function Save-Pack([string] $Target) {
    # 5.1 offers GitHub only old TLS versions on some systems.
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    foreach ($file in $PackFiles) {
        $path = Join-Path $Target $file.Name
        if (Test-Sha256 $path $file.Sha256) { continue }
        Write-Host "  $($file.Name) (download)"
        $problem = ''
        for ($try = 1; $try -le 3; $try++) {
            try {
                # Not Invoke-WebRequest: its -OutFile takes a [ in the folder's name as a pattern.
                $web = New-Object Net.WebClient
                try { $web.DownloadFile("$PackUrl/$($file.Name)", "$path.partial") } finally { $web.Dispose() }
                $problem = ''
                if (Test-Sha256 "$path.partial" $file.Sha256) { break }
                $problem = 'the file that came is not the right one (sha256)'
            } catch {
                $problem = $_.Exception.GetBaseException().Message
            }
        }
        if ($problem) {
            Stop-Setup "$($file.Name) could not be downloaded from ${PackUrl}: $($problem.TrimEnd('.')). Run setup again, or download the four files by hand into $Target."
        }
        Move-Item -LiteralPath "$path.partial" -Destination $path -Force
    }
}

function Get-PlayedCopy([string] $Target) {
    return Join-Path (Join-Path $Target 'PlayedClient') 'Xml.m2d'
}

# MS2_PLAYED_CLIENT_XML: the data pack is made from the global client, so a server for the Korean client also reads that
# client's own Xml.m2d. MS2_PLAYED_CLIENT_EXPORTED is not needed here: the copy holds the chosen client's Exported.m2d.
function Set-PlayedClient([string] $ClientData, [string] $Target) {
    $copy = Get-PlayedCopy $Target
    $set = Get-EnvValue 'MS2_PLAYED_CLIENT_XML'
    if ($set -and -not (Test-SamePath $set $copy)) {
        Write-Host "MS2_PLAYED_CLIENT_XML is set by hand and kept: $set"
        return
    }
    $xml = Join-Path $ClientData 'Xml.m2d'
    $header = Join-Path $ClientData 'Xml.m2h'
    $packXml = $PackFiles | Where-Object { $_.Name -eq 'Xml.m2d' }
    $replaced = (Test-Path -LiteralPath (Join-Path $ClientData 'Server.m2d')) -or (Test-Sha256 $xml $packXml.Sha256)
    if ($replaced) {
        Write-Host "The client's Data folder has files of a server data pack in it (an older setup.ps1 put them there), so its Xml.m2d may no longer be the client's own. Repair or reinstall the client if it misbehaves." -ForegroundColor Yellow
    }
    $korean = (Get-EnvValue 'LOCALE') -eq 'KR'
    if ($korean -and $replaced) {
        Stop-Setup "The server needs the Korean client's own Xml.m2d and Xml.m2h. Repair the client, delete Server.m2d and Server.m2h from $ClientData and run setup again."
    }
    if ($korean) {
        if (-not (Test-Path -LiteralPath $xml) -or -not (Test-Path -LiteralPath $header)) { Stop-Setup "The client's Data folder ($ClientData) lacks Xml.m2d or Xml.m2h." }
        # A copy: the ingest cannot open the file while the client runs.
        Copy-ClientFile $xml $copy
        Copy-ClientFile $header ([IO.Path]::ChangeExtension($copy, '.m2h'))
        Set-EnvValue 'MS2_PLAYED_CLIENT_XML' $copy
    } elseif ($set) {
        Clear-EnvValue 'MS2_PLAYED_CLIENT_XML'
    }
}

function Step-Ingest {
    Write-Step '7 of 7: fill the databases (ingest)'
    Write-Host 'The tables take about 10 minutes the first time, and a later run only does what changed.'
    if (-not $NoNavmesh) {
        Write-Host 'After them come the navigation meshes of about 1,900 maps, several at a time where the memory allows it: up to some hours the first time.'
        Write-Host 'You can stop there (Ctrl+C) and run setup again later; the finished maps stay.'
    }
    $arguments = @('--run-navmesh')
    if ($NoNavmesh) { $arguments = @() }
    Invoke-Ingest $arguments
    if ($LASTEXITCODE -ne 0) { Stop-Setup 'The ingest stopped (the reason is above). Run setup again when it is fixed; it goes on with what is missing.' }
}

# What follows when the source folder has no navigation mesh at all (a ZIP or a plain clone leaves it empty); '' with some.
function Get-NavmeshWarning {
    $folder = Join-Path $Root 'Maple2.Server.Game/Navmeshes'
    $first = Get-ChildItem -LiteralPath $folder -Filter '*.navmesh' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($first) { return '' }
    return "The databases are filled, but there are no navigation meshes in $folder, so no map can be entered and the Game server will not start. " +
        'Run setup again without -NoNavmesh (it builds them, some hours), or with a git clone run "git submodule update --init". Then start the server with start.bat.'
}

# Called without taking its output: a caller that takes it would also take what dotnet prints.
function Invoke-Setup {
    $script:Failed = 1
    Write-Host '==== Maple2 server setup ====' -ForegroundColor Cyan
    Push-Location -LiteralPath $Root
    try {
        Assert-Writable $Root "Move the server's folder to one of your own, for example $env:SystemDrive\Maple2, and run setup there."
        if (Test-InOneDrive $Root) {
            Write-Host 'This folder is in OneDrive, which uploads the build and can hold its files while they are written. A folder outside it is better.' -ForegroundColor Yellow
        }
        $firstRun = -not (Test-Path -LiteralPath $EnvFile)
        Step-Dotnet
        Step-EnvFile
        Step-Build
        Step-Database $firstRun
        $clientData = Step-Client
        Step-Data $clientData
        if ($NoIngest) {
            Write-Host 'Everything is ready for the ingest, which was left out (-NoIngest).' -ForegroundColor Green
            $script:Failed = 0
            return
        }
        Step-Ingest
        Write-Host ''
        $warning = Get-NavmeshWarning
        if ($warning) {
            Write-Host $warning -ForegroundColor Yellow
        } else {
            Write-Host 'Done. Start the server with start.bat.' -ForegroundColor Green
        }
        $script:Failed = 0
    } catch [System.OperationCanceledException] {
        Write-Host ''
        Write-Host "Setup stopped: $($_.Exception.Message)" -ForegroundColor Red
    } catch {
        Write-Host ''
        Write-Host "Setup stopped: $($_.Exception.Message)" -ForegroundColor Red
        Write-Host "(setup.ps1 line $($_.InvocationInfo.ScriptLineNumber): $($_.InvocationInfo.Line.Trim()))"
    } finally {
        Pop-Location
    }
}

# Dot-sourced (". .\setup.ps1") it only defines its functions, for tests.
if ($MyInvocation.InvocationName -ne '.') {
    Invoke-Setup
    exit $script:Failed
}
