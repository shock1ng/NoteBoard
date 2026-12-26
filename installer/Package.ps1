param(
    [string]$PackageDirectory,
    [string]$OutputDirectory,
    [string]$CertificateThumbprint = 'EA0883FCF8F06D958AA86BD1DB814DBC295D6DE4',
    [string]$SignTool,
    [string]$Sdk = '10.0.22621.0',
    [string]$TimestampServer = 'http://timestamp.digicert.com'
)

# Keep this file saved as UTF-8 with a BOM. Windows PowerShell 5.1 reads a
# BOM-less script as ANSI, which turns the Chinese instructions below into
# mojibake and breaks the $certHash / $msixHash placeholders next to them.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repo = Split-Path -Parent $PSScriptRoot
if (!$PackageDirectory) { $PackageDirectory = Join-Path $repo 'AppPackages\JohnnyboardPdf_1.4.59.0_x64_Test' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo 'AppPackages\NoteBoard-0.3.5-release' }
$PackageDirectory = (Resolve-Path -LiteralPath $PackageDirectory).Path
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$staging = Join-Path $OutputDirectory 'staging'
$zipPath = Join-Path $OutputDirectory 'NoteBoard-0.3.5-x64.zip'
$msixPath = Join-Path $staging 'NoteBoard-0.3.5-x64.msix'
$expectedCertificateHash = '873DC7142415B1541685638FFD999A6A511A94898AF717B3925BDFB2C26432F8'

if (Test-Path -LiteralPath $zipPath) { throw "Output already exists: $zipPath. Choose a new -OutputDirectory." }
if ((Test-Path -LiteralPath $staging) -and (Get-ChildItem -LiteralPath $staging -Force | Select-Object -First 1)) {
    throw "Staging already exists: $staging. Choose a new -OutputDirectory."
}

function Read-AppxManifest([string]$path) {
    $archive = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $entry = $archive.GetEntry('AppxManifest.xml')
        if (!$entry) { throw "Missing AppxManifest.xml: $path" }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $archive.Dispose() }
}

function Get-Sha256([string]$path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash
}

function Get-EntryBytes($archive, [string]$name) {
    $entry = $archive.GetEntry($name)
    if (!$entry) { throw "Missing package entry: $name" }
    $memory = [IO.MemoryStream]::new()
    try {
        $stream = $entry.Open()
        try { $stream.CopyTo($memory) } finally { $stream.Dispose() }
        $memory.ToArray()
    } finally { $memory.Dispose() }
}

