# SPDX-FileCopyrightText: 2026 StudyOS contributors
# SPDX-License-Identifier: AGPL-3.0-only
#
# D4 Android-side test + compile check. Pure-Java classes need only JDK 17; the WebView bridge
# is additionally compile-checked against the local Android SDK + androidx.webkit when those
# artifacts are present (skipped with a message otherwise, never fatal).
#
#   pwsh -File android/core-only-d4/run-tests.ps1
param(
    [string]$JavaHome = '',
    [string]$AndroidSdk = ''
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$jdkCandidates = @($JavaHome, $env:JAVA_HOME,
    'C:/Program Files/Android/Android Studio/jbr', 'C:/Program Files/Java/jdk-17')
$jdk = $jdkCandidates | Where-Object { $_ -and (Test-Path (Join-Path $_ 'bin/javac.exe')) } | Select-Object -First 1
if (-not $jdk) { throw 'JDK 17 not found (pass -JavaHome).' }
$javac = Join-Path $jdk 'bin/javac.exe'
$java = Join-Path $jdk 'bin/java.exe'

$work = Join-Path ([IO.Path]::GetTempPath()) ('d4-java-' + [Guid]::NewGuid().ToString('N'))
$out = Join-Path $work 'out'
New-Item -ItemType Directory -Path $out -Force | Out-Null
try {
    $pure = @(Get-ChildItem (Join-Path $here 'src') -Recurse -Filter '*.java' |
        Where-Object { $_.Name -ne 'ReminderWebBridge.java' } | ForEach-Object FullName)
    $tests = @(Get-ChildItem (Join-Path $here 'test') -Recurse -Filter '*.java' | ForEach-Object FullName)
    & $javac -encoding UTF-8 -Xlint:all -d $out @pure @tests
    if ($LASTEXITCODE -ne 0) { throw 'pure-Java compile failed' }
    & $java -cp $out 'io.studyos.app.reminders.sync.ReminderSyncD4Tests'
    if ($LASTEXITCODE -ne 0) { throw 'D4 Java tests failed' }

    # --- optional: compile the Android-only WebView bridge -------------------------------
    $sdkCandidates = @($AndroidSdk, $env:ANDROID_HOME, $env:ANDROID_SDK_ROOT)
    $androidJar = $null
    foreach ($sdk in $sdkCandidates) {
        if (-not $sdk) { continue }
        $platforms = Join-Path $sdk 'platforms'
        if (Test-Path $platforms) {
            $jar = Get-ChildItem $platforms -Directory | Sort-Object Name -Descending |
                ForEach-Object { Join-Path $_.FullName 'android.jar' } |
                Where-Object { Test-Path $_ } | Select-Object -First 1
            if ($jar) { $androidJar = $jar; break }
        }
    }
    $gradleHomes = @($env:GRADLE_USER_HOME, (Join-Path $HOME '.gradle')) |
        Where-Object { $_ -and (Test-Path $_) }
    $annotation = $null
    $webkitAar = $null
    foreach ($gh in $gradleHomes) {
        $modules = Join-Path $gh 'caches/modules-2/files-2.1'
        if (-not (Test-Path $modules)) { continue }
        if (-not $annotation) {
            $annotation = Get-ChildItem (Join-Path $modules 'androidx.annotation') -Recurse -File -Filter 'annotation-jvm-*.jar' -ErrorAction SilentlyContinue |
                Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
        }
        if (-not $webkitAar) {
            $webkitAar = Get-ChildItem (Join-Path $modules 'androidx.webkit') -Recurse -File -Filter 'webkit-*.aar' -ErrorAction SilentlyContinue |
                Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
        }
    }
    if ($androidJar -and $annotation -and $webkitAar) {
        $webkitDir = Join-Path $work 'webkit'
        New-Item -ItemType Directory -Path $webkitDir -Force | Out-Null
        Copy-Item $webkitAar (Join-Path $webkitDir 'webkit.zip')
        Expand-Archive (Join-Path $webkitDir 'webkit.zip') -DestinationPath $webkitDir -Force
        $webkitClasses = Join-Path $webkitDir 'classes'
        Copy-Item (Join-Path $webkitDir 'classes.jar') (Join-Path $webkitDir 'classes.zip')
        Expand-Archive (Join-Path $webkitDir 'classes.zip') -DestinationPath $webkitClasses -Force
        $out2 = Join-Path $work 'out-android'
        New-Item -ItemType Directory -Path $out2 -Force | Out-Null
        $all = @(Get-ChildItem (Join-Path $here 'src') -Recurse -Filter '*.java' | ForEach-Object FullName)
        $cp = "$androidJar;$webkitClasses;$annotation"
        & $javac -encoding UTF-8 -nowarn -d $out2 -cp $cp @all
        if ($LASTEXITCODE -ne 0) { throw 'Android bridge compile-check failed' }
        Write-Host 'D4 ANDROID BRIDGE COMPILE-CHECK PASSED (vs android.jar + androidx.webkit 1.12.1)'
    } else {
        Write-Host 'D4 ANDROID BRIDGE COMPILE-CHECK SKIPPED (android.jar / androidx.webkit / androidx.annotation not found)'
    }
    Write-Host 'D4 JAVA CHECKS PASSED'
} finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
