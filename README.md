# PS工具箱（原 JiyuBox）

> 面向课堂电脑（极域电子教室 2016 / 2021 v6 学生端）的桌面辅助工具箱。
> **只冻结，不杀进程；所有窗口改动都可一键还原。**
> C# / WPF（.NET 8）+ Win32 互操作 · 单文件免安装 · 目标机不需要装 .NET 运行时
> 当前版本：**v0.4.0**（2026-12-25 更新：新增「强制退出目标」「同学机」；本次只出 2016/2021 两个超级置顶版）

---

## 1. 它能做什么

| 功能 | 说明 | 快捷键 |
| --- | --- | --- |
| 环境识别 | 三层识别相关进程（进程名 / 安装目录 / 厂商信息），读版本、判断全屏广播与黑屏安静 | — |
| 窗口化屏幕 | 把全屏广播改成可拖动、可缩放的普通窗口，同时能看老师画面 | `Ctrl+Alt+W` |
| 退出黑屏 | 隐藏黑屏窗口并尝试关闭，不结束相关进程 | `Ctrl+Alt+B` |
| 解除输入锁 | **链头低级键鼠钩子直接放行** + `TDKeybd` 驱动 IOCTL `0x220000` + `BlockInput(FALSE)` / `ClipCursor(NULL)` | 按钮 |
| 冻结 / 解冻目标 | `NtSuspendProcess` / `NtResumeProcess`（失败自动退化为逐线程挂起），**不杀进程**；冻结时连带守护进程一起冻，之后持续守护（被外部恢复的会再次冻结），并把全屏广播窗口顺手窗口化 | `Ctrl+Alt+P` |
| 强制退出目标 | 结束整组相关进程（TerminateProcess；被拦时退化为逐线程 TerminateThread），并开启「退出守护」：每秒复查、复活的进程再次结束；再点一次停止守护 | 按钮 |
| 同学机 | 按极域 DMOC UDP 协议（默认端口 4705）向同学机发消息 / 执行命令 / 关机 / 重启；目标支持单 IP、末段范围、/24，多个用 ; 分隔 | — |
| 全部还原 | 还原窗口样式、恢复进程、停止输入解锁 | 托盘菜单 |
| 防截屏 | 本程序窗口对教师端截屏隐身（`WDA_EXCLUDEFROMCAPTURE`，Win10 2004+） | — |

**明确不做**：结束教师端进程、删除安装目录、卸载驱动、注入教师端、任何针对其他同学机器的操作。

### 1.1 v0.3.0 修了什么（对应 10:14–10:22 那份日志）

| 现象 | 根因 | 修法 |
| --- | --- | --- |
| 日志里挂起 4 个进程（含 `ProcHelper64.exe`）、`TDKeybd IOCTL 0x220000=TRUE 成功`，键鼠还是锁着 | **钩子回调写错了**：v0.2.0 的低级钩子回调里调用了 `CallNextHookEx` —— 链继续走到极域的钩子，由它吞掉按键；而且钩子线程没有消息泵，回调根本没机会被调用。`TDKeybd` 驱动那条线（防 Ctrl+Alt+Del）其实已经放行成功 | 钩子回调改为**直接 `return 0` 且不调用 `CallNextHookEx`**：链在此截断，按键/鼠标直接交给目标窗口；钩子线程加 `PeekMessage/DispatchMessage` 消息泵使回调真正执行；每 300ms 重挂一次保证始终排在极域前面（同 WH_KEYBOARD_LL + WH_MOUSE_LL，另加 `ClipCursor(NULL)`） |
| 挂起后仍感觉“没用” | ① 输入锁还生效，所以挂起后依然不能操作；② 全屏广播窗口停在最后一帧，仍盖住桌面 | 输入解锁修好；挂起成功后自动把广播窗口窗口化；冻结守护除发现新进程外，还会用线程挂起计数核验，被外部恢复的进程会**再次冻结** |

> 新增 HookLab 回归测试（`tests/HookLab`）：模拟极域“吞键”的低级键盘钩子 + 本工具链头钩子，断言“只有阻断钩子时按键收不到；启用解除输入锁后按键能到达窗口”。已跑通 PASS。
### 1.2 v0.4.0 新增了什么

