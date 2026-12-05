$ErrorActionPreference = 'Stop'

$AsfVersion = '7.0.0.11'
$Root = Split-Path -Parent $PSScriptRoot
$RefDir = Join-Path $Root 'ref'
$Temp = Join-Path ([System.IO.Path]::GetTempPath()) "asf-generic-$AsfVersion.zip"

New-Item -ItemType Directory -Force -Path $RefDir | Out-Null

$Uri = "https://github.com/JustArchiNET/ArchiSteamFarm/releases/download/$AsfVersion/ASF-generic.zip"
Invoke-WebRequest -Uri $Uri -OutFile $Temp

$sumsUri = "https://github.com/JustArchiNET/ArchiSteamFarm/releases/download/$AsfVersion/SHA512SUMS"
$sumsResponse = Invoke-WebRequest -Uri $sumsUri
$sumsText = if ($sumsResponse.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($sumsResponse.Content) } else { [string]$sumsResponse.Content }
$expected = ($sumsText -split '\r?\n' | Where-Object { $_ -match 'ASF-generic\.zip\s*$' } | ForEach-Object { ($_ -split '\s+')[0].ToUpperInvariant() } | Select-Object -First 1)

if ([string]::IsNullOrEmpty($expected)) {
	throw "Could not find the ASF-generic.zip checksum in $sumsUri"
}

$actual = (Get-FileHash -Path $Temp -Algorithm SHA512).Hash.ToUpperInvariant()
if ($actual -ne $expected) {
	Remove-Item $Temp -Force
	throw "ASF-generic.zip checksum mismatch: expected $expected, got $actual"
}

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
