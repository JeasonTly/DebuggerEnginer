# 构建手机端测试 APK（TestEngineer Agent），产物复制为 tools/device-agent/te-agent.apk。
# 依赖：JDK 17+（或 Android Studio 自带的 JBR）、Android SDK（platforms;android-36、build-tools）。
# 签名：tools/device-agent/signing/keystore.properties + 对应的 keystore 文件（随仓库提交，任何电脑构建出的 APK 都能覆盖安装）。
param(
    [string]$AndroidSdk = $(if ($env:ANDROID_SDK_ROOT) { $env:ANDROID_SDK_ROOT } elseif ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { "F:\AndroidSdk" }),
    [switch]$Debug,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

function Get-JavaMajor([string]$javaExe) {
    # java -version 写到 stderr；Windows PowerShell 5.1 在 Stop 模式下会把重定向的 stderr 当作终止错误，这里临时放宽。
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { $out = & $javaExe -version 2>&1 | Select-Object -First 1 } finally { $ErrorActionPreference = $prev }
    if ("$out" -match 'version "(\d+)(\.(\d+))?') {
        $major = [int]$Matches[1]
        if ($major -eq 1) { $major = [int]$Matches[3] }
        return $major
    }
    return 0
}

function Find-Jdk17 {
    $candidates = @()
    if ($env:JAVA_HOME) { $candidates += $env:JAVA_HOME }
    $candidates += @(
        "$env:ProgramFiles\Android\Android Studio\jbr",
        "$env:LOCALAPPDATA\Programs\Android Studio\jbr"
    )
    foreach ($base in @("$env:ProgramFiles\Eclipse Adoptium", "$env:ProgramFiles\Java", "$env:ProgramFiles\Microsoft", "$env:ProgramFiles\Zulu", "$env:ProgramFiles\BellSoft")) {
        if (Test-Path $base) {
            $candidates += Get-ChildItem $base -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending | ForEach-Object { $_.FullName }
        }
    }
    foreach ($c in $candidates) {
        $java = Join-Path $c "bin\java.exe"
        if ((Test-Path $java) -and (Get-JavaMajor $java) -ge 17) { return $c }
    }
    return $null
}

$jdk = Find-Jdk17
if (-not $jdk) {
    throw "未找到 JDK 17 或更高版本。Android Gradle Plugin 9.x 需要 JDK 17+：请安装 Temurin 17（https://adoptium.net）或 Android Studio，或者把 JAVA_HOME 指向 JDK 17。"
}
$env:JAVA_HOME = $jdk
Write-Host "JDK：$jdk"

if (-not (Test-Path (Join-Path $AndroidSdk "platforms"))) {
    throw "未找到 Android SDK：$AndroidSdk。请设置 ANDROID_SDK_ROOT，或用 -AndroidSdk 指定。需要 platforms;android-36 和 build-tools。"
}
if (-not (Test-Path (Join-Path $AndroidSdk "platforms\android-36"))) {
    throw "Android SDK 缺少 platforms\android-36，请用 sdkmanager 安装：sdkmanager ""platforms;android-36"""
}
# local.properties 只在本机使用，不提交。
$sdkPath = $AndroidSdk.Replace('\', '/').Replace(':', '\:')
Set-Content -Path (Join-Path $root "local.properties") -Value "sdk.dir=$sdkPath" -Encoding ascii
Write-Host "Android SDK：$AndroidSdk"

$props = Join-Path $root "signing\keystore.properties"
if (-not $Debug) {
    if (-not (Test-Path $props)) {
        throw "缺少签名配置 signing\keystore.properties。固定签名才能让不同电脑构建的 APK 互相覆盖安装，见 signing\README.md。"
    }
    $storeFile = (Get-Content $props | Where-Object { $_ -match '^\s*storeFile\s*=' }) -replace '^\s*storeFile\s*=\s*', ''
    if (-not $storeFile -or -not (Test-Path (Join-Path $root "signing\$storeFile"))) {
        throw "signing\keystore.properties 里的 storeFile 指向的文件不存在：signing\$storeFile"
    }
}

$gradlew = Join-Path $root "gradlew.bat"
$tasks = @()
if (-not $SkipTests) { $tasks += "testDebugUnitTest"; $tasks += "lintDebug" }
$tasks += $(if ($Debug) { "assembleDebug" } else { "assembleRelease" })

Push-Location $root
try {
    & $gradlew @tasks --console=plain
    if ($LASTEXITCODE -ne 0) { throw "Gradle 构建失败（第一次构建需要联网下载依赖）。" }
}
finally {
    Pop-Location
}

$variant = if ($Debug) { "debug" } else { "release" }
$apk = Get-ChildItem (Join-Path $root "app\build\outputs\apk\$variant") -Filter *.apk | Where-Object { $_.Name -notmatch 'unsigned' } | Select-Object -First 1
if (-not $apk) { throw "没有找到已签名的 $variant APK。" }
$dest = Join-Path $root $(if ($Debug) { "te-agent-debug.apk" } else { "te-agent.apk" })
Copy-Item $apk.FullName $dest -Force
Write-Host "OK: $dest ($([math]::Round((Get-Item $dest).Length / 1KB, 1)) KB)"