**强制退出目标（结束进程）**
- 对三层发现出的整组相关进程（StudentMain / MasterHelper / GATESRV / ProcHelper64 等）调用 `TerminateProcess`；被保护时退化为逐线程 `TerminateThread`（极域老版本会拦 NtTerminateProcess，但很少拦线程终止）。
- 结束后进入「退出守护」：每秒复查，凡是重新出现的相关进程立即再次结束，直到再点一次「停止退出守护」。这能压住 GATESRV 这类被服务管理器重新拉起的守护。
- 点「全部还原」或退出程序会自动停止退出守护。

**同学机（UDP）**
- 使用公开协议分析（ht0Ruial/Jiyu_udp_attack 的 DMOC 包模板）：极域学生端对 UDP 包不做来源校验，默认端口 4705。
- 四种动作：发消息（文本写在偏移 56，UTF-16LE）、执行命令（写在偏移 578，模板自带 `cmd.exe /c`）、关机、重启（固定包）。
- 目标 IP 支持 `192.168.1.10`、`192.168.1.10-30`、`192.168.1.10-192.168.1.30`、`192.168.1.0/24`，多个目标用 `;` 或 `,` 分隔。
- UDP 单向发送，没有回执；发送成功只代表包已发出，不保证对方执行。消息/命令长度按包模板截断（消息约 449 字、命令约 164 字）。

---

## 2. 本次只出两个超级置顶版

构建产物在 `dist/`，本次只生成 2016 / 2021 两个 UIAccess（超级置顶）目录：

| 目录 | 适用 | 差别 |
| --- | --- | --- |
| `PS工具箱-2016-UIAccess` | 标准模式 2016 | 需要签名 + 装到 `C:\Program Files\PS工具箱` |
| `PS工具箱-2021-UIAccess` | 标准模式 2021 (v6) | 同上 |

- 两包程序完全一样，区别只有 `config.json` 里的 `Preset` 和 `adapter.json` 里的进程名。
- 只要超级置顶版：`.\scripts\build.ps1 -UiAccessOnly`（便携版 `-PortableOnly` 仍可手动构建，本次不发）。

### 2.1 UIAccess 版部署（必须）

UIAccess 是 Windows 的安全机制，三个条件缺一不可，`deploy.ps1` 会一次办完：

1. exe 已签名 → `sign.ps1`
2. 证书被本机信任 → `deploy.ps1` 导入 `LocalMachine\Root` + `TrustedPublisher`
3. exe 在受保护目录 → 复制到 `C:\Program Files\PS工具箱`

```powershell
# 右键「以管理员身份运行」PowerShell
cd dist\PS工具箱-2021-UIAccess
.\deploy.ps1
```
> 没做这三步而直接跑 UIAccess 版，进程会**启动后立刻消失且没有报错**——这是 Windows 的既定行为，不是程序 bug。

---

## 3. 界面

![主界面](docs/screenshot-main.png)

```
┌ PS工具箱 ─────────────────────────── ● 已连接 ┐
│ 环境状态                  │ 动作                        │
│  适配档  标准模式 2021 (v6)│  [窗口化屏幕 Ctrl+Alt+W]     │
│  进程    StudentMain(4321)│  [退出黑屏 Ctrl+Alt+B]       │
│  版本    6.0.2021.1       │  [解除输入锁]                │
│  广播    正在广播（全屏置顶）│  [冻结目标 Ctrl+Alt+P]      │
│  黑屏    无               │  ─────────────              │
│  目标    运行中            │  [全部还原]                  │
│  输入锁  未处理            │                             │
├───────────────────────────────────────────────────┤
│ 运行日志                                           │
│ [22:57:50][INFO] 窗口化屏幕 → 已窗口化 1344x840 …   │
└───────────────────────────────────────────────────┘
```

> 日志位置随名字一起改了：`%LOCALAPPDATA%\PSBox\logs\psbox-*.log`。

---

## 4. 架构

