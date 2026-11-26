param(
    [string]$DevEco = 'D:\05_work\DevEco Studio',
    [string]$StagingRoot = [IO.Path]::GetTempPath(),
    [switch]$EmulatorFixture,
    [switch]$FloatingBall
)
$ErrorActionPreference = 'Stop'
$node = Join-Path $DevEco 'tools\node\node.exe'
$hvigor = Join-Path $DevEco 'tools\hvigor\bin\hvigorw.js'
if (!(Test-Path -LiteralPath $node) -or !(Test-Path -LiteralPath $hvigor)) {
    throw 'Specify the DevEco Studio installation directory with -DevEco.'
}
$parent = (Resolve-Path -LiteralPath $StagingRoot).Path
if ($parent -notmatch '^[a-zA-Z]:[\\a-zA-Z0-9 ._()@-]+$') {
    throw 'Specify an existing ASCII directory with -StagingRoot for Hvigor.'
}
$stage = Join-Path $parent ('AgentDictation-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $stage
$oldPath, $oldSdk, $oldJava = $env:PATH, $env:DEVECO_SDK_HOME, $env:JAVA_HOME
Push-Location -LiteralPath $stage
try {
    foreach ($item in 'AppScope','hvigor','build-profile.json5','hvigorfile.ts','oh-package.json5') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $item) -Destination $stage -Recurse
    }
    $entry = New-Item -ItemType Directory -Path (Join-Path $stage 'entry')
    foreach ($item in 'src','build-profile.json5','hvigorfile.ts','oh-package.json5') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "entry\$item") -Destination $entry.FullName -Recurse
    }
    $manifestPath = Join-Path $entry.FullName 'src\main\module.json5'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $ballPermissions = @('ohos.permission.USE_FLOAT_BALL', 'ohos.permission.KEEP_BACKGROUND_RUNNING')
    $entryAbility = $manifest.module.abilities | Where-Object { $_.name -eq 'EntryAbility' } | Select-Object -First 1
    $hasBallPermissions = $manifest.module.requestPermissions.name | Where-Object { $_ -in $ballPermissions }
    if ($FloatingBall -or $hasBallPermissions -or 'audioRecording' -in $entryAbility.backgroundModes) {
        $permissions = @($manifest.module.requestPermissions | Where-Object { $_.name -notin $ballPermissions })
        $modes = @($entryAbility.backgroundModes | Where-Object { $_ -and $_ -ne 'audioRecording' })
        if ($FloatingBall) {
            foreach ($name in $ballPermissions) { $permissions += [pscustomobject]@{ name = $name } }
            $modes += 'audioRecording'
        }
        $manifest.module.requestPermissions = $permissions
        if ($modes.Count -gt 0) {
            $entryAbility | Add-Member -MemberType NoteProperty -Name backgroundModes -Value $modes -Force
        } else {
            $entryAbility.PSObject.Properties.Remove('backgroundModes')
        }
        [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 32))
    }
    if ($EmulatorFixture) {
        $fixture = Join-Path (Split-Path $PSScriptRoot) 'tools\fixture\PcDictation.ets'
        Copy-Item -LiteralPath $fixture -Destination (Join-Path $entry.FullName 'src\main\ets\service\PcDictation.ets') -Force
        $appText = Join-Path $stage 'AppScope\resources\base\element\string.json'
        $labels = Get-Content -LiteralPath $appText -Raw -Encoding UTF8 | ConvertFrom-Json
        $labels.string[0].value = '语音投递 · 音频测试'
        [IO.File]::WriteAllText($appText, ($labels | ConvertTo-Json -Depth 6))
    }
    $env:PATH = "$(Join-Path $DevEco 'tools\node');$(Join-Path $DevEco 'tools\ohpm\bin');$oldPath"
    $env:DEVECO_SDK_HOME = Join-Path $DevEco 'sdk'
    $env:JAVA_HOME = Join-Path $DevEco 'jbr'
    & $node $hvigor --mode module -p product=default assembleHap --no-daemon
    if ($LASTEXITCODE -ne 0) { throw "Hvigor failed ($LASTEXITCODE)." }
    $dist = New-Item -Force -ItemType Directory -Path (Join-Path (Split-Path $PSScriptRoot) 'dist')
    $outputs = Join-Path $stage 'entry\build\default\outputs\default'
    $variant = if (Test-Path -LiteralPath (Join-Path $outputs 'entry-default-signed.hap')) { 'signed' } else { 'unsigned' }
    $flavor = ''
    if ($FloatingBall) { $flavor += 'floating-ball-' }
    if ($EmulatorFixture) { $flavor += 'emulator-fixture-' }
    $appConfig = Get-Content -LiteralPath (Join-Path $stage 'AppScope\app.json5') -Raw -Encoding UTF8 | ConvertFrom-Json
    $hap = Join-Path $dist.FullName "AgentDictation-$($appConfig.app.versionName)-$flavor$variant.hap"
    Copy-Item -LiteralPath (Join-Path $outputs "entry-default-$variant.hap") -Destination $hap
    Write-Output $hap
} finally {
    Pop-Location
    $env:PATH, $env:DEVECO_SDK_HOME, $env:JAVA_HOME = $oldPath, $oldSdk, $oldJava
    $owned = Get-Item -LiteralPath $stage
    if (!$owned.LinkType -and $owned.Parent.FullName -eq $parent.TrimEnd('\') -and $owned.Name -match '^AgentDictation-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $owned.FullName -Recurse -Force
    }
}
