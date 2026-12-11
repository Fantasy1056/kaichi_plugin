# SNAP 独立宿主（SNAP Standalone）

语言 / Language: **中文** | [English](README.en.md)

把 **SNAP v1.2.4（Kaichi）VST3 效果器** 从宿主软件里“拿出来”，变成一个双击就能用的
**独立程序**：窗口里就是插件原本的界面，并直接接管声卡输入/输出，插上吉他就能弹。

![运行截图](screenshot.png)

---

## 快速开始

1. 双击 `SNAP Standalone.exe`。查找顺序（**根目录 = exe 所在目录**）：
   1. 命令行传入的路径（`"SNAP Standalone.exe" "D:\x\SNAP.vst3"`）
   2. **`根目录\SNAP_v1.2.4_Windows.vst3`** ← 推荐，把插件直接放在 exe 旁边
   3. `根目录\SNAP.vst3`、`根目录\SNAP.vst3\Contents\x86_64-win\SNAP.vst3`
   4. 上次使用过的路径（`settings.ini` 里的 `plugin=`）
   5. 开发目录兜底：`上级目录\SNAP_v1.2.4_Windows.vst3`、`上级目录\test\SNAP.vst3\...`

   所以最省事的用法就是：`SNAP Standalone.exe` 和 `SNAP_v1.2.4_Windows.vst3` 放在同一个文件夹里。
2. 窗口打开后插件界面直接可用（旋钮、踩钉、预设下拉框都正常工作）。
3. 默认使用系统默认录音/播放设备（示例机器上是 Focusrite USB Audio），48 kHz、64 帧缓冲。
   要换设备：工具栏 **音频设置...**。

## 界面说明

| 位置 | 功能 |
| --- | --- |
| **预设 ▸ 载入预设...** | 读取 `*.snappreset`（插件组件 + 控制器的完整状态） |
| **预设 ▸ 保存预设...** | 保存当前音色到 `*.snappreset` |
| **预设 ▸ 恢复出厂参数** | 所有参数回到默认值 |
| **旁通** | 直接输入→输出，不经过插件（排查输入信号最有用） |
| **音频设置...** | 驱动模式（共享/独占/ASIO）、设备、缓冲、采样率；改动后自动重载插件 |
| **输入增益** | -12 … +30 dB，弱拾音器可以顶上去 |
| **语言** | 自动（跟随系统）/ 中文 / English，切换后自动重启生效 |
| **信息** | 插件名/厂商/版本/VST SDK/通道/延迟/参数数量/驱动模式 |
| **状态栏** | 驱动模式 · 采样率 · 缓冲 · 估算延迟 · 输入/峰值保持/输出电平 · CPU · 参数数量 |

## 界面上语言是怎么定的

* 默认 **跟随 Windows 显示语言**（中文系统 → 中文界面，其他 → 英文）。
* 工具栏 **语言** 里可以手动锁定 `中文` / `English`，选择会写进
  `%APPDATA%\SNAP Standalone\settings.ini` 的 `lang=` 项（`auto` / `zh` / `en`）。
* 切换语言会重启程序（插件界面无法原地重建），音色/设备设置不会丢。

## 三种音频模式（音频设置 → 驱动模式）

| 模式 | 实测延迟（48 kHz） | 适用 | 说明 |
| --- | --- | --- | --- |
| **WASAPI 共享** | 64 帧≈15 ms；128 帧≈19 ms；256 帧≈31 ms（宿主估算） | 默认、最稳 | 与其他程序共用声卡，浏览器/播放器可同时出声 |
| **WASAPI 独占** | ≈1 个缓冲（64 帧≈1.3 ms + 设备） | 板载声卡 | 直接占用声卡；需启用「允许应用程序独占控制此设备」 |
| **ASIO** | **≈17 ms**（Focusrite USB ASIO，驱动上报 in 301 + out 397 samples @128 帧） | 录音声卡 | 绕过 Windows 混音器，缓冲由驱动决定 |

