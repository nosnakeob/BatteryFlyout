# BatteryFlyout

Windows 托盘设备电量卡片：一个托盘图标，左键弹出 Win11 快捷设置风格的电量卡片，无线鼠标 / 蓝牙耳机的电量一目了然；任一设备掉到 20% 时弹一次系统 Toast 提醒充电。

![.NET](https://img.shields.io/badge/.NET-9.0-blue) ![License](https://img.shields.io/badge/license-MIT-green)

## 功能

- **托盘图标**：显示在线设备的最低电量。正常为薄荷绿，≤20% 变红，0% 显示红色空槽，没有读数时显示短横线
- **左键弹卡**：Acrylic 亚克力卡片，淡入显示，失焦自动收回，支持手动刷新和 Esc 关闭，视觉与动效参考社区项目 [FluentFlyout](https://github.com/unchihugo/FluentFlyout) 对系统 flyout 的复刻手法
- **低电提醒**：设备 ≤20% 时弹一次 Windows 通知（Toast），回充到 30% 以上才重新布防，不会反复刷屏
- **45 秒自动采集**，设备断连时保留最后已知电量，10 分钟无更新标记"离线"，24 小时后清除过期读数

## 效果

左键打开电量卡片。每台设备显示读数时间，离线设备用虚线标注上次读数。下图使用模拟数据。

![电量卡片](screenshots/flyout.png)

任一设备掉到 20% 时弹一次系统通知：

![低电 Toast 提醒](screenshots/toast.png)

## 数据来源

| 设备 | 采集方式 |
|------|----------|
| 无线鼠标（YJX-CHIP 接收器，VID `0xA8A5` / PID `0x2255`） | HID vendor 协议直读（`scripts/yjx_battery.py`，依赖 Python + [hidapi](https://pypi.org/project/hidapi/)） |
| 蓝牙耳机 / 键盘 | Windows PnP 属性 `DEVPKEY_Bluetooth_Battery`（与系统设置页同源，`scripts/bt_battery.ps1`，零依赖） |

> 协议参考了 HaloBattery（HeyOkay）的实现思路。

## 构建

需要 .NET 9 SDK（x64 Windows）：

```powershell
dotnet build -c Release
```

产物在 `bin\Release\net9.0-windows10.0.19041.0\BatteryFlyout.exe`，直接运行即可（托盘图标出现，无主窗口）。

## 使用注意

- 鼠标采集默认使用 PATH 中的 python.exe。可在程序旁放置 python-path.txt，第一行填写安装了 hidapi 的 Python 绝对路径（不加引号），或填 off 跳过鼠标采集。环境变量 BATTERYFLYOUT_PYTHON 优先于该文件。
- 同一 Windows 会话仅保留一个实例。重复启动会直接退出，追加 --flyout 可唤起已有卡片。
- 鼠标与蓝牙并行采集，超时分别为 8 秒和 20 秒。左键查看缓存，右键可手动刷新。悬停显示最低电量与在线设备数。
- 日志位于 %TEMP%/batteryflyout.log，达到 512 KiB 后保留上一份。

## License

[MIT](LICENSE)
