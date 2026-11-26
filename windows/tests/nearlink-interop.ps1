param([string]$ReceiverExe, [string]$DevEco = 'D:\05_work\DevEco Studio', [string]$SpeechWav)
$ErrorActionPreference = 'Stop'
if (!$ReceiverExe) { $ReceiverExe = Join-Path $PSScriptRoot '..\..\dist\VoiceBridge-0.2.1.exe' }
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $options = @()
    if ($SpeechWav) { $options = @('-SpeechWav', (Resolve-Path -LiteralPath $SpeechWav).Path) }
    & "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -File $PSCommandPath -ReceiverExe $ReceiverExe -DevEco $DevEco @options
    if ($LASTEXITCODE -ne 0) { throw 'Windows .NET Framework interop test failed' }
    return
}
$source = (Resolve-Path (Join-Path $PSScriptRoot '..\..\harmony\entry\src\main\ets\services\NearLinkFrame.ets')).Path
$typescript = Join-Path $DevEco 'tools\hvigor\hvigor\node_modules\typescript\lib\typescript.js'
$node = Join-Path $DevEco 'tools\node\node.exe'
$driver = Join-Path ([IO.Path]::GetTempPath()) ("voicebridge-interop-" + [guid]::NewGuid() + ".cjs")
@'
const fs = require("fs");
const files = require("path");
const [source, tsPath, mode, path, wav] = process.argv.slice(2);
const ts = require(tsPath);
const compile = filename => ts.transpileModule(fs.readFileSync(filename, "utf8"), {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020 }
}).outputText;
// The ETS implementation is unchanged. Only the native UTF-8 codec is
// substituted by the equivalent Node implementation for the desktop test.
const util = {
  TextEncoder: {create: () => ({ encodeInto: text => new TextEncoder().encode(text) })},
  TextDecoder: {create: (label, options) => ({ decodeToString: bytes => new TextDecoder(label, options).decode(bytes) })}
};
const pairing = {};
new Function("exports", compile(files.join(files.dirname(source), "PairingCode.ets")))(pairing);
const library = {};
new Function("require", "exports", compile(source))(name => {
  if (name === "@kit.ArkTS") return { util };
  if (name === "./PairingCode") return pairing;
  throw Error("Unexpected runtime dependency: " + name);
}, library);
const id = Uint8Array.from({ length: 16 }, (_, i) => i);
const input = fs.readFileSync(0, "utf8").trim();
if (mode === "encode") {
  const text = path.includes("dictation") ? JSON.stringify({
    id: "12345678-1234-4abc-9234-123456789012", text: "测试星闪"
  }) : undefined;
  let pcm;
  if (path === "/v1/transcribe") {
    const file = fs.readFileSync(wav);
    let valid = false;
    for (let pos = 12; pos + 8 <= file.length;) {
      const size = file.readUInt32LE(pos + 4), start = pos + 8;
      const tag = file.toString("ascii", pos, pos + 4);
      if (start + size > file.length) throw Error("Invalid WAV chunk length");
      if (tag === "fmt ") valid = file.readUInt16LE(start) === 1 && file.readUInt16LE(start + 2) === 1 &&
        file.readUInt32LE(start + 4) === 16000 && file.readUInt16LE(start + 14) === 16;
      if (tag === "data") pcm = Uint8Array.from(file.subarray(start, start + size)).buffer;
      pos = start + size + (size & 1);
    }
    if (!valid || !pcm) throw Error("Expected 16 kHz mono PCM16 WAV");
  }
  process.stdout.write(Buffer.from(library.nearLinkRequestFrame(id, input, path, text, pcm)).toString("base64"));
} else {
  const reader = new library.NearLinkResponseReader(id);
  const frame = Buffer.from(input, "base64");
  let result;
  for (const byte of frame) result = reader.append(Uint8Array.of(byte).buffer) || result;
  if (!result) throw Error("ETS could not read .NET response");
  process.stdout.write(JSON.stringify({ status: result.status, reply: JSON.parse(result.body) }));
}
'@ | Set-Content -LiteralPath $driver -Encoding UTF8
$server = $null
try {
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ReceiverExe).Path)
    $binding = [Reflection.BindingFlags]'NonPublic,Public,Instance,Static'
    $type = $assembly.GetType('VoiceBridge.Receiver', $true)
    $frame = $assembly.GetType('VoiceBridge.NearLinkFrame', $true)
    $script:submitted = 0
    $insert = [Action[string,bool]]{ param($value,$submit)
        if (!$submit -or $value -cne '测试星闪') { throw 'Wrong payload or action' }
        $script:submitted++
    }
    $server = [Activator]::CreateInstance($type, [object[]]@([Action[string]]{}, $insert, [Net.IPAddress]::Loopback))
    $privateCode = $type.GetField('Code', $binding).GetValue($server)
    if ($privateCode -cnotmatch '^[0-9]{6}$') { throw 'Expected a six-digit receiver pairing code' }
    $respond = $type.GetMethod('Respond', $binding, $null, [Type[]]@([IO.Stream], [IO.Stream]), $null)
    $routes = @('/v1/status','/v1/dictation/submit','/v1/dictation/submit')
    if ($SpeechWav) { $routes += '/v1/transcribe' }
    foreach ($path in $routes) {
        $encoded = $privateCode | & $node $driver $source $typescript encode $path $SpeechWav
        if ($LASTEXITCODE -ne 0) { throw 'ETS request encoding failed' }
        $bytes = [Convert]::FromBase64String($encoded)
        $reader = [Activator]::CreateInstance($frame, $binding, $null, [object[]]@([byte]0x51), $null)
        $script:response = $null
        $feed = $frame.GetMethod('Feed',$binding)
        $dispatch = { param($id,$http)
            $output = New-Object IO.MemoryStream
            try {
                $respond.Invoke($server, [object[]]@($http.PSObject.BaseObject,$output.PSObject.BaseObject))
                $script:response = $frame.GetMethod('Encode',$binding).Invoke($null, [object[]]@([byte]0x52,$id.PSObject.BaseObject,$output.ToArray()))
            } finally { $output.Dispose() }
        } -as $feed.GetParameters()[3].ParameterType
        $chunkSize = if ($path -eq '/v1/transcribe') { 211 } else { 1 }
        for ($i = 0; $i -lt $bytes.Length; $i += $chunkSize) {
            $count = [Math]::Min($chunkSize, $bytes.Length - $i)
            $fragment = [byte[]]::new($count)
            [Array]::Copy($bytes, $i, $fragment, 0, $count)
            $feed.Invoke($reader, [object[]]@($fragment, $count, [long]0, $dispatch))
        }
        if (!$script:response) { throw 'Missing .NET response' }
        $decoded = [Convert]::ToBase64String($script:response) | & $node $driver $source $typescript decode
        if ($LASTEXITCODE -ne 0) { throw 'ETS response decoding failed' }
        $answer = $decoded | ConvertFrom-Json
        if ($answer.status -ne 200 -or !$answer.reply.ok) { throw 'Unexpected receiver status' }
        if ($path -eq '/v1/status' -and !$answer.reply.supportsSubmit) { throw 'Missing status capability' }
        if ($path -like '*/submit' -and !$answer.reply.submitted) { throw 'Missing submit receipt' }
        if ($path -eq '/v1/transcribe' -and [string]::IsNullOrWhiteSpace($answer.reply.text)) { throw 'Empty transcription' }
        Write-Output "PASS ETS request -> .NET receiver -> ETS response for $path"
    }
    if ($script:submitted -ne 1) { throw 'Duplicate delivery' }
    Write-Output 'PASS replay returned the original receipt without a second submit'
} finally {
    if ($null -ne $server) { $server.Dispose() }
    Remove-Item -LiteralPath $driver -ErrorAction SilentlyContinue
}
