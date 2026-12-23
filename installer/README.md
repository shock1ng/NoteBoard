# NoteBoard x64 安装器

普通用户请直接看[安装指南](../docs/安装说明.md)。这里是独立于 UWP 工程的 .NET Framework WPF 安装器源码。

## 本地构建

1. 在 Windows x64 上准备 Visual Studio 2022 的 Roslyn 编译器、.NET Framework 4.8、Windows SDK `10.0.22621.0`。
2. 从 [0.2.0 发布页](https://github.com/shock1ng/NoteBoard/releases/tag/v0.2.0) 下载原始 ZIP → 放入独立的 `AppPackages\SetupBuild` 目录 → 不要解压或重新打包。
3. 在仓库根目录打开 PowerShell → 运行：

```powershell
.\installer\Build.ps1 -Archive .\AppPackages\SetupBuild\NoteBoard-0.2.0-x64.zip
```

脚本用 `vswhere` 定位编译器，也可传入 `-Compiler` 指定 `csc.exe`。离屏渲染结果在 ZIP 同级的 `obj` 下。输出的 `NoteBoard-0.2.0-x64-Setup.exe` **未签名**，请勿覆盖已签名的发布文件。发布版另行签名并附时间戳，私钥不在仓库中。

## 验证与权限

- `Tests.cs` 检查五种安装状态、错误校验值、内嵌文件、临时目录清理及离屏布局。测试不会执行安装或修改证书。
- `Setup.exe --verify` 只读检查发布包、证书、界面资源和当前账户的安装状态；成功返回 `0`，不会打开安装界面。
- `Payload.cs` 固定原始 ZIP 和公开证书的 SHA-256。安装器不接受用户传入的包路径或证书路径。
- 首次信任证书需单独授权并明确确认。仅证书操作需要管理员权限；主进程通过 Windows `PackageManager` 为当前账户部署应用和缺失的运行库。
- 本目录与 `0.2.0` 发布包配套。更新应用时需同步检查版本、清单依赖、文件名和校验值。
