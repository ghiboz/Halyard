# Tries a real update on this PC: publishes the sample as 1.0.0 (the installed app) and as 2.0.0
# (on the "website", the server folder), then starts 1.0.0. Run it again to start from scratch.
$ErrorActionPreference = 'Stop'

$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$app = Join-Path $root 'artifacts\try-update'
$server = Join-Path $app 'server'

if (Test-Path $app) { Remove-Item $app -Recurse -Force } # fails if the sample is still open: close it

function Publish-Sample([string]$version, [string]$folder) {
    Write-Host "Publishing $version..."
    dotnet publish (Join-Path $PSScriptRoot 'Halyard.WpfSample.csproj') -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true -p:DebugType=none "-p:Version=$version" -o $folder -v quiet --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($version)" }
}

Publish-Sample '1.0.0' $app
Publish-Sample '2.0.0' $server

$sha = (Get-FileHash (Join-Path $server 'WpfSample.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
$json = @"
{
  "version": "1.0.0",
  "url": "WpfSample.exe",
  "sha256": "$sha",
  "notes": "- Change the version above to 2.0.0 and save"
}
"@
[System.IO.File]::WriteAllText((Join-Path $server 'update.json'), $json)

Write-Host ''
Write-Host 'Version 1.0.0 is starting. In its window press "Edit update.json", write 2.0.0 and save.'
Start-Process (Join-Path $app 'WpfSample.exe')
