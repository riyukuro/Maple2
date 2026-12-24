# Waits until the World server takes connections: Login, Web and Game need it, and a Game server gives up after about
# 15 seconds without it. Used by start.bat and dev.bat. Exit code 1 when it does not come up.
param([int] $Seconds = 180)

$address = [Net.IPAddress]::Loopback
$bind = ''
$port = 21001
$envFile = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) '.env'
if (Test-Path -LiteralPath $envFile) {
    foreach ($line in [IO.File]::ReadAllLines($envFile)) {
        if ($line -match '^\s*GRPC_WORLD_PORT\s*=\s*[''"]?(\d+)') { $port = [int] $Matches[1] }
        if ($line -match '^\s*GRPC_BIND_IP\s*=\s*[''"]?([0-9a-fA-F.:]+)') { $bind = $Matches[1] }
    }
}

# World listens at GRPC_BIND_IP alone when that is an address; at 0.0.0.0 or :: (every address) also at this computer's own.
$parsed = $null
if ([Net.IPAddress]::TryParse($bind, [ref] $parsed) -and $parsed -ne [Net.IPAddress]::Any -and $parsed -ne [Net.IPAddress]::IPv6Any) { $address = $parsed }

Write-Host "Waiting for the World server ($address, port $port)..."
$until = (Get-Date).AddSeconds($Seconds)
while ((Get-Date) -lt $until) {
    $client = New-Object Net.Sockets.TcpClient ($address.AddressFamily)
    try {
        $client.Connect($address, $port)
        exit 0
    } catch {
        Start-Sleep -Milliseconds 500
    } finally {
        $client.Close()
    }
}
Write-Host 'The World server did not start. Its window says why.' -ForegroundColor Red
exit 1
