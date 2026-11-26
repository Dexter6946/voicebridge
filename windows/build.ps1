param([switch] $Test, [switch] $TestSpeech, [switch] $TestBluetooth, [switch] $TestChat, [string] $OutputPath)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path (Join-Path $framework 'csc.exe'))) {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
$compiler = Join-Path $framework 'csc.exe'
$argsList = @('/nologo', '/platform:anycpu', '/optimize+', '/utf8output', '/codepage:65001')
foreach ($library in @('System.Windows.Forms', 'System.Drawing', 'System.Web.Extensions')) {
    $argsList += "/reference:$framework\$library.dll"
}
foreach ($library in @('UIAutomationClient', 'UIAutomationTypes', 'WindowsBase', 'System.Speech')) {
    $argsList += "/reference:$framework\WPF\$library.dll"
}
$destination = Join-Path $PSScriptRoot 'VoiceBridge.exe'
if ($OutputPath) { $destination = [IO.Path]::GetFullPath($OutputPath) }
$sources = Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' | ForEach-Object FullName
if ($Test -or $TestSpeech -or $TestBluetooth -or $TestChat) {
    $argsList += @('/target:exe', '/main:VoiceBridge.ReceiverTests')
    $sources += Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'tests') -Filter '*.cs' | ForEach-Object FullName
    $destination = Join-Path ([System.IO.Path]::GetTempPath()) ("VoiceBridgeTests-" + [guid]::NewGuid() + ".exe")
} else {
    $argsList += '/target:winexe'
}
$argsList += "/out:$destination"
& $compiler @argsList @sources
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
if ($Test -or $TestSpeech -or $TestBluetooth -or $TestChat) {
    try {
        $options = @()
        if ($TestSpeech) { $options += '--speech' }
        if ($TestBluetooth) { $options += '--bluetooth' }
        if ($TestChat) { $options += '--chat' }
        & $destination @options
        if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)" }
    } finally {
        Remove-Item -LiteralPath $destination
    }
} else {
    Get-Item -LiteralPath $destination
}
