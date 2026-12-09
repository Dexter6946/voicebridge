[CmdletBinding(DefaultParameterSetName = 'Manifest')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Key')]
    [switch] $InitializeKey,
    [Parameter(Mandatory, ParameterSetName = 'Manifest')]
    [string] $ZipPath,
    [Parameter(Mandatory, ParameterSetName = 'Manifest')]
    [ValidatePattern('\A[a-zA-Z0-9][a-zA-Z0-9._-]*\z')]
    [string] $Tag,
    [Parameter(ParameterSetName = 'Manifest')]
    [string] $OutputPath
)

$ErrorActionPreference = 'Stop'
$publicKeyPath = Join-Path $PSScriptRoot 'update-public-key.xml'
$privateDirectory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'VibeVoidge\ReleaseSigning'
$privateKeyPath = Join-Path $privateDirectory 'windows-update-key.dpapi'
$utf8 = [Text.UTF8Encoding]::new($false, $true)

function Write-ReleaseFile([string] $path, [byte[]] $contents, [switch] $Replace) {
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    $temporary = $path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllBytes($temporary, $contents)
        if ($Replace -and [IO.File]::Exists($path)) {
            [IO.File]::Replace($temporary, $path, [NullString]::Value)
        } else {
            [IO.File]::Move($temporary, $path)
        }
    } finally { [IO.File]::Delete($temporary) }
}

