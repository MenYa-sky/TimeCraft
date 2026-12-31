# TimeCraft 开发指南

[首页](README.md) · [操作手册](MANUAL.md)

TimeCraft 自有代码采用 [GPL-3.0-only](LICENSE)。新增模块时请在支持 SPDX 的项目清单中使用相同标识符。引入第三方代码或资源时，请保留上游声明并记录来源、版本和许可。

在 Windows x64 上使用 PowerShell 7。下列步骤从仓库根目录执行。三条构建路径可以独立使用。请为每条路径新开终端，避免 GNU 与 MSVC 的链接器参数互相影响。

```powershell
git clone https://github.com/MenYa-sky/TimeCraft.git
Set-Location .\TimeCraft
```

<a id="core"></a>
## 1. 只跑 Rust 核心测试

这条路径只需要 Rust 工具链。若使用 rustup，可在安装好对应版本后离线运行测试。直接使用该版本的 cargo.exe 时省略 `+版本`。

```powershell
rustup toolchain install 1.88.0-x86_64-pc-windows-gnu --profile minimal
$env:CARGO_TARGET_DIR = Join-Path $PWD '.cache\build\rust'
$env:RUSTFLAGS = '-C linker=rust-lld.exe -C linker-flavor=ld.lld -C link-self-contained=yes'
cargo +1.88.0-x86_64-pc-windows-gnu test --manifest-path .\core\Cargo.toml --locked --offline
```

检查时间线库和工作进程两组 `test result`。带 `ignored` 标记的设备测试未执行。此步骤不验证 GPU、WinUI、RAW 解码或导出。

<a id="desktop"></a>
## 2. 正式桌面程序

### 前置条件

- Windows x64、.NET 9 SDK、Visual Studio 的 x64 MSBuild、Windows SDK 及桌面开发组件。检查 `dotnet --list-sdks`。脚本通过 vswhere 查找 MSBuild，也可以给 build.ps1 传入 `-MSBuild` 和完整路径。
- PowerShell 7、Python 3.11 或更高、curl.exe 和支持 zstd 的 tar.exe。首次准备需要下载依赖。项目应放在可写目录中。
- 用 `-ImageCodecs` 指定 TimeCraft 图像解码组件目录。文件要求见[准备脚本](scripts/prepare.ps1)。
- [环境脚本](scripts/environment.ps1)自动查找仓库同级的 DevTools。已有共享环境时，可设置 `TIMECRAFT_DEVTOOLS` 为绝对路径，包含 `Rust\1.88.0-x86_64-pc-windows-gnu\bin`、`MinGW\16.2.0\ucrt64` 和 `MinGW\16.2.0\rt-packages.json`。显式指定后缺少组件会停止。没有共享环境的开发者可保持变量未设置，由准备脚本把缺少的工具下载到项目 `.cache`。
- 视频导出需自行提供可信的 x64 FFmpeg 到 `app\tools\ffmpeg.exe`，检查所需的 H.264、HEVC、AAC 编码器。NVENC 还需要支持目标格式的 GPU 和驱动。

### 首次构建

把示例路径改为实际组件目录。每一步都应成功后再继续。引擎运行资源和编译用源码分两步准备。

```powershell
$py = (Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
& $py --version
pwsh -NoProfile -File .\scripts\prepare.ps1 -Download -ImageCodecs 'D:\Dependencies\ImageCodecs'
if ($LASTEXITCODE) { throw '依赖准备失败' }
& $py -B .\scripts\rtengine.py --download
if ($LASTEXITCODE) { throw '引擎源码准备失败' }
pwsh -NoProfile -File .\scripts\build.ps1 -RebuildEngine -Restore -Python $py
if ($LASTEXITCODE) { throw '构建失败' }
.\app\TimeCraft.exe
```

`prepare.ps1` 准备 RawTherapee 资源与解码组件。`rtengine.py` 按清单准备源码和原生依赖。`build.ps1` 调用显影引擎构建、Rust 测试与发布构建、D3D11 构建、NuGet 锁定恢复和 WinUI 发布。保留整个 `app` 目录及其资源。不要只复制 exe。

- 日常增量构建运行 `pwsh -NoProfile -File .\scripts\build.ps1`。修改显影桥接或上游补丁后重新加 `-RebuildEngine -Python $py`。修改 NuGet 依赖时同步检查锁文件与恢复步骤。
- 出现 `Unexpected TimeCraft image decoder version.` 时用 `Get-FileHash` 检查 DLL，保留校验逻辑。遇到缺少 `camconst.json` 或原生库时，检查 `app\engine`、`app\codecs` 和 `app\native`，确认没有混用旧版本。
- 先在小批自备素材的副本上验证导入、调色、保存与重开工程。再用一段连续固定机位序列测试堆栈、代理重建和短片导出。使用独立输出目录，避免覆盖个人工程。

