param(
    [Parameter(Mandatory=$true)][string]$GameRoot,
    [string]$Godot = "godot",
    [string]$OutputDirectory
)
$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $Root "dist/sts2_lan_connect" }
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$OutputDirectory = (Resolve-Path $OutputDirectory).Path
Push-Location $Root
try {
    dotnet build sts2-lan-connect/sts2_lan_connect.csproj -c Release "-p:Sts2Root=$GameRoot" "-p:Sts2ModsDir=$OutputDirectory" "-p:PathMap=$Root=/_/src"
    if ($LASTEXITCODE -ne 0) { throw "Mod compilation failed." }
    & $Godot --headless --path (Join-Path $Root "sts2-lan-connect") --script res://tools/build_pck.gd
    if ($LASTEXITCODE -ne 0) { throw "Godot packaging failed." }
    Copy-Item sts2-lan-connect/sts2_lan_connect.json, sts2-lan-connect/build/sts2_lan_connect.pck -Destination $OutputDirectory
} finally { Pop-Location }
