# Publishes Client and Support as single-file, self-contained win-x64 executables into dist/.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory -Path $dist | Out-Null

foreach ($app in 'Client', 'Support') {
    dotnet publish (Join-Path $root "src/$app/$app.csproj") -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o (Join-Path $dist $app)
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $app" }
    Copy-Item (Join-Path $dist "$app/$app.exe") (Join-Path $dist "$app.exe")
    Remove-Item -Recurse -Force (Join-Path $dist $app)
}

Get-ChildItem $dist | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