function Open-ReleaseKey($rsa) {
    if ([IO.File]::Exists($privateKeyPath)) {
        $encrypted = [IO.File]::ReadAllBytes($privateKeyPath)
        $privateKey = [Security.Cryptography.ProtectedData]::Unprotect(
            $encrypted, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
        try { $rsa.ImportCspBlob($privateKey) }
        finally { [Array]::Clear($privateKey, 0, $privateKey.Length) }
        return
    }

    if (!$InitializeKey -or [IO.File]::Exists($publicKeyPath)) {
        throw 'Release signing key unavailable. Recover the original key or initialize a new key before shipping the first updater.'
    }

    $privateKey = $rsa.ExportCspBlob($true)
    try {
        $encrypted = [Security.Cryptography.ProtectedData]::Protect(
            $privateKey, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
        Write-ReleaseFile $privateKeyPath $encrypted
    } finally { [Array]::Clear($privateKey, 0, $privateKey.Length) }
}

function Assert-Amd64Executable($entry) {
    $reader = [IO.BinaryReader]::new($entry.Open())
    try {
        $header = $reader.ReadBytes(64)
        if ($header.Length -ne 64 -or [BitConverter]::ToUInt16($header, 0) -ne 0x5a4d) {
            throw "Invalid DOS header in $($entry.FullName)."
        }
        $offset = [BitConverter]::ToInt32($header, 60)
        if ($offset -lt $header.Length -or $offset -gt 65536) {
            throw "Invalid PE offset in $($entry.FullName)."
        }
        $null = $reader.ReadBytes($offset - $header.Length)
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw "Expected x64 executable in $($entry.FullName)."
        }
    } finally { $reader.Dispose() }
}

function Assert-WindowsBundle($entries, [string] $version) {
    Assert-Amd64Executable $entries['VoiceBridge.exe']
    Assert-Amd64Executable $entries['VoiceBridgeAgent.exe']
    $temporary = [IO.Path]::GetTempFileName()
    try {
        $exe = $entries['VoiceBridge.exe'].Open()
        try {
            $copy = [IO.File]::OpenWrite($temporary)
            try { $exe.CopyTo($copy) }
            finally { $copy.Dispose() }
        } finally { $exe.Dispose() }
        $assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName($temporary).Version.ToString(3)
        if ($assemblyVersion -cne $version) {
            throw "The ZIP filename indicates $version, but VoiceBridge.exe is $assemblyVersion."
        }
    } finally { [IO.File]::Delete($temporary) }
}

function Assert-MacBundle($entries, [string] $version, [string] $arch) {
    $binary = $entries['VibeVoidge.app/Contents/MacOS/VoiceBridge']
    $reader = [IO.BinaryReader]::new($binary.Open())
    try { $header = $reader.ReadBytes(16) }
    finally { $reader.Dispose() }
    $cpu = if ($arch -eq 'arm64') { 0x0100000c } else { 0x01000007 }
    if ($header.Length -ne 16 -or [BitConverter]::ToInt32($header, 0) -ne 0xfeedfacf -or
        [BitConverter]::ToUInt32($header, 4) -ne $cpu -or [BitConverter]::ToUInt32($header, 12) -ne 2 -or
        (($binary.ExternalAttributes -shr 16) -band 0x40) -eq 0) {
        throw "Expected a runnable $arch Mach-O executable in $($binary.FullName)."
    }

    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Ignore
    $settings.XmlResolver = $null
    $settings.MaxCharactersInDocument = 1MB
    $plist = [Xml.XmlDocument]::new()
    $plist.XmlResolver = $null
    $stream = $entries['VibeVoidge.app/Contents/Info.plist'].Open()
    try {
        $xml = [Xml.XmlReader]::Create($stream, $settings)
        try { $plist.Load($xml) }
        finally { $xml.Dispose() }
    } finally { $stream.Dispose() }
    $expected = @{
        CFBundleExecutable = 'VoiceBridge'
        CFBundleIdentifier = 'com.yuyin.voicebridge.mac'
        CFBundlePackageType = 'APPL'
        CFBundleShortVersionString = $version
    }
    foreach ($key in $expected.Keys) {
        $keys = $plist.SelectNodes("/plist/dict/key[text()='$key']")
        if ($keys.Count -ne 1 -or $keys[0].SelectSingleNode('following-sibling::*[1][self::string]').InnerText -cne $expected[$key]) {
            throw "Unexpected $key in Info.plist."
        }
    }
}

function Get-ReleaseInfo($zipFile, [string] $version, [string] $arch, [string] $assetName) {
    if ($arch) {
        $sizeLimit = 256MB
        $required = @('VibeVoidge.app/Contents/Info.plist', 'VibeVoidge.app/Contents/MacOS/VoiceBridge',
            'VibeVoidge.app/Contents/Resources/VoiceBridge.icns', 'VibeVoidge.app/Contents/Resources/LICENSE.txt',
            'VibeVoidge.app/Contents/Resources/THIRD_PARTY_NOTICES.txt', 'VibeVoidge.app/Contents/Resources/LICENSE-Go.txt',
            'VibeVoidge.app/Contents/_CodeSignature/CodeResources', 'VibeVoidge.app/Contents/CodeResources')
        $optional = @()
    } else {
        $sizeLimit = 512MB
        $required = @('VoiceBridge.exe', 'VoiceBridgeAgent.exe', 'Microsoft.ML.OnnxRuntime.dll',
            'onnxruntime.dll', 'onnxruntime_providers_shared.dll', 'System.Buffers.dll', 'System.Memory.dll',
            'System.Numerics.Vectors.dll', 'System.Runtime.CompilerServices.Unsafe.dll',
            'completion-ocr/ATTRIBUTION.txt', 'completion-ocr/ONNX-Runtime-LICENSE.txt',
            'completion-ocr/ONNX-Runtime-ThirdPartyNotices.txt', 'completion-ocr/PaddleOCR-LICENSE.txt',
            'completion-ocr/PP-OCRv6_rec_medium.onnx', 'completion-ocr/System.Buffers-LICENSE.txt',
            'completion-ocr/System.Memory-LICENSE.txt', 'completion-ocr/System.Numerics.Vectors-LICENSE.txt',
            'completion-ocr/System.Runtime.CompilerServices.Unsafe-LICENSE.txt',
            'desktop/dsh-bridge.mjs', 'desktop/install-dsh-bridge.ps1')
        $optional = @('completion-ocr/', 'desktop/')
    }
    if ($zipFile.Length -eq 0 -or $zipFile.Length -gt $sizeLimit) { throw 'Unsupported update ZIP size.' }
    $archive = [IO.Compression.ZipArchive]::new($zipFile, [IO.Compression.ZipArchiveMode]::Read, $true)
    try {
        $entries = [Collections.Generic.Dictionary[string, IO.Compression.ZipArchiveEntry]]::new([StringComparer]::OrdinalIgnoreCase)
        $expandedSize = 0L
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            if (!$arch) { $name = $name.Replace('\', '/') }
            if (!(($required -ccontains $name -and $entry.Length -gt 0) -or
                ($optional -ccontains $name -and $entry.Length -eq 0))) {
                throw "Unexpected ZIP entry: $($entry.FullName)"
            }
            if ((($entry.ExternalAttributes -shr 16) -band 0xf000) -eq 0xa000 -or
                ($entry.ExternalAttributes -band 0x400) -ne 0 -or $entries.ContainsKey($name)) {
                throw "Link or duplicate ZIP entry: $($entry.FullName)"
            }
            if ($arch -and (($entry.ExternalAttributes -shr 16) -band 0xf000) -ne 0x8000) {
                throw "Expected a regular macOS bundle member: $($entry.FullName)"
            }
            if ($entry.Length -gt $sizeLimit - $expandedSize) { throw 'The expanded ZIP exceeds the update size limit.' }
            $expandedSize += $entry.Length
            $entries.Add($name, $entry)
        }

        foreach ($name in $required) {
            if (!$entries.ContainsKey($name)) {
                throw "Missing required file at the ZIP root: $name"
            }
        }

        if ($arch) { Assert-MacBundle $entries $version $arch }
        else { Assert-WindowsBundle $entries $version }
    } finally { $archive.Dispose() }

    $zipFile.Position = 0
    $release = [ordered]@{ version = $version }
    if ($arch) { $release.arch = $arch }
    $release.url = "https://github.com/Dexter6946/voicebridge/releases/download/$Tag/$assetName"
    $release.sha256 = (Get-FileHash -Algorithm SHA256 -InputStream $zipFile).Hash.ToLowerInvariant()
    $release.size = $zipFile.Length
    $release
}

Add-Type -AssemblyName System.Security
$provider = [Security.Cryptography.CspParameters]::new(24)
$provider.Flags = [Security.Cryptography.CspProviderFlags]::CreateEphemeralKey
$rsa = [Security.Cryptography.RSACryptoServiceProvider]::new(3072, $provider)
try {
    $rsa.PersistKeyInCsp = $false
    Open-ReleaseKey $rsa
    $publicKey = $rsa.ToXmlString($false)
    if ([IO.File]::Exists($publicKeyPath)) {
        if ([IO.File]::ReadAllText($publicKeyPath).Trim() -cne $publicKey) {
            throw 'The local signing key does not match the updater public key.'
        }
    } elseif ($InitializeKey) {
        Write-ReleaseFile $publicKeyPath ($utf8.GetBytes($publicKey + "`n"))
    } else {
        throw 'Updater public key missing. Run this script with -InitializeKey.'
    }

    if ($InitializeKey) { Get-Item -LiteralPath $publicKeyPath; return }

    $zip = Get-Item -LiteralPath $ZipPath
    $versionPattern = '((?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2})'
    $arch = ''
    if ($zip.Name -cmatch "\AVoiceBridge-$versionPattern-windows\.zip\z") {
        $manifestName = 'windows-update.json'
    } elseif ($zip.Name -cmatch "\AVoiceBridge-$versionPattern-macos-(amd64|arm64)\.zip\z") {
        $arch = $Matches[2]
        $manifestName = "macos-$arch-signed-update.json"
        $macPublicKeyPath = Join-Path $PSScriptRoot '../macos/update-public-key.xml'
        if ([IO.File]::ReadAllText($macPublicKeyPath).Trim() -cne $publicKey) {
            throw 'The local signing key does not match the macOS updater public key.'
        }
    } else {
        throw 'Expected VoiceBridge-<major.minor.patch>-windows.zip or VoiceBridge-<major.minor.patch>-macos-<amd64|arm64>.zip.'
    }
    $version = $Matches[1]
    if (!$OutputPath) { $OutputPath = Join-Path $PSScriptRoot "../dist/$manifestName" }
    $destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
    if ([IO.Path]::GetFileName($destination) -cne $manifestName) {
        throw "The manifest filename must be $manifestName."
    }
    Add-Type -AssemblyName System.IO.Compression
    $zipFile = $zip.OpenRead()
    try { $release = Get-ReleaseInfo $zipFile $version $arch $zip.Name }
    finally { $zipFile.Dispose() }
    $payload = $utf8.GetBytes(($release | ConvertTo-Json -Compress))
    $signature = $rsa.SignData($payload, [Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'))
    $manifest = [ordered]@{
        payload = [Convert]::ToBase64String($payload)
        signature = [Convert]::ToBase64String($signature)
    } | ConvertTo-Json -Compress
    Write-ReleaseFile $destination ($utf8.GetBytes($manifest + "`n")) -Replace
    Get-Item -LiteralPath $destination
} finally { $rsa.Dispose() }
