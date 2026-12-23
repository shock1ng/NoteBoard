# <img src="Assets/Square44x44Logo.png" alt="" width="36" align="center"> NoteBoard

NoteBoard 是一款 Windows 原生 UWP 笔记应用。你可以在横线上打字，在画板上画出思路，也可以直接给 PDF 做手写批注。三种项目都在左侧列表里，切换时不用离开当前窗口。

**[下载 0.1.17 完整安装包（x64）](https://github.com/shock1ng/NoteBoard/releases/download/v0.1.17/NoteBoard-0.1.17-x64.zip)** · [安装说明](docs/安装说明.md) · [所有版本](https://github.com/shock1ng/NoteBoard/releases)

> 适用于 Windows 10 版本 2004（内部版本 19041）及以上的 x64 电脑和 Windows 11 x64 电脑。这是自签名安装包，首次安装前需核对并信任发布证书。无需安装 Visual Studio。

## 横线笔记本

在左上角写标题，正文从日期下方开始。选中手形指针后，单击横线格即可输入，回车换行。双击空白处可以放一个独立文本框，按住拖动则移动视图。文字、手绘图形和粘贴的图片可以放在同一页上。

![浅色笔记本：用文字、箭头和两条波形记录声波与频率](docs/images/notebook.png)

## 自由画板

用矩形和箭头串起步骤，再用画笔补充草图。框选或套索选中一组内容后，可以一起移动。常用工具可以在顶部工具栏中拖动排序。

![石墨灰画板：录制声音、分析波形、对比结果三个步骤和展开的工具圆盘](docs/images/board.png)

以上截图由 0.1.17 版界面控件使用示例项目渲染，示例内容不随应用安装。

## 悬浮工具圆盘

拖动带有 NoteBoard 标志的悬浮球可以调整位置。点开后，在圆盘上选工具，点外沿的小箭头调整颜色、粗细和不透明度。工具详情里的“删除”只会将它移出圆盘，之后可以用“＋”加回来。

<p>
  <img src="docs/images/wheel.png" alt="圆盘中的工具与已选扇区" width="205">
  <img src="docs/images/palette.png" alt="直线工具的颜色、粗细、不透明度与删除入口" width="205">
</p>

## PDF 阅读与批注

- 从项目栏的“＋”添加 PDF，或在资源管理器中用 NoteBoard 打开文档。
- 可选择连续滚动或逐页阅读，调整页面预加载数量。阅读时可以用手指平移，用笔或鼠标标注。
- **备份批注**会把原始墨迹和页码信息保存成 ZIP，不包含原 PDF。
- **导出带批注的副本**会把页面与墨迹合成图片再写入新 PDF，不修改原文件。副本中的文字不可搜索，链接、表单和批注也不再能单独编辑。

## 安装与数据

1. 下载上方的 `NoteBoard-0.1.17-x64.zip` 并全部解压。GitHub 自动提供的源码压缩包不是安装包。
2. 首次安装请按[安装说明](docs/安装说明.md)核验证书，确认信任发布者后将其导入“本地计算机 → 受信任的人员”。
3. 双击 `NoteBoard-0.1.17-x64.msix` 安装。若系统提示缺少框架，请用说明中的依赖安装命令。

项目和批注保存在本机。卸载或重置应用前请备份重要资料。应用保留早期的 `JohnnyboardPDF` 包标识，设置中显示的产品版本为 `0.1.17`，Windows 显示的程序包版本为 `1.4.50.0`。

## 从源码构建

使用 Visual Studio 2022，安装“通用 Windows 平台开发”工作负载、C# UWP 工具和 Windows SDK `10.0.22621.0`。打开 `JohnnyboardPdf.sln`，还原 NuGet 包，选择 `x64`。调试时可在启用开发者模式的设备上按 `F5`。

也可以在 Visual Studio 开发者 PowerShell 中构建发行包：

```powershell
MSBuild.exe .\JohnnyboardPdf.csproj /restore /m /p:Configuration=Release /p:Platform=x64 /p:GenerateAppxPackageOnBuild=true /p:AppxBundle=Never
```

输出位于 `AppPackages`。源码默认不签名，独立分发需使用与清单发布者匹配的代码签名证书。仓库不包含签名私钥。

| 文件 | 用途 |
| --- | --- |
| `MainPage.*` | 项目切换、PDF 阅读、全屏和设置 |
| `CreativeCanvas.*` | 横线笔记本、画板、选择和工具栏 |
| `RadialInkMenu.*` | 悬浮球、工具圆盘和笔触参数 |
| `InkStore.cs`、`AnnotatedPdfExporter.cs` | 批注存储、备份和 PDF 导出 |
| `WorkspaceProjectLibrary.cs` | 本地项目、缩略图与存档 |
| `Brand/NoteBoard.png`、`New-PackageAssets.ps1` | 应用标志原图及图标生成脚本 |

项目使用 `Microsoft.NETCore.UniversalWindowsPlatform 6.2.14` 和 `Markdig 0.38.0`。参见 [Markdig 第三方许可原文](docs/third-party/Markdig.txt)。