```
JiyuBox.App (WPF, .NET 8)          ← 界面、托盘、热键、状态刷新（产物：PS工具箱.exe）
        │  同进程调用（无 IPC）
JiyuBox.Core (C#, Win32 P/Invoke)  ← 全部动作集中在这里
        ├─ ProcessInventory 三层进程发现（进程名 / 安装目录 / 厂商信息）
        ├─ Probe            只读探测：进程 / 版本 / 窗口属性
        ├─ WindowService    窗口化、退出黑屏、还原（记录原始样式）
        ├─ ProcessService   冻结/恢复（NtSuspendProcess，线程挂起计数核验，绝不 TerminateProcess）
        ├─ InputUnlockService 链头 WH_KEYBOARD_LL / WH_MOUSE_LL 放行 + TDKeybd 驱动 + ClipCursor
        └─ Native           P/Invoke 表，一个文件看清所有系统调用
```

设计取舍：

1. **零注入**：不往目标进程里塞 DLL，不装驱动，全部走公开 Win32 API。
2. **只冻结不杀**：`NtSuspendProcess` 可逆，教师端看到的是画面冻结而不是掉线。
3. **一切可还原**：`WindowService` 保存每个窗口的原始 `style/exstyle/rect`，托盘「全部还原」或退出时恢复。
4. **适配靠数据不靠代码**：进程名写在 `adapter.json`，极域换版本只改配置。
5. **不自保护**：不拒绝任务管理器结束，降低杀软误报与“木马特征”。

---

## 5. 配置

`config.json`（与 exe 同目录，首次运行自动生成）：

```json
{
  "Preset": "2021",          // 2016 | 2021，决定默认适配档
  "WindowScale": 0.7,        // 窗口化后占屏幕的比例
  "AutoWatch": true,         // 被拉回全屏时自动再压一次
  "StartMinimized": false,
  "ProtectFromCapture": true // 本程序窗口对截屏隐身
}
```

`adapter.json`（首次运行生成，可手改）：

```json
{
  "name": "标准模式 2021 (v6)",
  "processNames": ["StudentMain.exe", "StudentDisplay.exe", "StudentNotify.exe", "Student.exe",
                   "TopSrv.exe", "MasterHelper.exe", "GATESRV.exe"],
  "broadcastHints": ["TD", "Mythware", "Student"],
  "blackScreenHints": ["Black", "ScreenLock", "TDBlack", "Quiet"]
}
```

> 应用名、exe 名、图标、日志目录都改成了「PS工具箱 / PSBox」；内部的进程名与关键词仍按实际目标匹配，不影响识别。

---

## 6. 构建与测试

```powershell
# 只构建本次发布的超级置顶版（2016 + 2021 两个 UIAccess 包）
.\scripts\build.ps1 -UiAccessOnly

# 全量构建（四个包：2016/2021 × Portable/UIAccess）
.\scripts\build.ps1

# 只构建 2021 便携版
.\scripts\build.ps1 -Preset 2021 -PortableOnly

# 单元/冒烟测试（不需要目标程序、不需要管理员）
dotnet run --project tests\JiyuBox.Smoke -c Release

# 钩子链回归测试（模拟吞噬按键的低级钩子，验证解除输入锁真的放行）
tests\HookLab\bin\Release\net8.0-windows\HookLab.exe

# 端到端测试（用 FakePeer 冒充目标，验证 探测→热键→窗口化）
.\scripts\e2e.ps1
```

- 冒烟测试覆盖：窗口识别、窗口化、置顶/全屏还原、`NtSuspendProcess` 后进程仍存活、NtResume、线程挂起计数核验、**强制退出（Terminate 后进程确实结束）**、输入解锁（钩子循环计数、驱动探测）、进程三层发现（同名 `StudentMain.exe` + 同目录 `FakeHelper.exe`）、**同学机 UDP（IP/范围/CIDR 解析、DMOC 包头与偏移、长度字段、本机回环收发）**、无目标环境不崩溃。
- HookLab 覆盖：无钩子按键到达 → 仅阻断钩子按键被吞 → 启用输入解锁后按键到达（钩子回调确实被执行）→ 关闭后再次被吞。

---

## 7. 已知限制