> 状态栏的 `≈ xx ms` 是估算：共享/独占按宿主侧缓冲算（不含声卡 AD/DA），ASIO 用驱动上报值。
>
> **降延迟最省事**：共享模式把缓冲从 256 调到 64/128。Focusrite USB ASIO 只支持 128 帧
> （`min=max=pref=128`），想在 ASIO 下改缓冲只能进驱动控制面板。

### ASIO 实测结果（本机）

| 驱动 | 结果 |
| --- | --- |
| **Focusrite USB ASIO** | ✅ PASS — 128 帧，374.8 回调/秒（48000÷128=375，实时），CPU 0.12% |
| **ASIO4ALL v2** | ✅ PASS — 256 帧，184.4 回调/秒 |
| Focusrite Thunderbolt ASIO | ❌ 无对应硬件，`init` 失败，宿主安全返回错误 |
| Realtek ASIO | ❌ 驱动 `init` 内部故障，宿主捕获后安全返回错误 |

实现要点：ASIO 驱动是 `ThreadingModel=Apartment` 的 COM 类，必须在**专用 STA 线程**上创建，
且要**用驱动自己的 CLSID 当 IID** 调 `IClassFactory::CreateInstance`；驱动有两种 vtable 布局
（`0=init` 或 `0=QI,1=AddRef,2=Release,3=init,…`），宿主运行时自动识别；坏驱动用
`[HandleProcessCorruptedStateExceptions]` 兜住，只让启动失败而不会带崩程序。

## 常见问题

### 1. 全是噪音 / 拨弦电平不动（已定位并修复）

`bin\app.log` 的 `audio diag` 行给出过证据：

* **ASIO 驱动谎报采样格式**：按驱动上报的格式读出来是「全为正的小数、样本乱跳」的宽带噪声
  （rms≈0.02）。把送给插件的输入强制静音后输出**严格为 0**，证明那堵噪声完全来自输入数据。
  引擎现在会运行时探测（日志 `asio detect:`），发现 int 数据被当 float 读就自动切到 int32。
* **浮空输入的直流偏移**：接口没有信号时采集端是缓慢漂移的直流（实测 -54 dB 左右），
  高增益音箱模型会把它放大成持续嘶声。输入侧现已加 **~30 Hz 一阶高通（DC 阻断）**，
  远低于吉他低音 E(82 Hz)，不吃音色。

如果更新后**还是**只有嘶声、拨弦没反应，按顺序确认信号到没到声卡：

1. **打开「旁通」**：旁通时宿主把采集到的原始信号直接送到输出。
   拨弦能听到吉他 → 输入正常，问题在插件参数（把 GATE 拧到 -50 左右、Drive/Level 调低）；
   听不到 → 信号没进 Windows，继续往下查。
2. 声卡上：吉他插 **INPUT 1**，**INST** 灯亮，**GAIN** 至少拧到 1/3。
3. **Focusrite Control 2** 里看 Input 1 表头拨弦时是否跳动（证明声卡 ADC 收到了信号）。
4. Windows「设置 → 系统 → 声音 → 输入 → Analogue 1 + 2 → 属性」：未静音、音量 100%
   （宿主实测该端点 100%、未静音）。
5. 宿主状态栏 `输入 / pk`（峰值保持）就是宿主实际拿到的电平：拨弦时 `pk` 应跳到 -30 以上；
   一直停在 -50 左右说明采集端没有信号，与插件无关。

### 2. 切到 ASIO / 独占后没声音？

1. 确认没有别的程序占用声卡（DAW、浏览器、OBS 都会抢 ASIO）。ASIO 是独占的。
2. ASIO 缓冲由驱动决定，改缓冲请点「控制面板...」。
3. 切模式后若程序闪退（个别驱动初始化会崩），下次启动会自动回退共享模式并写日志。

### 3. 独占模式提示 “Exclusive mode rejected”？

