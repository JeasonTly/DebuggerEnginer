#requires -Version 5.1
param(
  [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
  [ValidateSet('win-x64')][string]$Runtime = 'win-x64',
  [switch]$SkipZip, [switch]$SkipInno, [switch]$OpenOutput
)
$ErrorActionPreference = 'Stop'
$OutputEncoding = [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$repo = Split-Path -Parent $PSScriptRoot
$outRoot = Join-Path $repo 'artifacts\publish'
$exitCode = 0
$transcribing = $false
$buildLock = $null
$logPath = $null
function Get-Sha256([string]$Path) {
  $stream = [System.IO.File]::OpenRead($Path)
  $sha = [System.Security.Cryptography.SHA256]::Create()
  try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
  finally { $stream.Dispose(); $sha.Dispose() }
}
Push-Location -LiteralPath $repo
try {
  New-Item -ItemType Directory -Force -Path $outRoot | Out-Null
  try {
    $buildLock = [System.IO.File]::Open((Join-Path $outRoot '.packaging.lock'),
      [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
  } catch { throw '已有打包任务正在运行，或输出目录不可写。请等待任务结束，或检查 artifacts\publish 的权限。' }
  [xml]$props = Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw
  $version = [string]$props.Project.PropertyGroup.Version
  if ($version -notmatch '^\d+\.\d+\.\d+(?:\.\d+)?$') { throw 'Directory.Build.props 的 Version 必须是三段或四段数字。' }
  $tag = "$version-$(Get-Date -Format 'yyyyMMdd-HHmmss-fff')"
  $appDir = Join-Path $outRoot "TestEngineer-$tag-$Runtime"
  $zipPath = Join-Path $outRoot "TestEngineer-$tag-$Runtime-portable.zip"
  $logPath = Join-Path $outRoot "Build-$tag.log"
  Start-Transcript -LiteralPath $logPath | Out-Null
  $transcribing = $true
  Write-Host "正在打包 TestEngineer $version（包含当前工作区改动）"
  Write-Host "日志：$logPath"
  $dotnet = Get-Command dotnet.exe -ErrorAction SilentlyContinue
  if (-not $dotnet) { throw '未找到 .NET SDK。请安装 .NET 10 SDK，然后重新双击打包脚本。' }
  $sdks = & $dotnet.Source --list-sdks
  if ($LASTEXITCODE -ne 0 -or -not ($sdks -match '^10\.')) { throw '未检测到 .NET 10 SDK。请安装 SDK 后重试（仅安装运行时不够）。' }
  $requiredTools = @(
    'tools\third-party\platform-tools\adb.exe',
    'tools\third-party\platform-tools\AdbWinApi.dll',
    'tools\third-party\platform-tools\AdbWinUsbApi.dll',
    'tools\third-party\sprd-fastboot\fastboot.exe',
    'tools\third-party\scrcpy-win64-v3.3.3\scrcpy-win64-v3.3.3\scrcpy.exe',
    'tools\third-party\scrcpy-win64-v3.3.3\scrcpy-win64-v3.3.3\adb.exe',
    'tools\device-helper\device-helper.jar',
    'tools\device-agent\te-agent.apk'
  )
  foreach ($relative in $requiredTools) {
    if (-not (Test-Path -LiteralPath (Join-Path $repo $relative) -PathType Leaf)) { throw "随包工具缺失：$relative。请恢复该文件后重试。" }
  }
  $iscc = $null
  if (-not $SkipInno) {
    $compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($compiler) { $iscc = $compiler.Source }
    foreach ($programRoot in @(${env:ProgramFiles(x86)}, $env:ProgramFiles, $env:LOCALAPPDATA)) {
      if ($iscc -or -not $programRoot) { continue }
      foreach ($folder in @('Inno Setup 6', 'Programs\Inno Setup 6')) {
        $candidate = Join-Path $programRoot "$folder\ISCC.exe"
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $iscc = $candidate; break }
      }
    }
    if (-not $iscc) { Write-Warning '未找到 Inno Setup 6，本次生成便携包。需要安装程序时，请安装 Inno Setup 6 后重新打包。' }
  }
  if (Test-Path -LiteralPath $appDir) { throw "输出目录已存在：$appDir。请重新运行生成新文件名。" }
  Write-Host "[1/3] 编译并发布到 $appDir"
  & $dotnet.Source publish (Join-Path $repo 'src\TestEngineer.Desktop\TestEngineer.Desktop.csproj') `
    -c $Configuration -r $Runtime --self-contained true `
    -p:PublishSingleFile=false -p:IncludeNativeLibrariesForSelfExtract=true -o $appDir | Out-Host
  if ($LASTEXITCODE -ne 0) { throw '编译或发布失败。请查看上面的错误或日志，修复后重试；未生成本次安装包。' }
  foreach ($relative in (@('TestEngineer.exe','TestEngineer.dll','TestEngineer.Core.dll') + $requiredTools)) {
    if (-not (Test-Path -LiteralPath (Join-Path $appDir $relative) -PathType Leaf)) { throw "发布文件缺失：$relative" }
  }
  if (Test-Path -LiteralPath (Join-Path $appDir 'Data')) { throw '发布目录出现用户 Data 数据，已停止打包。' }
  Set-Content -LiteralPath (Join-Path $appDir 'portable.flag') -Value 'portable' -Encoding UTF8
  $commit = $null
  $dirty = $null
  if (Get-Command git.exe -ErrorAction SilentlyContinue) {
    try {
      $commit = git rev-parse HEAD 2>$null
      if ($LASTEXITCODE -eq 0) { $dirty = [bool](git status --porcelain --untracked-files=normal -- src tests tools scripts installer Directory.Build.props) }
    } catch { $commit = $null }
  }
  [ordered]@{ version=$version; build=$tag; createdAt=(Get-Date -Format o); runtime=$Runtime;
    commit=$commit; includesUncommittedChanges=$dirty } | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $appDir 'BUILD-INFO.json') -Encoding UTF8
  $artifacts = @()
  if (-not $SkipZip) {
    Write-Host '[2/3] 生成便携 ZIP'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($appDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
      foreach ($relative in @('TestEngineer.dll','portable.flag','BUILD-INFO.json')) {
        if (-not $archive.GetEntry($relative)) { throw "ZIP 缺少文件：$relative" }
      }
      $stream = $archive.GetEntry('TestEngineer.dll').Open()
      $sha = [System.Security.Cryptography.SHA256]::Create()
      try { $hash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
      finally { $stream.Dispose(); $sha.Dispose() }
      if ($hash -ne (Get-Sha256 (Join-Path $appDir 'TestEngineer.dll'))) { throw 'ZIP 内程序校验失败。' }
    } finally { $archive.Dispose() }
    $artifacts += $zipPath
  }
  $setupPath = $null
  if ($iscc) {
    Write-Host '[3/3] 生成安装程序'
    & $iscc /Q "/DMyAppSource=$appDir" "/DMyAppVersion=$version" "/O$outRoot" "/FTestEngineer-Setup-$tag" (Join-Path $repo 'installer\TestEngineer.iss') | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup 编译失败。请查看日志中的错误；已生成的便携 ZIP 会保留。' }
    $setupPath = Join-Path $outRoot "TestEngineer-Setup-$tag.exe"
    if (-not (Test-Path -LiteralPath $setupPath -PathType Leaf)) { throw '编译器未生成预期的安装程序。' }
    $artifacts += $setupPath
  }
  if ($artifacts.Count -gt 0) {
    $artifacts | ForEach-Object {
      "$(Get-Sha256 $_)  $([System.IO.Path]::GetFileName($_))"
    } | Set-Content -LiteralPath (Join-Path $outRoot "SHA256-$tag.txt") -Encoding UTF8
  }
  Write-Host ''
  Write-Host '打包完成。旧版本文件已保留。' -ForegroundColor Green
  Write-Host "程序目录：$appDir"
  foreach ($artifact in $artifacts) { Write-Host "产物：$artifact" }
  if (-not $setupPath) { Write-Host '本次未生成安装程序。' }
  if ($OpenOutput) { Start-Process -FilePath explorer.exe -ArgumentList ('"' + $outRoot + '"') }
} catch {
  $exitCode = 1
  Write-Host ''
  Write-Host "打包失败：$($_.Exception.Message)" -ForegroundColor Red
  if ($logPath) { Write-Host "日志：$logPath" }
} finally {
  if ($transcribing) { Stop-Transcript | Out-Null }
  if ($buildLock) { $buildLock.Dispose() }
  Pop-Location
}
exit $exitCode
