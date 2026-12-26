param(
    [Parameter(Mandatory)][string]$Archive,
    [string]$Compiler,
    [string]$Sdk = '10.0.22621.0'
)

$ErrorActionPreference = 'Stop'
$zip = (Resolve-Path -LiteralPath $Archive).Path
$out = Split-Path -Parent $zip
$build = Join-Path $out 'obj'
$null = New-Item -ItemType Directory -Force -Path $build
$app = Join-Path $out 'NoteBoard-0.3.7-x64-Setup.exe'
$test = Join-Path $build 'TestSetup.exe'
if (!$Compiler) {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $Compiler = & $vswhere -latest -products '*' -find 'MSBuild\Current\Bin\Roslyn\csc.exe' | Select-Object -First 1
}
if (!$Compiler) { throw 'Roslyn csc.exe not found. Provide -Compiler.' }
$fx = "$env:windir\Microsoft.NET\Framework64\v4.0.30319"
$metadata = "${env:ProgramFiles(x86)}\Windows Kits\10\UnionMetadata\$Sdk\Windows.winmd"
$assets = Join-Path (Split-Path -Parent $PSScriptRoot) 'Assets'
$images = @(16, 24, 32, 48, 64, 256)
$icon = Join-Path $build 'Setup.ico'

# ICO directory followed by the original PNGs, including the 256px high-DPI icon.
$writer = [IO.BinaryWriter]::new([IO.File]::Create($icon))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$images.Length)
    $offset = 6 + 16 * $images.Length
    $pngs = foreach ($size in $images) {
        $bytes = [IO.File]::ReadAllBytes("$assets\Square44x44Logo.targetsize-$size.png")
        $side = [byte]($size % 256)
        $writer.Write([byte[]]@($side, $side, 0, 0))
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([int]$bytes.Length)
        $writer.Write([int]$offset)
        $offset += $bytes.Length
        ,$bytes
    }
    foreach ($png in $pngs) { $writer.Write([byte[]]$png) }
} finally { $writer.Dispose() }

$options = @(
    '/nologo', '/platform:x64', '/optimize+', '/deterministic+', '/langversion:7.3', '/codepage:65001',
    "/win32manifest:$PSScriptRoot\Setup.manifest", "/win32icon:$icon", "/r:$metadata",
    "/resource:$zip,NoteBoard.zip", "/resource:$PSScriptRoot\Setup.xaml,Setup.xaml",
    "/resource:$assets\Square44x44Logo.targetsize-256.png,Logo.png",
    "$PSScriptRoot\Payload.cs", "$PSScriptRoot\Deployment.cs", "$PSScriptRoot\SetupWindow.cs"
)
foreach ($assembly in 'System.Runtime', 'System.Runtime.WindowsRuntime', 'System.Runtime.InteropServices.WindowsRuntime',
    'System.IO.Compression', 'System.Xaml', 'WPF\WindowsBase', 'WPF\PresentationCore', 'WPF\PresentationFramework') {
    $options += "/r:$fx\$assembly.dll"
}
& $Compiler @options /target:exe /main:NoteBoard.Setup.Tests "/out:$test" "$PSScriptRoot\Tests.cs"
if ($LASTEXITCODE) { throw 'Tests failed to compile.' }
& $test $build
if ($LASTEXITCODE) { throw 'Setup checks failed.' }
& $Compiler @options /target:winexe "/out:$app"
if ($LASTEXITCODE) { throw 'Setup failed to compile.' }
$check = Start-Process -FilePath $app -ArgumentList '--verify' -WindowStyle Hidden -Wait -PassThru
if ($check.ExitCode) { throw "Setup --verify failed: $($check.ExitCode)" }
Write-Output "Verified unsigned installer: $app"
