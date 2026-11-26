<#
.SYNOPSIS
Stages one spoken prompt for the HarmonyOS emulator acceptance build.
.EXAMPLE
.\tools\emulator-audio.ps1 -Wav .\spoken-prompt.wav
.EXAMPLE
.\tools\emulator-audio.ps1 -RecordSeconds 5 -DeviceName 'Microphone (USB Audio Device)'
#>
[CmdletBinding(DefaultParameterSetName = 'Wav')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Wav')][string] $Wav,
    [Parameter(Mandatory, ParameterSetName = 'Record')][ValidateRange(1, 60)][int] $RecordSeconds,
    [Parameter(ParameterSetName = 'Record')][string] $DeviceName,
    [string] $Target,
    [string] $HdcPath
)

$ErrorActionPreference = 'Stop'
$bundle = 'com.yuyin.agentdictation'
$appCache = 'data/storage/el2/base/cache'
$stage = '/data/local/tmp/agent-dictation-fixture.pcm'
$maxAudioBytes = 1920000

function Invoke-HdcCommand([string[]] $Arguments) {
    $result = (& $HdcPath @Arguments 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $result -match '(?im)^\[(Fail|Error)\]') {
        throw "HDC failed: $result"
    }
    $result
}

function Read-WaveData([string] $Path) {
    $stream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $Path).ProviderPath)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        $ascii = [Text.Encoding]::ASCII
        if ($ascii.GetString($reader.ReadBytes(4)) -ne 'RIFF') { throw 'Expected a little-endian RIFF WAV file.' }
        $end = 8L + $reader.ReadUInt32()
        if ($end -gt $stream.Length -or $ascii.GetString($reader.ReadBytes(4)) -ne 'WAVE') { throw 'Invalid RIFF WAV.' }
        $formatOk = $false
        $pcm = $null
        while ($stream.Position + 8 -le $end) {
            $name = $ascii.GetString($reader.ReadBytes(4))
            $length = [long]$reader.ReadUInt32()
            $next = $stream.Position + $length + ($length % 2)
            if ($next -gt $end) { throw "Truncated WAV chunk: $name" }
            if ($name -ceq 'fmt ') {
                if ($length -lt 16) { throw 'Invalid WAV format chunk.' }
                $format = $reader.ReadUInt16()
                $channels = $reader.ReadUInt16()
                $rate = $reader.ReadUInt32()
                $byteRate = $reader.ReadUInt32()
                $align = $reader.ReadUInt16()
                $bits = $reader.ReadUInt16()
                $formatOk = $format -eq 1 -and $channels -eq 1 -and $rate -eq 16000 -and $bits -eq 16 -and $align -eq 2 -and $byteRate -eq 32000
            } elseif ($name -ceq 'data') {
                if ($null -ne $pcm -or $length -lt 2 -or $length -gt $maxAudioBytes -or $length % 2 -ne 0) {
                    throw 'Expected a single non-empty PCM data chunk, maximum 60 seconds.'
                }
                $pcm = $reader.ReadBytes([int]$length)
            }
            $stream.Position = $next
        }
        if (!$formatOk -or $null -eq $pcm) { throw 'Required WAV format: 16000 Hz mono, signed 16-bit PCM.' }
        return ,$pcm
    } finally { $reader.Dispose() }
}

