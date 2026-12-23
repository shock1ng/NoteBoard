# <img src="Assets/Square44x44Logo.png" alt="" width="36" align="center"> NoteBoard

我曾经是个用 Surface 考研的人，如今已经研究生毕业了。趁着 Vibe Coding 的热度，我也来凑个热闹，动手做点简单、趁手的小工具。

NoteBoard 就是其中一个。我把 OneNote 的笔记本、微软白板的自由画布和 PDF 笔记工具的手写批注做了个简易复刻，放进了同一个 Windows 原生 UWP 应用里。看讲义时可以直接在 PDF 上圈重点，做题时切到画板打草稿，最后再把思路整理到横线笔记本里。

## 详细安装步骤

**[下载 NoteBoard 0.2.0 完整安装包（Windows x64，约 7.7 MiB）](https://github.com/shock1ng/NoteBoard/releases/download/v0.2.0/NoteBoard-0.2.0-x64.zip)** · [查看所有版本](https://github.com/shock1ng/NoteBoard/releases)

**从旧版升级**：先保存并关闭 NoteBoard，备份重要资料。解压安装包后双击 `.msix`，选择“更新”。不要先卸载或重置旧版，以免丢失本地笔记。

首次安装按下面的顺序操作：**确认系统 → 下载并解压 → 核对文件 → 导入证书 → 安装并打开 NoteBoard**。不用下载源码，也不用安装 Visual Studio。

### 第一步：确认电脑适用

1. 按 `Win + I` 打开 Windows 设置，进入 **系统 → 关于**，在“设备规格”下找到 **系统类型**。
2. 如果显示“64 位操作系统，基于 x64 的处理器”，就可以用这个安装包。部分 Surface 使用 ARM 处理器，请以这里的结果为准。本次只提供 x64 包，没有单独的 ARM64 或 32 位安装包。
3. 按 `Win + R`，输入 `winver` 并回车。需要 Windows 11，或 Windows 10 版本 2004（内部版本 19041）及以上。
4. 本版使用自签名证书，首次导入需要本机管理员授权。如果是学校或单位管理的电脑，请先确认允许安装非商店应用。

### 第二步：下载并全部解压

1. 点上方的下载链接。也可以到 [0.2.0 发布页](https://github.com/shock1ng/NoteBoard/releases/tag/v0.2.0)，展开页面底部的 **Assets（附件）**，选择 `NoteBoard-0.2.0-x64.zip`。
2. `Source code (zip)` 和 `Source code (tar.gz)` 是源码，`SHA256SUMS.txt` 是校验文件。**安装只需下载文件名中带 `x64` 的 ZIP。**
3. 在浏览器中按 `Ctrl + J` 打开下载记录，找到刚下载的文件，点“在文件夹中显示”。右键点击 ZIP，选择 **全部解压**，再点 **提取**。不要直接在压缩包预览窗口里安装。
4. 打开解压后的文件夹。请把以下文件保留在一起，尤其不要单独拖走 `.msix` 文件。

| 解压后看到的内容 | 用途 |
| --- | --- |
| `NoteBoard.cer` | 用来核对并信任发布者的公开证书 |
| `NoteBoard-0.2.0-x64.msix` | 真正的应用安装包，不需要找 `setup.exe` |
| `Dependencies` | 三个微软运行库，缺少依赖时使用 |
| `安装说明.txt`、`Markdig.txt` | 离线安装说明和第三方许可 |

如果看不到 `.cer`、`.msix` 等后缀，在 Windows 11 的资源管理器中选择 **查看 → 显示 → 文件扩展名**；Windows 10 则在 **查看** 选项卡中勾选 **文件扩展名**。

### 第三步：核对下载的文件

> 信任这张证书也意味着信任用同一证书签名的其他软件。请确认文件来自 `github.com/shock1ng/NoteBoard`，并且你信任发布者后再继续。下面的命令只读取文件，不会安装软件或更改证书。

1. 在能看到 `NoteBoard.cer` 和 `.msix` 的文件夹里，按 `Alt + D` 选中资源管理器的**地址栏**，输入 `powershell` 并回车。不要输入到右边的搜索框里。
2. 将下面两行命令依次粘贴到打开的 Windows PowerShell 窗口，每行按一次回车。

```powershell
(Get-FileHash -LiteralPath '.\NoteBoard.cer' -Algorithm SHA256).Hash
(Get-FileHash -LiteralPath '.\NoteBoard-0.2.0-x64.msix' -Algorithm SHA256).Hash
```

3. 对照下表核对两行结果。第一行是证书，第二行是安装包。字母大小写不影响结果。**只要有一处不同，就停止安装，重新从发布页下载。** 如果提示“找不到路径”，请确认已经解压，并在正确的文件夹内打开 PowerShell。

| 文件 | 0.2.0 的 SHA-256 校验值 |
| --- | --- |
| `NoteBoard.cer` | `873DC7142415B1541685638FFD999A6A511A94898AF717B3925BDFB2C26432F8` |
| `NoteBoard-0.2.0-x64.msix` | `C36BAA300CCDC86FF8B18D5CB25BF2932C944B2232B58A588BBD0A8A40DF37D6` |
| `NoteBoard-0.2.0-x64.zip`（完整压缩包，供额外核对） | `57633481B3CB76EA36F1BBA3D9AD0B6B9AC14E04E05B2C1C3E6579DCFC675926` |

### 第四步：首次安装时导入证书

如果这台电脑已经信任**同一张证书**，可直接到第五步。第一次安装时，建议先关掉已经打开的应用安装窗口，再按下面的顺序操作。

1. 双击 `NoteBoard.cer`。在“常规”页确认“颁发给”和“颁发者”都是 **Johnnyboard PDF**。这是 NoteBoard 沿用的签名名称。首次导入前，Windows 可能提示这张证书尚未受信任。
2. 点击 **安装证书**，在“证书导入向导”中选择 **本地计算机**，不要选“当前用户”，然后点击 **下一步**。
3. 如果弹出“用户账户控制”，确认是刚才发起的证书导入操作，再选择 **是**。如果要求管理员凭据而你没有，请让电脑管理员协助。
4. 在“证书存储”页面，选中 **将所有的证书都放入下列存储**，再点右侧的 **浏览**。
5. 在列表中选择 **受信任人（Trusted People）**，点 **确定**。有些中文说明也把它称为“受信任的人员”。不要选“受信任的根证书颁发机构”或“受信任的发布者”。
6. 回到向导后，确认“证书存储”显示的是刚才选择的位置。点 **下一步 → 完成**。看到“导入成功”后，点 **确定** 并关闭证书窗口。

### 第五步：安装并确认版本

1. 回到解压目录，双击 **`NoteBoard-0.2.0-x64.msix`**。这次打开的是 Windows 的“应用安装程序”，不是证书向导。
2. 核对应用名 **NoteBoard**，点击 **安装**。如果已装有兼容的旧版本，按钮可能显示 **更新**。不必先卸载旧版。
3. 等进度条完成后，点击 **启动**。如果窗口已关闭，按 `Win` 键，在开始菜单搜索 `NoteBoard` 并打开。
4. 点击 NoteBoard 右上角的齿轮，在设置面板底部确认显示 **版本 0.2.0**。Windows 安装窗口中的 **1.4.53.0** 是程序包版本，两者对应同一次发布。
5. 点击左侧“项目”旁的 **＋ → 新建笔记本**，试着在横线上单击并打字。能正常输入就可以开始使用了。

### 双击没反应或提示缺少运行库怎么办？

**已经安装成功的用户可以跳过这一节。** 如果 Windows 询问用什么应用打开 `.msix`，或者错误信息中出现缺少 `Microsoft.VCLibs`、`Microsoft.NET.Native.Framework` 或 `Microsoft.NET.Native.Runtime`，可以从解压目录一次安装主程序和依赖。

1. 确认第三、四步已经完成，且 `Dependencies` 文件夹和 `.msix` 文件在同一层。**不要进入 `Dependencies` 文件夹。**
2. 在当前文件夹地址栏输入 `powershell` 并回车。使用平时登录 Windows 的账户即可，不需要以其他管理员账户运行。
3. 将下面整段命令一起粘贴，按回车执行。命令只使用压缩包中自带的四个安装文件，不会自动导入证书。

```powershell
$deps = @(
    '.\Dependencies\Microsoft.VCLibs.x64.14.00.appx'
    '.\Dependencies\Microsoft.NET.Native.Framework.2.2.appx'
    '.\Dependencies\Microsoft.NET.Native.Runtime.2.2.appx'
)
Add-AppxPackage -Path '.\NoteBoard-0.2.0-x64.msix' -DependencyPath $deps
```

4. 等待命令执行完毕。如果没有红色报错，窗口回到 `PS ...>` 提示符，就按第五步从开始菜单打开应用。也可以运行下面的命令检查当前账户下的安装状态：

```powershell
Get-AppxPackage -Name JohnnyboardPDF | Select-Object Name, Version, Status
```

本版应显示 `JohnnyboardPDF`、`1.4.53.0` 和 `Ok`。如果没有任何结果，说明当前账户下没有查到该应用。

### 常见安装问题

| 看到的提示 | 如何处理 |
| --- | --- |
| 解压后只有 `.sln`、`src` 或 `Assets` | 这是源码。回到第二步，下载 `NoteBoard-0.2.0-x64.zip`。 |
| 发布者不受信任，或 `0x800B0109` | 按 `Win + R`，输入 `certlm.msc` 并回车，展开“受信任人 → 证书”，查看是否有 `Johnnyboard PDF`。如果之前导入到了“当前用户”，请按第四步重新导入到“本地计算机”。 |
| `0x80073CF3` | 查看错误详情。如果缺少框架，使用上面的依赖安装命令；如果提示架构不符，重新检查第一步；如果提示包冲突，先核对已安装版本。 |
| 文件正在使用，或 `0x80073D02` | 保存工作并关闭 NoteBoard 及错误提示中列出的应用，再重试。 |
| 已安装更高版本，或 `0x80073D06` | 电脑上已有更新的版本。无需降级，也不要为此卸载或重置应用，以免丢失本地笔记。 |
| 设备策略阻止安装 | 请联系设备管理员。不要关闭安全防护或绕过组织策略。 |

仍有问题可以[提交反馈](https://github.com/shock1ng/NoteBoard/issues)，附上 Windows 版本、系统类型、出错步骤和错误代码。截图前请遮住个人文件路径和笔记内容。也可查阅微软的 [MSIX 安装故障排查](https://learn.microsoft.com/zh-cn/windows/msix/msix-troubleshooting-guide)。

## 横线笔记本

在左上角写标题，正文从日期下方开始。选中手形指针后，单击横线格即可输入，回车换行。双击空白处可以放一个独立文本框，按住拖动则移动视图。文字、手绘图形和粘贴的图片可以放在同一页上。

![浅色笔记本：用文字、箭头和两条波形记录声波与频率](docs/images/notebook.png)

## 自由画板

用矩形和箭头串起步骤，再用画笔补充草图。框选或套索选中一组内容后，可以一起移动。常用工具可以在顶部工具栏中拖动排序。

![石墨灰画板：录制声音、分析波形、对比结果三个步骤和展开的工具圆盘](docs/images/board.png)

以上截图由 0.2.0 版界面控件使用示例项目渲染，示例内容不随应用安装。

## 悬浮工具圆盘

拖动带有 NoteBoard 标志的悬浮球可以调整位置。点开后，在圆盘上选工具，点外沿的小箭头调整颜色、粗细和不透明度。工具详情里的“删除”只会将它移出圆盘，之后可以用“＋”加回来。

<p>
  <img src="docs/images/wheel.png" alt="圆盘中的工具与已选扇区" width="205">
  <img src="docs/images/palette.png" alt="直线工具的颜色、粗细、不透明度与删除入口" width="205">
</p>

## PDF 阅读与批注

- 从项目栏的“＋”添加 PDF，或在资源管理器中用 NoteBoard 打开文档。
- 可选择连续滚动或逐页阅读，调整页面预加载数量。阅读时可以用手指平移，用笔或鼠标标注。
- 选择文本工具后，点页面可添加文本框，点已有文本框可修改或删除。
- **备份当前 PDF 批注**会把笔迹、形状、文本框和页码信息保存成 ZIP，不包含原 PDF。
- **导出带批注的副本**会把页面与批注合成图片再写入新 PDF，不修改原文件。副本中的文字不可搜索，链接、表单和批注也不再能单独编辑。

## 保存与恢复

**自动保存**默认开启。编辑笔记本、画板和 PDF 批注后，改动会写入当前资料库。自动保存不会生成独立的 ZIP 备份。

从 **0.2.0** 起，右上角保存图标右下方的小开关与设置同步。蓝色、圆点靠右表示已开启；灰色、圆点靠左表示已关闭。点击小开关可切换，重新开启时会立即保存当前更改。点击保存图标本身或按 `Ctrl+S` 始终可以手动保存，不会改变开关状态。

### 自定义数据保存位置（0.1.19 起）

1. 打开 **设置 → 数据保存位置 → 更改**，选择一个本地文件夹、移动硬盘目录，或 OneDrive 等云盘已同步到本机的文件夹。点击 **应用**。
2. 首次使用新位置时，选择 **复制并切换**。应用会在所选目录中创建 `NoteBoardData`，复制笔记本、画板、图片和 PDF 批注，并保留原资料库。后续自动保存和手动保存都写入新位置。**PDF 原文件需要单独保管。**
3. 换机或重装时，先确保整个 `NoteBoardData` 文件夹已复制或同步完成，再在新设备的设置中选择它或它的上一级目录，点击 **应用 → 打开资料库**。重新打开原 PDF 即可匹配批注。最近打开的 PDF 列表、文件访问权限和界面偏好留在各自设备上。
4. 返回本机时，点击“更改”左侧的 **恢复默认位置** 图标，再点 **应用**。原来和现在的资料库各自独立，切换时不合并、不删除。要合并部分项目，可通过下方 ZIP 备份功能转移。

云端传输由云盘客户端完成。换设备前请先保存并关闭 NoteBoard，等同步结束。避免同时在多台设备编辑同一资料库。检测到已打开的内容文件被修改时，自动保存会暂停；手动保存并确认后，另一版文件会保留在 `Conflicts` 目录中。云盘也会同步删除操作，不能替代独立备份。

### 导出和恢复 ZIP

1. 点击顶栏的文件夹图标，选择 **备份全部项目**。窄窗口下请打开“更多”菜单。也可只备份当前笔记本、画板或 PDF 批注。
2. 把 ZIP 存到应用数据目录以外，例如文档文件夹或移动硬盘。**请另外保管原 PDF**：备份只保存笔迹、形状、文本框等批注，不包含 PDF 原文。后续更改需重新导出备份。
3. 重装后选择 **从备份恢复**，直接选中备份 ZIP，核对项目数量后确认。笔记本和画板以独立项目加入，已有 PDF 批注不会被覆盖。
4. 打开原 PDF。SHA-256 一致时，即使改名也会自动匹配；如果只是文件名和页数相同，应用会先询问，请确认内容和页序一致再套用。

应用保留早期的 `JohnnyboardPDF` 包标识，具体数据路径见[安装说明](docs/安装说明.md)。

## 从源码构建

使用 Visual Studio 2022，安装“通用 Windows 平台开发”工作负载、C# UWP 工具和 Windows SDK `10.0.22621.0`。打开 `JohnnyboardPdf.sln`，还原 NuGet 包，选择 `x64`。调试时可在启用开发者模式的设备上按 `F5`。

也可以在 Visual Studio 开发者 PowerShell 中构建发行包：

```powershell
MSBuild.exe .\JohnnyboardPdf.csproj /restore /m /p:Configuration=Release /p:Platform=x64 /p:GenerateAppxPackageOnBuild=true /p:AppxBundle=Never
```

输出位于 `AppPackages`。源码默认不签名，独立分发需使用与清单发布者匹配的代码签名证书。仓库不包含签名私钥。

### 源码目录

应用入口是 [src/App.xaml.cs](src/App.xaml.cs)，界面版本号在 [src/AppInfo.cs](src/AppInfo.cs)。在 Visual Studio 中展开 `MainPage.xaml` 或 `CreativeCanvas.xaml`，即可查看各自的分部类。

| 目录 | 用途 |
| --- | --- |
| [src/Shell](src/Shell) | 主页面、窗口与全屏、项目切换、保存命令和 PDF 交互 |
| [src/Canvas](src/Canvas) | 横线笔记本、画板、选区和画布工具栏 |
| [src/Tools](src/Tools) | 悬浮工具栏、工具圆盘、画笔预设和形状计算 |
| [src/Pdf](src/Pdf) | PDF 加载、连续排版、批注存储、最近文档与导出 |
| [src/Storage](src/Storage) | 项目索引、缩略图、资料库迁移和备份恢复 |
| [src/Settings](src/Settings) | 设置面板和配色主题 |
| [Brand](Brand)、[Assets](Assets) | 标志原图和生成脚本、应用包使用的图标 |

项目使用 `Microsoft.NETCore.UniversalWindowsPlatform 6.2.14` 和 `Markdig 0.38.0`。参见 [Markdig 第三方许可原文](docs/third-party/Markdig.txt)。
