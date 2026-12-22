# 荣耀分享助手 v2.1（后台直连版）

一个简洁的 Windows WinForms 面板，通过**荣耀官方后台 IPC** 读取和切换“允许被其他设备发现”，不再模拟鼠标、不用截图识别、不要求打开电脑管家或荣耀超级工作台窗口。

![OFF](<gui-backend-off-clean.png>)
![ON](<gui-backend-on-clean.png>)

## 使用

双击 `荣耀分享助手.exe`。程序启动后会在 1–2 秒内连接荣耀后台并显示当前真实状态：

- 灰色“荣耀分享已关闭” → 蓝色按钮 **开启荣耀分享**
- 绿色“允许被发现 · 已开启” → 红色按钮 **关闭荣耀分享**
- **刷新状态**：重新向荣耀后台查询当前状态
- **打开接收文件夹**：打开注册表 `ReceivePath` 对应的接收目录（本机为 `D:\HONOR Share`）

**关闭窗口不会自动关闭荣耀分享。** 如果荣耀分享处于开启状态，点右上角 × 只是退出助手，荣耀后台仍会保持允许被发现（已实测）。要停止被发现，请先点红色“关闭荣耀分享”，再退出面板。

手机端的操作不变：

1. 解锁 HONOR 200，打开蓝牙和 WLAN
2. 在手机上开启“荣耀分享”
3. 手机上会出现这台电脑，选择它即可向电脑发送文件；电脑端点“打开接收文件夹”查看
4. 电脑向手机发送仍可使用荣耀分享的右键菜单或官方界面（本面板尚不提供发送文件/设备列表）

## 它现在如何工作

```
荣耀分享助手.exe（WinForms）
   │ stdin/stdout: GET <id> / SET <id> <0|1> / STATUS / SET_DONE
   ▼
隐藏宿主 Hihonornote.exe + ELECTRON_RUN_AS_NODE=1
   │ 内嵌 bridge.js 解压到 %LOCALAPPDATA%\HonorShareAssistant\bridge.js
   │ require HnOfficeSdk.node  →  Init('notepadUpdate')
   ▼
荣耀后台命名管道 / HonorFileShareService（module 0x1E30000）
   ├ 0x820032 GET_ALLOW_DISCOVER  → 回调 JSON {"listenerstatus":0|1}
   └ 0x820012 ALLOW_DISCOVER      ← payload "1" 开 / "0" 关
```

- 桥接脚本 `bridge.js` 已作为资源嵌入 EXE；运行时自动释放到 `%LOCALAPPDATA%\HonorShareAssistant\bridge.js`。
- GUI 只启动一个隐藏的子进程；退出时发送 SHUTDOWN 并结束这个子进程，不会动其他荣耀进程。
- 写入接口没有同步返回值，所以每次 `SET` 后会轮询 `GET` 直到读到目标状态（最多约 6.5 秒）。
- 日志：`%LOCALAPPDATA%\HonorShareAssistant\launcher.log`。

## 实测状态

在本机以普通用户（非管理员）实测：

| 测试 | 结果 |
|---|---|
| 启动 GUI 并初始读取 | 日志 `STATUS 0`，显示“荣耀分享已关闭” |
| 点蓝色“开启荣耀分享” | 界面绿色“已开启”，注册表 `HonorShareDiscoverable: 0→1`，日志 `SET ON -> 1` |
| 再点红色“关闭荣耀分享” | 界面回到灰色关闭，注册表 `1→0`，日志 `SET OFF -> 0` |
| 点“刷新状态” | 返回真实后台值，日志 `STATUS 0` |
| OFF 时关闭窗口 | GUI 与隐藏宿主进程均退出，无残留 |
| ON 时重新启动 GUI | 初始直接读到 `STATUS 1`，界面正确显示已开启 |
| ON 时直接关闭窗口 | GUI/隐藏宿主退出，后台状态仍为 1（所以关闭窗口不会自动关闭分享） |

## 边界

- **不是完全脱离官方二进制**：后台宿主仍是已安装的 `C:\Program Files\Hihonornote\Hihonornote.exe`（Electron 29.4.1，以 Node 模式隐藏运行），加载的是官方组件 `HnOfficeSdk.node`。它是一个无窗口的桥接进程，不是官方 UI 自动化。
- 需要本机已安装同路径的荣耀超级工作台。测试版本：工作台显示 5.5.1.86 / 文件 5.5.108600，电脑管家 20.0.0.60。若路径或 IPC 常量变化，需要重新分析适配。
- 目前不实现设备列表，也不直接发送文件；已验证的是后台状态读取和可发现开关。未在本面板内实测向手机发送文件。

## 源码与构建

- `source/Program.cs`：WinForms 界面 + `BackendClient`（持久桥接进程、stdin/stdout 协议、超时/清理）
- `source/bridge.js`：内嵌后端桥接，使用官方 `HnOfficeSdk.node` 的 `Init`/`SendIPCMsgWithFromModuleId`
- `build.ps1`：用 Windows 自带 .NET Framework 4.x `csc.exe` 编译，嵌入 `bridge.js`
- `source/app.ico`、`source/app.manifest`、`source/make_icon.py`

重新编译（PowerShell 5.1）：

```powershell
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

本仓库仅包含助手本身的源码、构建脚本和发布文件，不包含荣耀官方二进制或逆向探针。
