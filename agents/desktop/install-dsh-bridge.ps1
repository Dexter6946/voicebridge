[CmdletBinding()]
param(
    [string]$DesktopProfile = (Join-Path $env:USERPROFILE '.dsh\profiles\desktop')
)

$ErrorActionPreference = 'Stop'
$profileDir = (Resolve-Path -LiteralPath $DesktopProfile).Path
$manifestPath = Join-Path $profileDir 'package.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.name -ne 'dsh-profile-desktop') {
    throw 'Expected the existing DeepSeek Harness Desktop profile.'
}
$patch = Join-Path $profileDir 'cordis.patch.yml'
$patchFile = Get-Item -LiteralPath $patch
if ($patchFile.PSIsContainer -or ($patchFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The Desktop patch must be an ordinary file.'
}
$encoding = [Text.UTF8Encoding]::new($false)
$before = [IO.File]::ReadAllText($patch, $encoding)
$meaningful = @($before -split '\r?\n' | Where-Object { $_ -notmatch '^\s*(?:#.*)?$' })
if (($meaningful -join "`n") -ne '[]' -and ($meaningful.Count -eq 0 -or $meaningful[0] -notmatch '^\s*-\s+')) {
    throw 'The Desktop patch is not a supported YAML list.'
}

$local = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
$destinationDir = Join-Path $local 'VibeVoidge\DSHDesktop'
$source = Join-Path $PSScriptRoot 'dsh-bridge.mjs'
$destination = Join-Path $destinationDir 'dsh-bridge.mjs'
$pluginUri = [Uri]::new($destination).AbsoluteUri
$reference = "      name: '$pluginUri'"
$marker = 'voicebridge-dsh-desktop'
$alreadyEnabled = $before -match '(?m)^\s*-\s+id:\s*voicebridge-dsh-desktop\s*$'
if ($alreadyEnabled -and -not $before.Contains($reference)) {
    throw 'A different VoiceBridge plugin registration already exists.'
}

$newDirectory = New-Item -ItemType Directory -Path $destinationDir -Force
if ($newDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'The local plugin directory cannot be a junction or symbolic link.'
}
$pluginTemp = Join-Path $destinationDir ('dsh-bridge-' + [Guid]::NewGuid().ToString('N') + '.tmp')
try {
    Copy-Item -LiteralPath $source -Destination $pluginTemp
    if ((Get-FileHash -LiteralPath $source).Hash -ne (Get-FileHash -LiteralPath $pluginTemp).Hash) {
        throw 'Cannot verify the copied local plugin.'
    }
    if (Test-Path -LiteralPath $destination -PathType Leaf) {
        [IO.File]::Replace($pluginTemp, $destination, [NullString]::Value)
    } else {
        [IO.File]::Move($pluginTemp, $destination)
    }
} finally {
    if (Test-Path -LiteralPath $pluginTemp -PathType Leaf) { Remove-Item -LiteralPath $pluginTemp }
}

if ($alreadyEnabled) {
    [pscustomobject]@{ Profile = $profileDir; Plugin = $destination; AlreadyEnabled = $true }
    return
}

$backup = $patch + '.before-voicebridge-' + [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ') + '.bak'
Copy-Item -LiteralPath $patch -Destination $backup
$originalHash = (Get-FileHash -LiteralPath $patch).Hash
if ((Get-FileHash -LiteralPath $backup).Hash -ne $originalHash) {
    throw 'Cannot verify the Desktop profile backup.'
}
if (($meaningful -join "`n") -eq '[]') {
    $before = ($before -split '\r?\n' | Where-Object { $_ -notmatch '^\[\]\s*$' }) -join "`r`n"
}
$block = @('- insert:', "    - id: $marker", $reference) -join "`r`n"
$newPatch = $before.TrimEnd() + "`r`n" + $block + "`r`n"
$patchTemp = $patch + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
try {
    [IO.File]::WriteAllText($patchTemp, $newPatch, $encoding)
    if ((Get-FileHash -LiteralPath $patch).Hash -ne $originalHash) {
        throw 'The live Desktop profile changed during setup. No profile change was applied.'
    }
    [IO.File]::Replace($patchTemp, $patch, [NullString]::Value)
} finally {
    if (Test-Path -LiteralPath $patchTemp -PathType Leaf) { Remove-Item -LiteralPath $patchTemp }
}
[pscustomobject]@{ Profile = $profileDir; Plugin = $destination; Backup = $backup }
