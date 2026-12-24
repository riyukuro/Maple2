# Waits until the World server takes connections: Login, Web and Game need it, and a Game server gives up after about
# 15 seconds without it. Used by start.bat and dev.bat. Exit code 1 when it does not come up.
param([int] $Seconds = 180)

$port = 21001
$envFile = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) '.env'
if (Test-Path -LiteralPath $envFile) {
    foreach ($line in [IO.File]::ReadAllLines($envFile)) {
        if ($line -match '^\s*GRPC_WORLD_PORT\s*=\s*[''"]?(\d+)') { $port = [int] $Matches[1] }
    }
}

Write-Host "Waiting for the World server (port $port)..."
$until = (Get-Date).AddSeconds($Seconds)
while ((Get-Date) -lt $until) {
    $client = New-Object Net.Sockets.TcpClient
    try {
        $client.Connect('127.0.0.1', $port)
        exit 0
    } catch {
        Start-Sleep -Milliseconds 500
    } finally {
        $client.Close()
    }
}
Write-Host 'The World server did not start. Its window says why.' -ForegroundColor Red
exit 1
