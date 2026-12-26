# NoteBoard 0.3.7 x64 安装器

普通用户请直接看[安装指南](../docs/安装说明.md)。这里是独立于 UWP 工程的 .NET Framework WPF 安装器源码，以及本机打包脚本。

## 本地构建

1. 在 Windows x64 上准备 Visual Studio 2022 的 Roslyn 编译器、.NET Framework 4.8、Windows SDK `10.0.22621.0`。
2. 先按[根 README](../README.md#从源码构建与打包)生成 Release MSIX。当前目标是应用 `0.3.7`、程序包 `1.4.61.0`。
3. 本机 `CurrentUser\My` 中需要有 `CN=Johnnyboard PDF` 的签名证书及私钥。默认 SHA-1 指纹为 `EA0883FCF8F06D958AA86BD1DB814DBC295D6DE4`；仓库不包含私钥。
4. 在仓库根目录打开 PowerShell：

```powershell
.\installer\Package.ps1 -OutputDirectory .\AppPackages\NoteBoard-0.3.7-release
# 将 packaging.json 中的 ZipHash 填入 installer\Payload.cs 的 ArchiveHash 后再构建安装器。
.\installer\Build.ps1 -Archive .\AppPackages\NoteBoard-0.3.7-release\NoteBoard-0.3.7-x64.zip
```

`Package.ps1` 默认读取 `AppPackages\JohnnyboardPdf_1.4.61.0_x64_Test`，输出到 `AppPackages\NoteBoard-0.3.7-release`。可用 `-PackageDirectory`、`-OutputDirectory`、`-CertificateThumbprint`、`-SignTool`、`-Sdk`、`-TimestampServer` 覆盖。脚本会：

- 核对 MSIX 身份、版本、x64 架构和五项清单依赖；
- 从 `Dependencies\x64` 选出满足最低版本的运行库；
- 核对包内 `ThirdPartyNotices.txt` 与仓库一致；
- 用现有证书签名 MSIX，并做 `signtool verify /pa`；
- 生成含 MSIX、公开证书、五项依赖、第三方许可和中文说明的 ZIP；
- 写出 `packaging.json`，记录真实 ZIP / MSIX / 证书哈希。

`Package.ps1` 必须以 UTF-8 带 BOM 保存，换行保持 CRLF。Windows PowerShell 5.1 读取无 BOM 的脚本时按 ANSI 解码，脚本里的中文会错乱，ZIP 内的安装说明就会写成乱码，哈希也填不进去。

`Build.ps1` 用 `vswhere` 定位编译器，也可传入 `-Compiler` 指定 `csc.exe`。它把 ZIP 原样嵌入 `NoteBoard.zip` 资源，先编译并运行只读测试，再生成 `NoteBoard-0.3.7-x64-Setup.exe`，最后执行 `--verify`。离屏渲染结果在 ZIP 同级的 `obj` 下。

`Build.ps1` 输出的 Setup.exe **未签名**。如需对外分发，请在 `Payload.ArchiveHash` 已更新为最终 ZIP 哈希、且 `Build.ps1` 通过后，再对 EXE 签名并附时间戳，并更新安装说明中的 EXE 哈希。不要覆盖已签名的发布文件。

签名后可把 EXE 哈希补进产物记录，便于发布前核对：

```powershell
$dir = '.\AppPackages\NoteBoard-0.3.7-release'
$setup = Join-Path $dir 'NoteBoard-0.3.7-x64-Setup.exe'
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $setup).Hash
Add-Content -LiteralPath (Join-Path $dir 'SHA256SUMS.txt') -Value "$hash  NoteBoard-0.3.7-x64-Setup.exe"
$json = Get-Content -LiteralPath (Join-Path $dir 'packaging.json') -Raw | ConvertFrom-Json
$json.SetupHash = $hash
$json | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dir 'packaging.json') -Encoding UTF8
```

## 验证与权限

- `Tests.cs` 检查五种安装状态、错误校验值、内嵌文件、临时目录清理、离屏布局，以及部署进行中的窗口行为。测试不会执行安装或修改证书。
- `Setup.exe --verify` 只读检查发布包、证书、界面资源和当前账户的安装状态；成功返回 `0`，不会打开安装界面。
- `Payload.cs` 固定原始 ZIP 和公开证书的 SHA-256。安装器不接受用户传入的包路径或证书路径。
- 首次信任证书需单独授权并明确确认。仅证书操作需要管理员权限；主进程通过 Windows `PackageManager` 为当前账户部署应用和缺失的运行库。
- 开发版受到保护，不会被安装器覆盖。
- 本目录与 `0.3.7` / `1.4.61.0` 配套。更新应用时需同步检查版本、清单依赖、文件名和校验值。

## 部署等待的处理

`PackageManager` 的部署操作有个已知缺陷：异步操作的 RCW 若在操作完成前被回收，释放其原生 COM 引用会导致完成回调不再触发，`await` 永远挂起，而 Windows 那边照常把应用装好。微软在 [CsWinRT#1720](https://github.com/microsoft/CsWinRT/issues/1720) 确认了这一点，并用 [#2607](https://github.com/microsoft/CsWinRT/pull/2607) 让返回的托管任务持有该 RCW；但维护者同时说明**该修复不覆盖 .NET Framework 自带的 WinRT 投影**，也就是本安装器使用的运行时。因此这里必须自己持有操作对象。

三条保险缺一条都可能让界面永远停在“正在安装”：

- `Deployment.BeginInstall` 返回操作本身而不代为等待，由 `SetupWindow` 的**字段**持有它。字段属于窗口对象，整个等待期间都可达；写成 `await manager.AddPackageAsync(...)` 的临时量则不会被提升进状态机，托管侧无人引用。`await` 之后再 `GC.KeepAlive` 兜底。
- 每秒一次的 `DispatcherTimer` 独立复核 `PackageManager` 的注册结果。即使完成回调没能回到界面，只要包已注册就会显示“安装完成”。
- 部署进行中不再禁用取消按钮，也不再阻止关窗。此时 Windows 仍在读取解出的包，`Payload.Retain` 会保留临时目录，避免删掉正在使用的文件。

## 依赖

| 包 | 最低版本 | ZIP 内文件 |
| --- | --- | --- |
| Microsoft.UI.Xaml.2.8 | 8.2501.31001.0 | `Microsoft.UI.Xaml.2.8.appx` |
| Microsoft.NET.Native.Framework.2.2 | 2.2.29512.0 | `Microsoft.NET.Native.Framework.2.2.appx` |
| Microsoft.NET.Native.Runtime.2.2 | 2.2.28604.0 | `Microsoft.NET.Native.Runtime.2.2.appx` |
| Microsoft.VCLibs.140.00 | 14.0.33519.0 | `Microsoft.VCLibs.x64.14.00.appx` |
| Microsoft.VCLibs.140.00.UWPDesktop | 14.0.33728.0 | `Microsoft.VCLibs.x64.14.00.Desktop.appx` |
