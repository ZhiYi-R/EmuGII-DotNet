<p align="center">
  <img src="assets/emugii-logo.svg" alt="EmuGII Logo" width="128" />
</p>

# EmuGII — HP 39gII (STMP3770 / ARM926EJ-S) 硬件模拟器

[![License: AGPL v3](https://img.shields.io/badge/License-AGPLv3-blue.svg?style=for-the-badge)](LICENSE)
[![Nightly Build](https://img.shields.io/github/actions/workflow/status/ZhiYi-R/EmuGII-DotNet/nightly.yml?branch=main&style=for-the-badge&label=Nightly&logo=githubactions&logoColor=white)](https://github.com/ZhiYi-R/EmuGII-DotNet/actions/workflows/nightly.yml)
[![Latest Release](https://img.shields.io/github/v/release/ZhiYi-R/EmuGII-DotNet?include_prereleases&style=for-the-badge&label=Release&logo=github&color=8A2BE2)](https://github.com/ZhiYi-R/EmuGII-DotNet/releases)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Avalonia 12](https://img.shields.io/badge/Avalonia-12.2-8B44AC?style=for-the-badge)](https://avaloniaui.net/)
[![Platforms](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux%20%7C%20macOS-informational?style=for-the-badge)](https://github.com/ZhiYi-R/EmuGII-DotNet/releases)

EmuGII 是一款使用 C# (.NET 10) 与 Avalonia 12 编写的 HP 39gII 整机硬件模拟器，用于 ExistOS 固件开发、驱动验证与底层调试。

## 硬件模拟范围

| 模块 | 说明 |
| :--- | :--- |
| CPU 核心 | ARM926EJ-S：ARMv5TEJ 与 Thumb-1、7 种模式、Base-Restored Data Abort、用户态寄存器组 `STM/LDM ^`、WFI 休眠快进 |
| CP15 与 MMU | Section / Coarse / Fine 页表与 1 KiB Tiny Page、Domain/AP 权限检查、4096 项 1 KiB 软件 TLB |
| 硬件 DFLPT | 按 STMP3770 Datasheet 第 6 章实现 `0x800C_0000–0x800C_3FFF`：8 个可移动槽 `MPTE0..7` 与固定 PIO 项 `PTE_2048`，写入未绑定段时触发 Data Abort |
| 存储与 BootROM | 512 KiB OCRAM、位于 `0xFFFF_0000` 的 64 KiB Mask BootROM，以及 128 MiB 稀疏虚拟 SLC NAND，ID 为 `EC F1 00 15 40 00`，支持 NCB/LDLB/DBBT 与 `.nand` 存档 |
| DMA / 加密 / 外设 | APBH DMA、GPMI、ECC8；DCP 支持 AES-128 ECB/CBC、SHA-1、MPEG-2 CRC-32 与 Memcopy；OCOTP 支持 `RD_BANK_OPEN` 与 `0xBADA_BADA` |
| 显示与按键 | Sitronix ST7586S 256×127 4bpp 灰度 LCD，ID 为 `75 86 01`，支持反色、对比度与顶部状态指示符；PINCTRL 5×10 开漏矩阵键盘与 ON/C 键，支持 GPIO 中断 |
| 电源 / 传感 / 时钟 | ICOLL、TIMROT、DIGCTL、CLKCTRL、PL011 UARTDBG 与 GDB RSP 服务器；RTC 支持闹钟、1ms 中断与看门狗复位；LRADC 支持 `CTRL4` 16 通道多路复用与 `DIVIDE_BY_TWO`；POWER 支持掉电比较器与掉电中断触发 |

## 项目结构

- `src/EmuGII.Core/` — 无 UI 依赖的整机模拟引擎与 GDB RSP 服务器
- `src/EmuGII.App/` — Avalonia 12 桌面界面，包含矢量绘制的 HP 39gII 外观、原生菜单栏与独立调试窗口
- `src/EmuGII.Cli/` — 无头命令行运行器，支持批量测试、自动化按键脚本、串口日志与液晶快照
- `tests/EmuGII.Core.Tests/` — CPU / MMU / DFLPT / 外设 / Loader xUnit 单元测试

## 使用方法

### 1. 启动桌面模拟器

```bash
dotnet run --project src/EmuGII.App -c Release
```

启动后默认只显示计算器本体，自动检测本机 `ExistOS-For-HP39GII/build/` 下的 `rom.elf`、`ExistOS.sys` 以及 `stmp3770ROM.bin`：

- **文件 -> 快速启动**，快捷键 `Ctrl+B`：将 `rom.elf` / `OSLoader.sb` 直接载入 OCRAM，并将 `ExistOS.sys` 写入 NAND Block 31。
- **文件 -> BootROM 冷启动**，快捷键 `Ctrl+Shift+B`：从位于 `0xFFFF_0000` 的 64 KiB `stmp3770ROM.bin` 启动，经引脚采样、NAND NCB/LDLB/DBBT 与 DCP 校验后跳转 `OSLoader`。
- **调试菜单**：按需打开独立窗口，包括：
  - **UARTDBG 串口终端**：支持 RX 发送。
  - **CPU / MMU / DFLPT 监视器**：查看寄存器、页表与外设状态。
  - **电源与掉电模拟**：调节电池电压、芯片结温与 USB 5V，并手动触发掉电中断。
  - **GDB 远程调试**：监听 `:1234`。
- 首次进入 ExistOS 如提示文件系统未挂载，按计算器上的 `F2` 格式化虚拟 NAND 即可进入桌面，之后可通过 **文件 -> 保存虚拟 NAND 镜像** 持久化保存。

### 2. 鼠标与键盘操作

- **鼠标左键**：按下并保持按键。
- **鼠标右键**：锁定或解锁按键按下状态，方便单手操作组合键，如 `ON/C + F5`。
- **PC 键盘**：
  - 常用键：`0–9`、`.`、`+ - * /`、`Enter`、`Backspace`、方向键、`F1–F6`、`Shift`、`Home`
  - 映射键：`Esc` 对应 `ON/C`，`Alt` 对应 `ALPHA`，`F7–F11` 对应 `Symb / Plot / Num / Apps / Views`

### 3. `arm-none-eabi-gdb` 源码级调试

在 **调试 -> GDB 远程调试（:1234）** 开启监听后执行：

```bash
arm-none-eabi-gdb ../ExistOS-For-HP39GII/build/Bootloader/rom.elf -ex "target remote :1234"
```

### 4. 无头命令行运行

```bash
# 快速启动 ExistOS 并抓取液晶画面
dotnet run --project src/EmuGII.Cli -c Release -- \
  --loader ../ExistOS-For-HP39GII/build/Bootloader/rom.elf \
  --sys ../ExistOS-For-HP39GII/build/System/ExistOS.sys \
  --ms 4000 --key 2600 F2 120 --key 3200 Enter 120 --pgm desktop.pgm

# 真实 Mask BootROM 冷启动
dotnet run --project src/EmuGII.Cli -c Release -- \
  --bootrom ~/Downloads/Dump/stmp3770ROM.bin \
  --loader ../ExistOS-For-HP39GII/build/Bootloader/rom.elf \
  --sys ../ExistOS-For-HP39GII/build/System/ExistOS.sys \
  --ms 2500
```

## 许可证与版权说明

本项目以 [GNU Affero General Public License v3.0](LICENSE) 开源。

本仓库不包含任何受版权保护的惠普原厂 ROM、STMP3770 Mask BootROM 或 NAND 镜像，这些文件已通过 `.gitignore` 排除。请自行使用从个人合法持有的设备上提取的镜像文件。
