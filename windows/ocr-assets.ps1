# Build-time dependencies for local completion OCR. The receiver itself never downloads them.
$ocrCompilerVersion = '4.14.0'
$ocrRuntimeVersion = '1.23.2'
$ocrModelName = 'PP-OCRv6_rec_medium.onnx'
$ocrCache = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\dist\windows-ocr-build'))
$ocrCpu = switch ($env:PROCESSOR_ARCHITECTURE) {
    'ARM64' { 'arm64' }
    'AMD64' { 'x64' }
    default { throw 'Building the offline OCR receiver requires 64-bit Windows.' }
}

function Get-OcrAsset([string]$Name, [string]$Url, [string]$Sha256) {
    $target = Join-Path $ocrCache $Name
    if ((Test-Path -LiteralPath $target) -and (Get-FileHash -LiteralPath $target).Hash -eq $Sha256) {
        return $target
    }
    New-Item -ItemType Directory -Path $ocrCache -Force | Out-Null
    $partial = Join-Path $ocrCache ([IO.Path]::GetRandomFileName())
    try {
        Invoke-WebRequest -Uri $Url -OutFile $partial -UseBasicParsing -TimeoutSec 180
        if ((Get-FileHash -LiteralPath $partial).Hash -ne $Sha256) {
            throw "Unexpected SHA-256 for $Name"
        }
        Move-Item -LiteralPath $partial -Destination $target -Force
        return $target
    } finally {
        if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
    }
}

function Get-OcrNuget([string]$Id, [string]$Version, [string]$Sha256) {
    $name = "$Id.$Version.nupkg"
    Get-OcrAsset $name "https://api.nuget.org/v3-flatcontainer/$Id/$Version/$name" $Sha256
}

function Copy-OcrZipEntry($Archive, [string]$EntryName, [string]$Destination) {
    $entry = $Archive.GetEntry($EntryName)
    if (!$entry) { throw "Missing $EntryName in OCR dependency" }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $Destination, $true)
}