需要 `设置 → 系统 → 声音 → 设备 → 属性 → 高级 → 允许应用程序独占控制此设备`；
另外部分专业声卡的 WASAPI 端点本身就不支持独占（Focusrite 就是），这种情况请用共享模式或 ASIO。

## 系统要求

* Windows 10 / 11 x64（已在 Windows 11 10.0.26300 验证）
* .NET Framework 4.8（Win10 1903 之后系统自带，无需安装）
* 任意 WASAPI 设备；麦克风/吉他输入可选（没有输入时以“仅输出 + 静音输入”运行）

## 目录结构

```
SNAP_Standalone\
  bin\SNAP Standalone.exe            ← 主程序
  bin\SNAP Host Diagnostics.exe      ← 命令行自检（加载/建窗口/跑音频/存取状态）
  bin\app.log                        ← 运行日志（加载/尺寸/参数改动/音频统计）
  dist\                              ← 打包好的发布目录（exe + 文档 + 截图）
  build.ps1                          ← 一键重新编译
  src\                               ← 全部源码
  ref\vst3sdk\                       ← VST3 3.8 头文件与参考实现
  test\SNAP.vst3\                    ← 插件 bundle 形式副本
  tools\                             ← 抓头文件、截图、模拟点击等辅助脚本
```

### 源码说明（`src\`）

| 文件 | 作用 |
| --- | --- |
| `Vst3Interop.cs` | VST3 ABI：IID（COM 兼容字节序）、结构体、委托类型 |
| `HostObjects.cs` | 宿主侧 COM 对象（IHostApplication / IComponentHandler / IPlugFrame / IParameterChanges / IEventList / IBStream） |
| `Vst3Host.cs` | 插件生命周期、总线、处理、编辑器视图、状态存取、输入高通 |
| `Wasapi.cs` | WASAPI 共享/独占模式全双工音频引擎 |
| `Asio.cs` / `AsioBackend.cs` | ASIO 引擎（STA 线程、自动识别 vtable 布局与采样格式） |
| `AudioEngineApi.cs` / `AppSettings.cs` / `Localization.cs` | 引擎抽象、设置持久化、中英文案 |
| `MainForm.cs` / `AudioSettingsForm.cs` / `Program.cs` | 界面 |
| `HostTest.cs` | 自检程序（编译成 `SNAP Host Diagnostics.exe`） |
| `Probe*.cs` / `Diag.cs` 等 | 逆向阶段的一次性探针，留作参考 |

## 仓库内容 / 不包含什么

本仓库只放**源码 + 文档**：

* 不含 **SNAP 插件本体**（`SNAP_v1.2.4_Windows.vst3`，版权归 Kaichi）——
  从官方页面下载：<https://kaichi-naito.github.io/website/Plugin.html>
* 不含 **Steinberg VST3 SDK 头文件**（`ref\vst3sdk\`）——运行 `tools\fetch_vst3_ref.ps1` 自动抓取。
* 不含编译产物（`bin\`、`dist\`），用 `build.ps1` 自己生成。

克隆之后：把插件放到 `test\SNAP.vst3\Contents\x86_64-win\SNAP.vst3`（或程序目录），再跑 `build.ps1`。

## 重新编译

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

只用系统自带 .NET Framework 4.8 的 `csc.exe`（C# 5 语法），**不需要** Visual Studio、
.NET SDK、C++ 工具链或联网。`src\Asio.cs` 存在时会自动带 `/define:HAVE_ASIO`。

## 已知限制

* 只针对 **SNAP v1.2.4** 调试通过；别的 VST3 插件理论上也能载入，但没有针对性验证。
* 编辑器按插件报告的固定尺寸显示（SNAP 为 1034×659，不可缩放）。
* 无 MIDI 输入、无离线渲染、无插件扫描列表。
* 改设备/采样率会重载插件（当前音色会丢，先存预设）。
* 切换语言会重启程序。
