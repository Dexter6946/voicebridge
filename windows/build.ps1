param([switch] $Test, [switch] $TestSpeech, [switch] $TestChat, [switch] $TestAgents,
      [string] $OutputPath, [switch] $AgentTasks, [string] $Go = 'go')
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path (Join-Path $framework 'csc.exe'))) {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
. (Join-Path $PSScriptRoot 'ocr-assets.ps1')
$appIcon = Join-Path $PSScriptRoot 'app.ico'
$argsList = @('/nologo', '/optimize+', '/utf8output', '/codepage:65001')
$argsList += "/resource:$appIcon,VoiceBridge.App.ico"
$updatePublicKey = Join-Path $PSScriptRoot 'update-public-key.xml'
$argsList += "/resource:$updatePublicKey,VoiceBridge.UpdatePublicKey.xml"
$desktopRelease = Join-Path $PSScriptRoot '../agents/desktop/release.json'
$argsList += "/resource:$desktopRelease,VoiceBridge.DesktopRelease.json"
foreach ($library in @('System', 'System.Core', 'System.Windows.Forms', 'System.Drawing', 'System.Web.Extensions',
        'System.Security', 'System.Net.Http', 'System.IO.Compression')) {
    $argsList += "/reference:$framework\$library.dll"
}
foreach ($library in @('UIAutomationClient', 'UIAutomationTypes', 'WindowsBase', 'System.Speech')) {
    $argsList += "/reference:$framework\WPF\$library.dll"
}
$destination = Join-Path $PSScriptRoot 'VoiceBridge.exe'
if ($OutputPath) { $destination = [IO.Path]::GetFullPath($OutputPath) }
$sources = Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' | ForEach-Object FullName
$testing = $Test -or $TestSpeech -or $TestChat -or $TestAgents
if ($testing) {
    $argsList += @('/target:exe', '/main:VoiceBridge.ReceiverTests')
    $sources += Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'tests') -Filter '*.cs' | ForEach-Object FullName
    $tempRoot = $ocrCache
    $testFolder = Join-Path $tempRoot ("VoiceBridgeTests-" + [guid]::NewGuid())
    $destination = Join-Path $testFolder 'VoiceBridgeTests.exe'
} else {
    $argsList += @('/target:winexe', "/win32icon:$appIcon")
}
$agentDigest = $null
try {
    $ocr = Initialize-CompletionOcr ([IO.Path]::GetDirectoryName($destination))
    if ($AgentTasks -and !$testing) {
        $agent = Join-Path ([IO.Path]::GetDirectoryName($destination)) 'VoiceBridgeAgent.exe'
        Push-Location (Join-Path $PSScriptRoot '../agents')
        try {
            & $Go build -trimpath -o $agent ./cmd/relay
            if ($LASTEXITCODE -ne 0) { throw "Agent tasks build failed ($LASTEXITCODE)" }
        } finally { Pop-Location }
        # A copied old relay with the same filename must not enable new destinations.
        $agentDigest = Join-Path $ocrCache ("VoiceBridgeAgent-" + [guid]::NewGuid() + ".sha256")
        [IO.File]::WriteAllText($agentDigest, (Get-FileHash -LiteralPath $agent -Algorithm SHA256).Hash, [Text.Encoding]::ASCII)
        $argsList += "/resource:$agentDigest,VoiceBridge.Agent.sha256"
    }
    $argsList += "/platform:$($ocr.Architecture)"
    $argsList += "/reference:$framework\netstandard.dll"
    $argsList += $ocr.References | ForEach-Object { "/reference:$_" }
    $argsList += "/out:$destination"
    & $ocr.Compiler @argsList @sources
    if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
    if ($testing) {
        $options = @()
        if ($TestSpeech) { $options += '--speech' }
        if ($TestChat) { $options += '--chat' }
        if ($TestAgents -and !$Test -and !$TestSpeech -and !$TestChat) { $options += '--agents' }
        & $destination @options
        if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)" }
        return
    }
} finally {
    if ($agentDigest -and (Test-Path -LiteralPath $agentDigest -PathType Leaf)) {
        Remove-Item -LiteralPath $agentDigest
    }
    if ($testing -and (Test-Path -LiteralPath $testFolder)) {
        $resolved = (Resolve-Path -LiteralPath $testFolder).Path
        if (![string]::Equals([IO.Path]::GetDirectoryName($resolved), $tempRoot.TrimEnd('\'),
                [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($resolved) -notmatch '^VoiceBridgeTests-[a-f0-9-]+$') {
            throw "Refusing to remove unexpected test directory: $resolved"
        }
        Remove-Item -LiteralPath $resolved -Recurse
    }
}
if (!$testing) {
    if ($AgentTasks) {
        $desktopFiles = Join-Path ([IO.Path]::GetDirectoryName($destination)) 'desktop'
        New-Item -ItemType Directory -Path $desktopFiles -Force | Out-Null
        foreach ($name in 'dsh-bridge.mjs', 'install-dsh-bridge.ps1') {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot "../agents/desktop/$name") -Destination $desktopFiles -Force
        }
        Get-Item -LiteralPath $agent
    }
    Get-Item -LiteralPath $destination
}
