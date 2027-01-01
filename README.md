# HardwareTaskbar

轻量级 Windows 11 任务栏硬件监控悬浮窗。将 CPU、双显卡（温度 / 显存 / 利用率）、内存、网络速率的实时数据以小号文字嵌入系统任务栏，不打断工作，一眼可读。

![实时硬件数据展示示例](示例图/展示图.png)

## 特性

- **零侵入**：不注入 Explorer、不 Hook 任务栏，透明置顶悬浮窗锚定托盘区，跟随任务栏显隐自动出现/消失
- **数据全面**：CPU 占用与温度、显卡 0/1（显存、温度、利用率，序号与系统一致）、内存（占用率 + 已用/总量）、上下行网速
- **信息克制**：双行紧凑排版，列宽按内容实测自适应，数据刷新不跳动；数值按阈值变色（温度、内存、网速各有一套色阶），异常一眼察觉
- **交互完备**：托盘图标 + 文字右键菜单（设置 / 隐身 / 退出），设置窗口改完即生效
- **全屏友好**：可选"全屏时隐藏"；全屏场景下悬浮窗可用鼠标拖走，位置自动记住
- **开机自启**：以计划任务（schtasks）实现，非注册表 Run 键

## 技术栈

| 项 | 说明 |
|---|---|
| 框架 | C# WPF + .NET 8（net8.0-windows，win-x64，framework-dependent） |
| 硬件读取 | [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) 0.9.6 本地构建（`thirdparty/librehwmonitor`，2 处补丁：ArcticFanController 编译修复、System.Threading.AccessControl 10→8 适配） |
| 网络速率 | PDH 性能计数器 |
| 权限 | 读取 CPU 温度需 ring0 MSR 访问，**以管理员权限运行**（App.manifest 声明 `requireAdministrator`） |

## 快速开始

```powershell
# 右键 HardwareTaskbar.exe → 以管理员身份运行
```

数据文字出现在任务栏右侧（贴托盘区）；文字或托盘图标右键 → 设置 / 隐身 / 退出。

## 配置（config.json）

exe 同目录下的 `config.json`，修改后立即生效（外部编辑同样生效）。

| 字段 | 类型 | 说明 |
|---|---|---|
| `RefreshInterval` | int | 刷新间隔（毫秒），下限 500，默认 1000 |
| `ShowGpu0` / `ShowGpu1` | bool | 显示显卡 0 / 显卡 1 |
| `ShowMemory` | bool | 显示内存列（行 1 占用率，行 2 已用/总量） |
| `ShowCpu` | bool | 显示 CPU（占用 + 温度） |
| `ShowNetwork` | bool | 显示上/下行网速 |
| `FontSize` | double | 字号（10–24） |
| `StartWithWindows` | bool | 开机自启（以计划任务真实状态为准） |
| `HideOnFullscreen` | bool | 前台窗口覆盖整屏时自动隐藏，退出恢复（默认 false） |
| `FullscreenDragLeft` / `FullscreenDragTop` | double? | 全屏态拖动后的位置（程序自动写入） |

### 色阶约定

| 数据 | ≤ 阈值 | 中间 | 高位 |
|---|---|---|---|
| 温度 | 白 | ≥60℃ 黄 | ≥80℃ 红 |
| 内存占用率 | ≤80% 白 | 80–95% 黄 | >95% 红 |
| 网速 | <1MB/s 白 | <5MB/s 蓝 | ≥5MB/s 绿 |
| 读取失败 | `--` / `N/A` 灰（不以 0 冒充有效值） | | |

## 目录结构

```
.
├── HardwareTaskbar.exe   ← 直接运行（framework-dependent，需装 .NET 8 Desktop Runtime）
├── *.dll                 运行时依赖（LHM、RAMSPDToolkit-NDD、DiskInfoToolkit、HidSharp 等）
├── config.json           运行时配置（见上表）
├── Assets/Cursors/       三态光标（任务栏指针手 / 全屏张手 / 按下握拳，缺失时回退系统手型）
├── 示例图/               展示截图
├── src/                  源码工程（MVVM：Services / Models / ViewModels / Views）
└── thirdparty/librehwmonitor/   LHM 0.9.6 已打补丁源码（bin\Release\x64\net8.0 为构建产物）
```

## 构建

```powershell
cd src
dotnet publish -c Release -r win-x64 --self-contained false -o ..
```

> **注意**
> - `HardwareTaskbar.csproj` 以相对路径引用 `..\thirdparty\librehwmonitor\bin\Release\x64\net8.0\` 的 LHM DLL，请勿拆散 `src` 与 `thirdparty` 的相对位置。
> - LHM 以 `<Reference>` 直引时**传递依赖不生效**：`RAMSPDToolkit-NDD`（内存 SPD）、`System.Threading.AccessControl` 等需在 csproj 手动补 `PackageReference`（已配齐，照抄即可）。
> - 内存传感器选择必须按 **Index 精确匹配**（物理 idx0/idx1；虚拟内存"已提交"同名撞车）——按名字 FirstOrDefault 会抓错。

## 许可证

主程序代码 MIT；LHM 及其上游依赖遵循各自许可证（见 `thirdparty/librehwmonitor/LICENSE` 与 `THIRD-PARTY-NOTICES.txt`）。