function Add-ZipFile($archive, [string]$file, [string]$entryName) {
    $entry = $archive.CreateEntry($entryName.Replace('\', '/'), [IO.Compression.CompressionLevel]::Optimal)
    $entry.LastWriteTime = (Get-Item -LiteralPath $file).LastWriteTime
    $source = [IO.File]::OpenRead($file)
    try {
        $target = $entry.Open()
        try { $source.CopyTo($target) } finally { $target.Dispose() }
    } finally { $source.Dispose() }
}

$msixSource = Get-ChildItem -LiteralPath $PackageDirectory -Filter '*.msix' -File | Select-Object -First 1
if (!$msixSource) { throw "No MSIX found in $PackageDirectory" }
$manifest = Read-AppxManifest $msixSource.FullName
$identity = $manifest.Package.Identity
if ($identity.Name -ne 'JohnnyboardPDF' -or $identity.Publisher -ne 'CN=Johnnyboard PDF' -or
    $identity.Version -ne '1.4.59.0' -or $identity.ProcessorArchitecture -ne 'x64') {
    throw "Unexpected package identity: $($identity.Name) $($identity.Version) $($identity.ProcessorArchitecture)"
}

$dependencySource = Join-Path $PackageDirectory 'Dependencies\x64'
$dependencyFiles = Get-ChildItem -LiteralPath $dependencySource -Filter '*.appx' -File
$dependencies = @()
foreach ($dependency in @($manifest.Package.Dependencies.PackageDependency)) {
    $match = @($dependencyFiles | Where-Object {
        $m = (Read-AppxManifest $_.FullName).Package.Identity
        $m.Name -eq $dependency.Name -and $m.Publisher -eq $dependency.Publisher -and
        $m.ProcessorArchitecture -eq 'x64' -and [Version]$m.Version -ge [Version]$dependency.MinVersion
    })
    if ($match.Count -ne 1) { throw "Expected one x64 dependency for $($dependency.Name), found $($match.Count)." }
    $m = (Read-AppxManifest $match[0].FullName).Package.Identity
    $dependencies += [pscustomobject]@{ Name = $m.Name; Version = $m.Version; File = $match[0].Name }
}
if ($dependencies.Count -ne 5) { throw "Expected five manifest dependencies, found $($dependencies.Count)." }

$notices = Join-Path $repo 'Assets\Notebook\ThirdPartyNotices.txt'
$noticesHash = Get-Sha256 $notices
$packageArchive = [IO.Compression.ZipFile]::OpenRead($msixSource.FullName)
try {
    $embedded = Get-EntryBytes $packageArchive 'Assets/Notebook/ThirdPartyNotices.txt'
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $embeddedHash = [BitConverter]::ToString($sha.ComputeHash($embedded)).Replace('-', '')
    } finally { $sha.Dispose() }
    if ($embeddedHash -ne $noticesHash) { throw 'ThirdPartyNotices.txt differs from the packaged editor notices.' }
} finally { $packageArchive.Dispose() }

$cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
if (!$cert.HasPrivateKey) { throw 'Signing certificate has no private key in CurrentUser\My.' }
if ($cert.Subject -ne 'CN=Johnnyboard PDF') { throw "Unexpected certificate subject: $($cert.Subject)" }
$now = Get-Date
if ($cert.NotBefore -gt $now -or $cert.NotAfter -le $now) { throw 'Signing certificate is not currently valid.' }
$publicBytes = $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert)
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $certHash = [BitConverter]::ToString($sha.ComputeHash($publicBytes)).Replace('-', '')
} finally { $sha.Dispose() }
if ($certHash -ne $expectedCertificateHash) { throw "Certificate SHA-256 mismatch: $certHash" }

if (!$SignTool) { $SignTool = "${env:ProgramFiles(x86)}\Windows Kits\10\bin\$Sdk\x64\signtool.exe" }
if (!(Test-Path -LiteralPath $SignTool)) { throw "signtool.exe not found: $SignTool. Provide -SignTool." }

$null = New-Item -ItemType Directory -Force -Path $staging
$null = New-Item -ItemType Directory -Force -Path (Join-Path $staging 'Dependencies')
Copy-Item -LiteralPath $msixSource.FullName -Destination $msixPath
[IO.File]::WriteAllBytes((Join-Path $staging 'NoteBoard.cer'), $publicBytes)
Copy-Item -LiteralPath $notices -Destination (Join-Path $staging 'ThirdPartyNotices.txt')
foreach ($dependency in $dependencies) {
    Copy-Item -LiteralPath (Join-Path $dependencySource $dependency.File) -Destination (Join-Path $staging "Dependencies\$($dependency.File)")
}

& $SignTool sign /fd SHA256 /sha1 $CertificateThumbprint /tr $TimestampServer /td SHA256 $msixPath
if ($LASTEXITCODE) { throw "signtool sign failed: $LASTEXITCODE" }
& $SignTool verify /pa /v $msixPath
if ($LASTEXITCODE) { throw "signtool verify failed: $LASTEXITCODE" }

$msixHash = Get-Sha256 $msixPath
$dependencyLines = ($dependencies | ForEach-Object { "    '.\Dependencies\$($_.File)'" }) -join ",`r`n"
$instructions = @"
NoteBoard 0.3.5 手动安装说明（Windows x64）

应用内版本：0.3.5
Windows 程序包版本：1.4.59.0
适用系统：Windows 11，或 Windows 10 版本 2004（内部版本 19041）及以上。

一、核对文件

在解压后的文件夹地址栏输入 powershell，回车，执行：

    Get-FileHash .\NoteBoard.cer -Algorithm SHA256
    Get-FileHash .\NoteBoard-0.3.5-x64.msix -Algorithm SHA256