1. **冻结是把整组相关进程（含守护进程）冻住**：画面停在最后一帧、教师端可能显示离线；点“解冻目标”即可解除。冻结期间新出现或被外部恢复的进程会被“冻结守护”再次冻结，直到你点解冻。
2. **输入解锁依赖两层**：用户态低级钩子（本工具已用链头钩子直接放行）最容易出问题，已在 HookLab 里复现并验证；`TDKeybd` 驱动 IOCTL 用于放行驱动级（含 Ctrl+Alt+Del）限制，日志会写明“找到/未找到驱动、IOCTL 是否成功”。
3. **`BlockInput(TRUE)` 的特殊性**：按 Windows 规则只有当初调用的线程本人能解；本工具通过钩子放行 + 驱动放行绕过。若目标版本用 BlockInput 锁死输入，则只能等该线程退出或按 Ctrl+Alt+Del。
4. **UIAccess 需要装自签证书**：这是 Windows 的硬要求，任何 UIAccess 程序都绕不开；学校机器如果有证书策略，需要网管配合。
5. **防截屏只对 Win10 2004+ 有效**，更老系统会显示成黑块。
6. **真机组合仍需实测**：本机没装极域，窗口识别/进程发现/钩子链都用假目标验证；真机若还有问题，把日志发我（日志里有进程名、钩子回调次数和驱动结果）。

---

## 8. 验证记录

已在本机（Win10 x64 / 1536×960@125%）实际跑过：

| 测试 | 内容 | 结果 |
| --- | --- | --- |
| 冒烟测试 `tests/JiyuBox.Smoke` | 29 项：窗口识别、窗口化、置顶+全屏还原、NtSuspend 后进程仍存活、NtResume、线程挂起计数核验、强制退出进程确实结束、输入解锁（钩子循环计数 > 0、驱动探测）、进程三层发现、同学机 UDP（解析/包结构/回环收发）、无目标环境不崩溃 | 29/29 通过 |
| HookLab `tests/HookLab` | 阻断钩子吞键 → 启用解锁后按键到达（回调次数 > 0）→ 关闭后再次被吞 | PASS |
| 端到端 `scripts/e2e.ps1` | FakePeer 冒充目标 → 自动识别 → 全局热键 `Ctrl+Alt+W` → 窗口从 1536×960 全屏置顶变为 1075×638 带标题栏 | 8/8 通过 |
| 打包启动 | `PS工具箱-2021-UIAccess` 启动验证（窗口标题、版本号），`PS工具箱-2021-Portable` 启动正常 | 通过 |
| 清单校验 | 便携版 `uiAccess=false`、UIAccess 版 `uiAccess=true`、均 `requireAdministrator` | 通过 |
| 签名 | UIAccess 版已自签（未装证书前状态为 `UnknownError`，属预期） | 通过 |

**没验证的**：真实极域 2016 / 2021 环境里的冻结、输入解锁（本机未安装极域、无 `\\.\TDKeybd` 驱动），需要你在机房实测；日志会记录发现到的进程名、钩子回调次数与驱动结果。

---

## 9. 路线图

- **v0.1**：识别 / 窗口化 / 退出黑屏 / 输入解锁 / 冻结恢复 / 全部还原 / 热键 / 托盘 / 防截屏
- **v0.2**：冻结守护 + 三层进程发现 + 逐线程退化 + TDKeybd 驱动
- **v0.3（当前）**：链头钩子放行（修复输入解锁无效）+ 冻结核验/自动窗口化 + 改名 PS工具箱 / 换图标 / 日志目录 PSBox
- **v0.4（当前）**：强制退出目标（含退出守护）+ 同学机 UDP（发消息/执行命令/关机/重启）+ 仅出 2016/2021 超级置顶版
- **v0.5**：黑屏窗口精确识别、多显示器、命令行参数（便于批量部署）

---

## 10. 免责声明

本工具仅用于**本机课堂环境调节**（把被全屏占用的自己的电脑恢复成可操作状态），不涉及任何其他机器的操作。
请在允许使用的场景下使用；考试、测评等明确要求受控的场合请勿使用。