function Record-Pcm([string] $Destination) {
    $ffmpeg = (Get-Command ffmpeg.exe -CommandType Application -ErrorAction Stop).Source
    if (!$DeviceName) {
        # Device enumeration opens no capture stream. FFmpeg returns 1 after listing devices.
        $probe = [Diagnostics.ProcessStartInfo]::new($ffmpeg, '-nostdin -hide_banner -list_devices true -f dshow -i dummy')
        $probe.UseShellExecute = $false
        $probe.CreateNoWindow = $true
        $probe.RedirectStandardError = $true
        $probe.StandardErrorEncoding = [Text.Encoding]::UTF8
        $enumeration = [Diagnostics.Process]::Start($probe)
        try {
            $listing = $enumeration.StandardError.ReadToEndAsync()
            if (!$enumeration.WaitForExit(8000)) { $enumeration.Kill(); throw 'DirectShow device discovery timed out.' }
            $names = @([regex]::Matches($listing.Result, '(?m)"([^"\r\n]+)"\s+\(audio\)') | ForEach-Object { $_.Groups[1].Value })
            if ($names.Count -eq 0) { throw 'No DirectShow audio device found. Specify -DeviceName or use -Wav.' }
            $physical = @($names | Where-Object { $_ -match '(?i)microphone|headset|\u9ea6\u514b\u98ce|\u8bdd\u7b52' })
            if ($physical.Count -gt 0) { $DeviceName = $physical[0] }
            elseif ($names.Count -eq 1) { $DeviceName = $names[0] }
            else { throw ("Select a capture source with -DeviceName: " + ($names -join ', ')) }
        } finally { $enumeration.Dispose() }
    }
    # Windows command-line quoting. No shell is involved, including for a custom device name.
    $argsList = @('-nostdin', '-hide_banner', '-loglevel', 'error', '-f', 'dshow', '-t', "$RecordSeconds", '-i', "audio=$DeviceName",
        '-t', "$RecordSeconds", '-ac', '1', '-ar', '16000', '-c:a', 'pcm_s16le', '-f', 's16le', '-y', $Destination)
    $line = (($argsList | ForEach-Object { '"' + (($_ -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"' }) -join ' ')
    $settings = [Diagnostics.ProcessStartInfo]::new($ffmpeg, $line)
    $settings.UseShellExecute = $false
    $settings.CreateNoWindow = $true
    $settings.RedirectStandardError = $true
    $settings.StandardErrorEncoding = [Text.Encoding]::UTF8
    Write-Host "Recording $RecordSeconds seconds from: $DeviceName"
    $capture = [Diagnostics.Process]::Start($settings)
    try {
        $messages = $capture.StandardError.ReadToEndAsync()
        if (!$capture.WaitForExit(($RecordSeconds + 8) * 1000)) { $capture.Kill(); throw 'DirectShow recording timed out.' }
        if ($capture.ExitCode -ne 0) { throw ("FFmpeg: " + $messages.Result.Trim()) }
    } finally {
        if (!$capture.HasExited) { $capture.Kill() }
        $capture.Dispose()
    }
}

if (!$HdcPath) {
    $installed = Get-Command hdc.exe -CommandType Application -ErrorAction SilentlyContinue
    if ($installed) { $HdcPath = $installed.Source }
    elseif ($env:DEVECO_SDK_HOME) {
        $HdcPath = @('default\openharmony\toolchains\hdc.exe', 'openharmony\toolchains\hdc.exe') |
            ForEach-Object { Join-Path $env:DEVECO_SDK_HOME $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
    if (!$HdcPath) { throw 'Cannot find HDC. Specify -HdcPath pointing to the DevEco SDK hdc.exe.' }
}
$online = @((Invoke-HdcCommand @('list', 'targets')) -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_ -ne '[Empty]' })
if ($Target) {
    if ($online -notcontains $Target) { throw "HDC target is offline: $Target" }
    $online = @($Target)
}
$emulators = @($online | Where-Object {
    (Invoke-HdcCommand @('-t', $_, 'shell', 'param get const.product.model')).Trim() -eq 'emulator'
})
if ($emulators.Count -ne 1) { throw 'Select exactly one online emulator with -Target. Physical devices are excluded.' }
$serial = $emulators[0]
$cacheCheck = Invoke-HdcCommand @('-t', $serial, 'shell', '-b', $bundle, "test -d $appCache && echo CACHE_READY")
if ($cacheCheck -notmatch '(?m)^CACHE_READY\s*$') { throw 'Install and start the emulator acceptance HAP first.' }

$localPcm = Join-Path ([IO.Path]::GetTempPath()) ("agent-dictation-" + [guid]::NewGuid() + ".pcm")
$mutex = [Threading.Mutex]::new($false, 'Local\YuyinAgentDictationFixture')
$locked = $false
$staged = $false
$published = $false
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'Another fixture upload is in progress.' }
    if ($PSCmdlet.ParameterSetName -eq 'Wav') { [IO.File]::WriteAllBytes($localPcm, (Read-WaveData $Wav)) }
    else { Record-Pcm $localPcm }
    $length = (Get-Item -LiteralPath $localPcm).Length
    if ($length -le 0 -or $length -gt $maxAudioBytes -or $length % 2 -ne 0) { throw 'Invalid PCM recording size.' }
    $hash = (Get-FileHash -LiteralPath $localPcm -Algorithm SHA256).Hash.ToLowerInvariant()
    $staged = $true
    Invoke-HdcCommand @('-t', $serial, 'file', 'send', $localPcm, $stage) | Out-Null
    $stageHash = Invoke-HdcCommand @('-t', $serial, 'shell', "sha256sum $stage")
    if (!$stageHash.StartsWith($hash)) { throw 'HDC staging hash mismatch.' }
    $pending = "$appCache/fixture.pending"
    $clear = Invoke-HdcCommand @('-t', $serial, 'shell', '-b', $bundle, "rm -f $appCache/fixture.ready && echo CLEARED")
    if ($clear -notmatch '(?m)^CLEARED\s*$') { throw 'Cannot clear the previous fixture marker.' }
    $copyResult = Invoke-HdcCommand @('-t', $serial, 'shell', '-b', $bundle, "cp $stage $pending && sha256sum $pending")
    if (!$copyResult.StartsWith($hash)) {
        Invoke-HdcCommand @('-t', $serial, 'file', 'send', '-b', $bundle, $localPcm, $pending) | Out-Null
        $verified = Invoke-HdcCommand @('-t', $serial, 'shell', '-b', $bundle, "sha256sum $pending")
        if (!$verified.StartsWith($hash)) { throw 'Application cache hash mismatch.' }
    }
    # The HDC debug mount permits writes but rejects rename. Publish a zero-length
    # marker after verification; the acceptance HAP renames the file as its owner.
    $mark = Invoke-HdcCommand @('-t', $serial, 'shell', '-b', $bundle, "touch $appCache/fixture.ready && echo FIXTURE_READY")
    if ($mark -notmatch '(?m)^FIXTURE_READY\s*$') { throw "Cannot publish the fixture: $mark" }
    $published = $true
    [pscustomobject]@{ Target = $serial; Bytes = $length; Seconds = $length / 32000; SHA256 = $hash; AppCacheFiles = 'fixture.pending + fixture.ready' }
} finally {
    if ($staged) {
        try { Invoke-HdcCommand @('-t', $serial, 'shell', "rm -f $stage") | Out-Null } catch { Write-Warning $_ }
        if (!$published) {
            try { Invoke-HdcCommand @('-t', $serial, 'shell', '-b', $bundle, "rm -f $appCache/fixture.pending $appCache/fixture.ready") | Out-Null } catch { Write-Warning $_ }
        }
    }
    if (Test-Path -LiteralPath $localPcm) { Remove-Item -LiteralPath $localPcm }
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
