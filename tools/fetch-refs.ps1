$ErrorActionPreference = 'Stop'

$AsfVersion = '7.0.0.11'
$Root = Split-Path -Parent $PSScriptRoot
$RefDir = Join-Path $Root 'ref'
$Temp = Join-Path ([System.IO.Path]::GetTempPath()) "asf-generic-$AsfVersion.zip"

New-Item -ItemType Directory -Force -Path $RefDir | Out-Null

$Uri = "https://github.com/JustArchiNET/ArchiSteamFarm/releases/download/$AsfVersion/ASF-generic.zip"
Invoke-WebRequest -Uri $Uri -OutFile $Temp

$ExtractDir = Join-Path ([System.IO.Path]::GetTempPath()) "asf-generic-$AsfVersion-extract"
if (Test-Path $ExtractDir) {
	Remove-Item -Recurse -Force $ExtractDir
}

Expand-Archive -Path $Temp -DestinationPath $ExtractDir
Copy-Item (Join-Path $ExtractDir 'ArchiSteamFarm.dll') (Join-Path $RefDir 'ArchiSteamFarm.dll') -Force
Copy-Item (Join-Path $ExtractDir 'SteamKit2.dll') (Join-Path $RefDir 'SteamKit2.dll') -Force
Remove-Item $Temp -Force
Remove-Item -Recurse -Force $ExtractDir

Write-Host "Fetched ASF $AsfVersion compile references into $RefDir"
