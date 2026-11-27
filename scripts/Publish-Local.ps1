param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$RuntimeIdentifier = "win-x64",
    [switch]$SelfContained,
    [switch]$NoInstall,
    [string]$DotnetPath = "dotnet"
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new()

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot "src\CodexModeSwitcher\CodexModeSwitcher.csproj"
$outDir = Join-Path $repoRoot ("artifacts\" + $RuntimeIdentifier)
$installDir = Join-Path $env:LOCALAPPDATA "Programs\CodexModeSwitcher"

if (Test-Path -LiteralPath $outDir) {
    Remove-Item -LiteralPath $outDir -Recurse -Force
}

$sc = if ($SelfContained) { "true" } else { "false" }
$localNuget = Join-Path $env:USERPROFILE ".nuget\packages"
& $DotnetPath publish $project -c Release -r $RuntimeIdentifier --self-contained $sc -o $outDir `
    --source $localNuget `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=$sc `
    -p:EnableCompressionInSingleFile=$sc `
    -p:DebugType=None `
    -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw "发布构建失败。" }

$exe = Join-Path $outDir "CodexModeSwitcher.exe"
$size = (Get-Item -LiteralPath $exe).Length
Write-Host "已生成：$exe ($size bytes)"

if ($NoInstall) { return }

# Stop any running instance and wait for Windows to release the single-file handle.
Get-Process -Name "CodexModeSwitcher" -ErrorAction SilentlyContinue | ForEach-Object {
    try { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue } catch {}
}
Wait-Process -Name "CodexModeSwitcher" -Timeout 5 -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
$destExe = Join-Path $installDir "CodexModeSwitcher.exe"
for ($attempt = 1; $attempt -le 5; $attempt++) {
    try {
        Copy-Item -LiteralPath $exe -Destination $destExe -Force
        break
    } catch {
        if ($attempt -eq 5) { throw }
        Start-Sleep -Milliseconds 400
    }
}
Write-Host "已安装：$destExe"