## GPUI

[实验程序](prototypes/gpui-preview/README.md)与正式程序分开构建。在 x64 Developer PowerShell 中确认 `cl.exe`、`link.exe` 和 Windows SDK 的 `fxc.exe` 可用。以下命令使用 rustup 和 MSVC 工具链，首次运行需要下载 Cargo 依赖。

```powershell
rustup toolchain install 1.101.0-x86_64-pc-windows-msvc --profile minimal
$env:CARGO_TARGET_DIR = Join-Path $PWD '.cache\gpui-078\target'
$env:CARGO_HOME = Join-Path $PWD '.cache\gpui-078\cargo'
$env:GPUI_FXC_PATH = (Get-Command fxc.exe -CommandType Application | Select-Object -First 1).Source
$manifest = '.\prototypes\gpui-preview\Cargo.toml'
cargo +1.101.0-x86_64-pc-windows-msvc test --release --locked --manifest-path $manifest --jobs 3
cargo +1.101.0-x86_64-pc-windows-msvc build --release --locked --manifest-path $manifest --jobs 3
.\.cache\gpui-078\target\release\timecraft-gpui.exe
```

已有共享工具布局的环境可改用 `prototypes\gpui-preview\build.ps1 -Test`。这个入口还依赖共享目录中的 `Toolchains.json` 与 `Scripts\Use-MSVC.ps1`，两者不在仓库里。参见[代理格式、键盘操作与后台验证](prototypes/gpui-preview/README.md)。

<a id="modules"></a>
## 模块入口与回归检查

| 任务 | 入口 | 修改后优先检查 |
| --- | --- | --- |
| 工作台和素材 | [启动](src/App.xaml.cs)、[主窗口](src/MainWindow.xaml)、[素材](src/LibraryWorkspace.cs) | 选择、切换、交接和撤销 |
| 调色与显影 | [照片配方](src/PhotoRecipe.cs)、[显影桥](native/bridge.cc)、[着色器](native/grade.hlsl)、[分层渲染](src/LayerRenderer.cs) | 暗部与星点，拖动和松手后的结果，裁剪后蒙版位置 |
| 批量堆栈 | [批次](src/BatchEngine.cs)、[恢复记录](src/BatchJournal.cs)、[流水线](core/src/stack/batch/pipeline.rs)、[GPU](native/stack.hlsl) | 首尾取片、失败恢复、天空和地景的帧数、异常减窗与流星保护 |
| 延时预览 | [时间线](src/Timeline.cs)、[Rust 接口](core/src/timeline.rs)、[分层测光](src/LayerLight.cs)、[代理缓存](src/ProxyStore.cs) | 关键帧插值、去闪、缓存失效与原片对照 |
| 剪辑与导出 | [剪辑](src/EditTimeline.cs)、[原片回算](src/MasterRender.cs)、[视频导出](src/VideoExport.cs)、[编码](core/src/video.rs) | 剪辑边界、转场、声画时长、字幕与逐帧解码 |
| 工程与任务 | [会话](src/ProjectSession.cs)、[历史与备份](src/ProjectVault.cs)、[撤销](src/UndoHistory.cs)、[任务](src/JobCenter.cs) | 旧工程兼容、重链、异常恢复、取消后重试 |

桌面版本以 [TimeCraft.csproj](src/TimeCraft.csproj) 为准。核心 [Cargo.toml](core/Cargo.toml) 单独计版。Rust 输出包含 [timecraft-core.exe](core/src/main.rs) 和 timecraft_timeline.dll，修改进程参数、二进制数据格式或跨语言接口时需同步检查两端。代理与原片回算应复用同一套配方、帧映射与蒙版坐标。

[验证入口](src/Verification.cs)和[性能场景](src/PerformanceCheck78.cs)里有依赖指定帧号、文件名和私有素材的回归用例。先核对输入条件再运行。[操作手册](MANUAL.md)记录各版验收命令。自有序列可用 `scripts/check-phase5.py` 复核批次记录或带编码前取样的输出，普通导出不会生成这些取样。

建议优先补充可公开的小型合成序列，再验证 GPUI 复用正式调色与蒙版结果、可见窗口下的播放稳定性。提交性能改动时分别提供读盘、显影、堆栈与编码耗时，并注明硬件、分辨率、窗口大小、缓存状态及画质对照方法。
