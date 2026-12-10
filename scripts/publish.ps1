# Builds the single-file release exe and zips it into dist\.
# Usage:  .\scripts\publish.ps1            (version read from the csproj)
#         .\scripts\publish.ps1 -Version 0.2.0
param([string]$Version)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root 'src\Crosstalk\Crosstalk.csproj'
if (-not $Version) {
    $Version = ([xml](Get-Content $proj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
$out = Join-Path $root "dist\publish"
$zip = Join-Path $root "dist\Crosstalk-v$Version-win-x64.zip"

Write-Host "Publishing Crosstalk v$Version (win-x64, self-contained, single file)"
dotnet test (Join-Path $root 'Crosstalk.sln') -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "tests failed" }
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish $proj -c Release -o $out --nologo -v q -p:Version=$Version
if ($LASTEXITCODE -ne 0) { throw "publish failed" }

# Only the exe is needed; drop debug leftovers.
Get-ChildItem $out -Exclude 'Crosstalk.exe' | Remove-Item -Recurse -Force
Copy-Item (Join-Path $root 'README.md') $out
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
[IO.File]::WriteAllText("$zip.sha256", "$hash  $(Split-Path $zip -Leaf)`n", [Text.Encoding]::ASCII)
$size = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "Done: $zip ($size MB)"