function Initialize-CompletionOcr([string]$OutputFolder) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $compilerPackage = Get-OcrNuget 'microsoft.net.compilers.toolset' $ocrCompilerVersion '941A9CF3EA618D88D01A3DD6B1A45A06BCF07716A9F81CE4031CAA3EDD24A845'
    $managedPackage = Get-OcrNuget 'microsoft.ml.onnxruntime.managed' $ocrRuntimeVersion '6E29D09318B9EC1A3207FD97FE0DFEBFCCCEC15B936C85BDFF2F6C8080E91836'
    $nativePackage = Get-OcrNuget 'microsoft.ml.onnxruntime' $ocrRuntimeVersion '25FE172F7FCDF34F2B5B02C8B997F6B88ABC282956849D4AF4335AF23D0C4E4A'
    $memoryPackage = Get-OcrNuget 'system.memory' '4.5.5' '10F43DA352A29FB2B3188E4EDD4DCF5100194C8B526E4F61FE2E2B5623775A22'
    $buffersPackage = Get-OcrNuget 'system.buffers' '4.5.1' 'C30B3DD2C7E2F4CEE4B823D692FD42118309B42AB1F5007F923D329A5B0D6B12'
    $vectorsPackage = Get-OcrNuget 'system.numerics.vectors' '4.5.0' 'A9D49320581FDA1B4F4BE6212C68C01A22CDF228026099C20A8EABEFCF90F9CF'
    $unsafePackage = Get-OcrNuget 'system.runtime.compilerservices.unsafe' '4.5.3' '96764C52A44EE1161151E48EF07489F72047A851CB55B99E9F01D6908536D1A9'
    $model = Get-OcrAsset $ocrModelName "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/rec/$ocrModelName" 'EEF444829DBBE18D7FEA59A3F6EB75647518D2B3A9568D27C92E42940204894B'
    $modelLicense = Get-OcrAsset 'PaddleOCR-LICENSE.txt' 'https://raw.githubusercontent.com/PaddlePaddle/PaddleOCR/v3.7.0/LICENSE' '3840C5C0C61C294264D2DD77B8777BE6DDD90121EF4E0E64ABCD22EDEA581D6E'

    $compilerDir = Join-Path $ocrCache "roslyn-$ocrCompilerVersion"
    $compiler = Join-Path $compilerDir 'csc.exe'
    if (!(Test-Path -LiteralPath (Join-Path $compilerDir '.ready'))) {
        New-Item -ItemType Directory -Path $compilerDir -Force | Out-Null
        $archive = [IO.Compression.ZipFile]::OpenRead($compilerPackage)
        try {
            foreach ($entry in $archive.Entries) {
                if ($entry.FullName -match '^tasks/net472/[^/]+\.(dll|exe|config)$') {
                    Copy-OcrZipEntry $archive $entry.FullName (Join-Path $compilerDir $entry.Name)
                }
            }
        } finally { $archive.Dispose() }
        New-Item -ItemType File -Path (Join-Path $compilerDir '.ready') -Force | Out-Null
    }

    $modelFolder = Join-Path $OutputFolder 'completion-ocr'
    New-Item -ItemType Directory -Path $modelFolder -Force | Out-Null
    Copy-Item -LiteralPath $model -Destination (Join-Path $modelFolder $ocrModelName)
    Copy-Item -LiteralPath $modelLicense -Destination (Join-Path $modelFolder 'PaddleOCR-LICENSE.txt')
    $libraries = @(
        @{ Package = $managedPackage; Entry = 'lib/netstandard2.0/Microsoft.ML.OnnxRuntime.dll'; Notice = 'LICENSE.txt'; Label = 'ONNX-Runtime' },
        @{ Package = $memoryPackage; Entry = 'lib/net461/System.Memory.dll'; Notice = 'LICENSE.TXT'; Label = 'System.Memory' },
        @{ Package = $buffersPackage; Entry = 'lib/net461/System.Buffers.dll'; Notice = 'LICENSE.TXT'; Label = 'System.Buffers' },
        @{ Package = $vectorsPackage; Entry = 'lib/net46/System.Numerics.Vectors.dll'; Notice = 'LICENSE.TXT'; Label = 'System.Numerics.Vectors' },
        @{ Package = $unsafePackage; Entry = 'lib/net461/System.Runtime.CompilerServices.Unsafe.dll'; Notice = 'LICENSE.TXT'; Label = 'System.Runtime.CompilerServices.Unsafe' }
    )
    $references = foreach ($library in $libraries) {
        $archive = [IO.Compression.ZipFile]::OpenRead($library.Package)
        try {
            $dll = Join-Path $OutputFolder ([IO.Path]::GetFileName($library.Entry))
            Copy-OcrZipEntry $archive $library.Entry $dll
            Copy-OcrZipEntry $archive $library.Notice (Join-Path $modelFolder ($library.Label + '-LICENSE.txt'))
            $dll
        } finally { $archive.Dispose() }
    }
    $archive = [IO.Compression.ZipFile]::OpenRead($nativePackage)
    try {
        foreach ($native in 'onnxruntime.dll', 'onnxruntime_providers_shared.dll') {
            Copy-OcrZipEntry $archive "runtimes/win-$ocrCpu/native/$native" (Join-Path $OutputFolder $native)
        }
        Copy-OcrZipEntry $archive 'ThirdPartyNotices.txt' (Join-Path $modelFolder 'ONNX-Runtime-ThirdPartyNotices.txt')
    } finally { $archive.Dispose() }
    @(
        'PP-OCRv6_medium_rec by PaddlePaddle, Apache License 2.0.'
        'https://huggingface.co/PaddlePaddle/PP-OCRv6_medium_rec_onnx'
        'ONNX conversion distributed by RapidAI in RapidOCR v3.10.0.'
        'https://github.com/RapidAI/RapidOCR'
    ) | Set-Content -LiteralPath (Join-Path $modelFolder 'ATTRIBUTION.txt') -Encoding UTF8

    @{ Compiler = $compiler; Architecture = $ocrCpu; References = $references }
}
