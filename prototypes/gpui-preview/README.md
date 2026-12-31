# TimeCraft　GPUI 代理预览技术验证

本原型的自有代码采用 [GPL-3.0-only](../../LICENSE)。GPUI 框架和其他依赖保留各自的许可证。

原型与正式 WinUI 3 程序独立。用于观察真实堆栈代理在 Windows 下的读片、曝光响应、缩放和连续播放。只读取序列。不启动显影、堆栈、去闪或视频编码，不修改原片、代理、配方和工程。

## 使用

从[项目构建指南](../../DEVELOPMENT.md)选择适用的构建方式，启动编译出的 `timecraft-gpui.exe`。若程序所在目录或上一级有唯一的已完成 `星空序列-*` 文件夹，就会自动载入。也可以点「打开序列」，或把整个代理文件夹拖到程序图标上。

- 优先读取 `frames.jsonl`，使用其中的顺序、帧率和中心原片名。普通 JPEG 文件夹按文件名称升序排列，默认 30 fps。单个代理上限 1200 万像素。
- 拖动底部时间线定位，空格播放或暂停。左右方向键逐帧，Home 和 End 到首尾。最后一帧再次播放会从头开始。
- 滚轮围绕鼠标缩放，拖动画面平移，双击在适合窗口与 100% 之间切换。F 适合窗口，数字 1 按代理像素与屏幕物理像素一一对应显示。
- 拖动曝光滑块或用加减键微调，反斜杠键切换原始代理与调整后的预览，数字 0 重置。曝光范围 ±3 EV，全序列共用同一数值。下方的 12 张缩略图始终显示未调色的代理，便于定位。

## 实现与范围

共享 Rust MSVC 工具链编译。GPUI 0.3.0 使用 Windows D3D11 后端。JPEG 在后台用 CPU 解码，曝光使用 sRGB 转线性光后的查找表，准备 BGRA 纹理和抽样亮度直方图。平移、缩放沿用当前纹理。切换帧或曝光后上传新纹理，并请求 GPUI 在旧场景释放后回收。预读最多 5 帧，前台请求与预读共用 3 个并发位置，另外有一条按顺序生成缩略图的任务。拖动后只显示与当前序列、帧号和曝光值匹配的结果。慢帧会延长播放时间，保持源帧顺序。

该验证只覆盖 JPEG 代理与单项曝光。8 位代理中截掉的高光无法通过曝光还原。这里没有接入正式项目的高精度调色、蒙版、关键帧、音频或 RAW 引擎。播放器速率是画面更新的统计，显示器实际呈现时间需要另测。

## 构建

以下脚本供已配置共享工具目录的开发者使用。没有共享目录时请按[标准 MSVC 环境构建](../../DEVELOPMENT.md#gpui)。

在仓库根目录使用全新的 PowerShell 7.2 或更高版本进程。共享工具默认从项目同级 `DevTools` 读取，可用进程变量 `AI_STUDIO_DEVTOOLS` 指向绝对路径。使用 `Rust\1.101.0-x86_64-pc-windows-msvc`、共享 `Scripts\Use-MSVC.ps1`、x64 MSVC 和带 fxc 的 Windows SDK。原有 Rust GNU 工具链仍用于正式程序。

```powershell
pwsh -NoProfile -File .\prototypes\gpui-preview\build.ps1 -Test
pwsh -NoProfile -File .\prototypes\gpui-preview\build.ps1 -Offline -CheckOnly
```

首次构建按提交的 Cargo.lock 下载依赖。缓存齐备后构建和测试也可加 `-Offline`。Cargo 的下载、目标目录和临时文件在项目 `.cache\gpui-078`，计入本项目 8 GB 开发缓存。临时环境只影响构建子进程。成功后程序位于 `.cache\gpui-078\target\release\timecraft-gpui.exe`。

## 后台实测

指定 JPEG 目录、一个尚不存在的结果目录和帧数。测试使用隐藏窗口，在应用内部派发输入，不操作系统鼠标或键盘。样本需包含至少两张照片，首帧中部须有可随曝光改变的内容。

```powershell
$exe = Resolve-Path .\.cache\gpui-078\target\release\timecraft-gpui.exe
$seq = Resolve-Path D:\Samples\ProxySequence
$dest = Join-Path $seq.Path '..' ('GPUI实测-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$run = Start-Process -FilePath $exe.Path -ArgumentList @(('"'+$seq.Path+'"'), '--verify', ('"'+$dest+'"'), '--frames', '120') -WindowStyle Hidden -Wait -PassThru
if ($run.ExitCode -ne 0) { throw "验证失败，请检查 $dest" }
```

每次验证创建新的输出目录。保存适合窗口、曝光、100% 拖动和时间线定位的 PNG 截图，并记录 `interaction.csv`、`frames.csv` 和 `metrics.json`。检查原始代理与调整后画面的往返切换，统计 24 次曝光和 20 次定位的响应。验证从首帧开始，以 +1 EV 播放指定数量的代理，最多到序列末尾。每帧对照 960 处画布像素和当前待绘纹理，核查滚动的帧号和像素结果。耗时计入后台 JPEG 解码、曝光、纹理上传、绘制及 GPU 同步读回。正常播放无需同步读回，不能直接用该测量推算正式工作台或显示器上的帧率。