证书 SHA-256：$certHash
MSIX SHA-256：$msixHash

有任何不一致就停止安装。自签名发布者 Johnnyboard PDF 的信任范围包括该证书签名的其他软件；请先确认来源可信。

二、首次信任证书

1. 双击 NoteBoard.cer，确认颁发给 Johnnyboard PDF。
2. 安装证书 → 本地计算机 → 下一步，按系统提示确认管理员权限。
3. 将所有的证书都放入下列存储 → 浏览 → 受信任人（Trusted People）→ 确定。
4. 下一步 → 完成。不要选择“受信任的根证书颁发机构”。

三、安装或更新

1. 已安装旧版时，先保存并关闭 NoteBoard，备份重要资料，再双击 NoteBoard-0.3.5-x64.msix 选择“更新”。
2. 首次安装直接双击 MSIX，选择“安装”。
3. 如果缺少运行库或出现 0x80073CF3，在当前文件夹打开 Windows PowerShell，执行：

`$deps = @(
$dependencyLines
)
Add-AppxPackage -Path '.\NoteBoard-0.3.5-x64.msix' -DependencyPath `$deps

4. 安装后在开始菜单搜索 NoteBoard。右上角设置中应显示 0.3.5。

四、备份提醒

升级、卸载或换机前，请使用左上角“文件 → 备份与恢复 → 备份全部项目”，把 ZIP 保存到应用数据目录以外。
PDF 备份只包含批注，不包含原 PDF；请另行保管原文件。笔记可另存为 TXT、Markdown、HTML、PDF 或 PNG。

完整说明见仓库 docs/安装说明.md。第三方许可见 ThirdPartyNotices.txt。
"@
$instructions = $instructions.Replace("`r`n", "`n").Replace("`n", "`r`n")
[IO.File]::WriteAllText((Join-Path $staging '安装说明.txt'), $instructions, [Text.UTF8Encoding]::new($false))

$zipStream = [IO.File]::Create($zipPath)
try {
    $archive = [IO.Compression.ZipArchive]::new($zipStream, [IO.Compression.ZipArchiveMode]::Create)
    try {
        Add-ZipFile $archive $msixPath 'NoteBoard-0.3.5-x64.msix'
        Add-ZipFile $archive (Join-Path $staging 'NoteBoard.cer') 'NoteBoard.cer'
        Add-ZipFile $archive (Join-Path $staging 'ThirdPartyNotices.txt') 'ThirdPartyNotices.txt'
        Add-ZipFile $archive (Join-Path $staging '安装说明.txt') '安装说明.txt'
        foreach ($dependency in $dependencies) {
            Add-ZipFile $archive (Join-Path $staging "Dependencies\$($dependency.File)") "Dependencies/$($dependency.File)"
        }
    } finally { $archive.Dispose() }
} finally { $zipStream.Dispose() }

$result = [pscustomobject]@{
    Version = '0.3.5'
    PackageVersion = '1.4.59.0'
    Setup = (Join-Path $OutputDirectory 'NoteBoard-0.3.5-x64-Setup.exe')
    SetupHash = $null
    Zip = $zipPath
    ZipHash = (Get-Sha256 $zipPath)
    Msix = $msixPath
    MsixHash = $msixHash
    CertificateHash = $certHash
    Dependencies = $dependencies
}
$result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'packaging.json') -Encoding UTF8
$sums = @(
    "$($result.ZipHash)  NoteBoard-0.3.5-x64.zip"
    "$msixHash  NoteBoard-0.3.5-x64.msix"
    "$certHash  NoteBoard.cer"
)
# The installer embeds this archive, so its own hash belongs here too.
if (Test-Path -LiteralPath $result.Setup) {
    $result.SetupHash = Get-Sha256 $result.Setup
    $sums = @("$($result.SetupHash)  NoteBoard-0.3.5-x64-Setup.exe") + $sums
    $result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'packaging.json') -Encoding UTF8
}
[IO.File]::WriteAllLines((Join-Path $OutputDirectory 'SHA256SUMS.txt'), $sums, [Text.UTF8Encoding]::new($false))
$result | Format-List
Write-Output "Staged and signed: $zipPath"
