# EmuGII — HP 39gII (STMP3770 / ARM926EJ-S) 硬件模拟器

EmuGII 是一款使用 C# (.NET 10) 与 Avalonia 12 编写的 HP 39gII 整机硬件模拟器，用于 ExistOS 固件开发、驱动验证与底层调试。

## 硬件模拟范围

| 模块 | 说明 |
| :--- | :--- |
| CPU 核心 | ARM926EJ-S（ARMv5TEJ + Thumb-1），7 种模式、Base-Restored Data Abort、用户态寄存器组 `STM/LDM ^`、WFI 休眠快进 |
| CP15 与 MMU | Section / Coarse / Fine 页表与 1 KiB Tiny Page、Domain/AP 权限检查、4096 项 1 KiB 软件 TLB |
| 硬件 DFLPT | 按 STMP3770 Datasheet 第 6 章实现 `0x800C_0000–0x800C_3FFF`（8 个可移动 `MPTE0..7` 槽 + 半可编程 `PTE_2048`，未绑定写触发 Data Abort） |
| 存储与 BootROM | 512 KiB OCRAM + 64 KiB 真实 Mask BootROM（`0xFFFF_0000`）；128 MiB 稀疏虚拟 SLC NAND（`EC F1 00 15 40 00`，支持 NCB/LDLB/DBBT 与 `.nand` 存档） |
| DMA / 加密 / 外设 | APBH DMA、GPMI、ECC8、DCP（AES-128 ECB/CBC、SHA-1、MPEG-2 CRC-32、Memcopy）、OCOTP（`RD_BANK_OPEN` / `0xBADA_BADA`） |
| 显示与按键 | Sitronix ST7586S 256×127 4bpp 灰度 LCD（ID `75 86 01`、反色、对比度、顶部指示符）+ PINCTRL 5×10 开漏矩阵键盘与 ON/C 键（含 GPIO 中断） |
| 电源 / 传感 / 时钟 | ICOLL、TIMROT、DIGCTL、RTC（闹钟 / 1ms 中断 / 看门狗复位）、CLKCTRL、LRADC（`CTRL4` 16 通道多路复用与 `DIVIDE_BY_TWO`）、POWER（掉电比较器与中断注入）、UARTDBG（PL011）、GDB RSP 服务器 |

## 项目结构

- `src/EmuGII.Core/` — 无 UI 依赖的整机模拟引擎与 GDB RSP 服务器
- `src/EmuGII.App/` — Avalonia 12 桌面界面（矢量自绘 HP 39gII 外观 + 原生菜单栏 + 独立可弹出调试窗口）
- `src/EmuGII.Cli/` — 无头命令行运行器（用于批量测试、自动化按键脚本、串口日志与液晶快照）
- `tests/EmuGII.Core.Tests/` — CPU / MMU / DFLPT / 外设 / Loader xUnit 单元测试

## 使用方法

### 1. 启动桌面模拟器

```bash
dotnet run --project src/EmuGII.App -c Release
```

启动后默认只显示计算器本体，自动检测本机 `ExistOS-For-HP39GII/build/` 下的 `rom.elf`、`ExistOS.sys` 以及 `stmp3770ROM.bin`：

- **文件 -> 快速启动 (`Ctrl+B`)**：将 `rom.elf` / `OSLoader.sb` 直接载入 OCRAM 并将 `ExistOS.sys` 写入 NAND Block 31。
- **文件 -> BootROM 冷启动 (`Ctrl+Shift+B`)**：从真实 64 KiB `stmp3770ROM.bin`（`0xFFFF_0000`）启动，经引脚采样、NAND NCB/LDLB/DBBT、DCP 校验后跳转 `OSLoader`。
- **调试菜单**：按需打开独立窗口——**UARTDBG 串口终端**（支持 RX 发送）、**CPU / MMU / DFLPT 监视器**、**电源与故障注入**（电池电压、芯片结温、USB 5V 与掉电中断），以及 **GDB 远程调试 (`:1234`)**。
- 首次进入 ExistOS 如提示文件系统未挂载，按计算器上的 `F2` 格式化虚拟 NAND 即可进入桌面，之后可通过 **文件 -> 保存虚拟 NAND 镜像** 持久化保存。

### 2. 鼠标与键盘操作

- **鼠标左键**：按下并保持按键。
- **鼠标右键**：锁定 / 解锁按键按下状态（用于单手操作组合键，如 `ON/C + F5`）。
- **PC 键盘**：`0–9`、`.`、`+ - * /`、`Enter`、`Backspace`、方向键、`F1–F6`、`Esc`（`ON/C`）、`Shift`、`Alt`（`ALPHA`）、`Home`、`F7–F11`（`Symb / Plot / Num / Apps / Views`）。

### 3. `arm-none-eabi-gdb` 源码级调试

在 **调试 -> GDB 远程调试 (:1234)** 开启监听后执行：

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

## 版权说明

本仓库不包含任何受版权保护的惠普原厂 ROM、STMP3770 Mask BootROM 或 NAND 镜像（已通过 `.gitignore` 排除），请自行使用从个人合法持有的设备上提取的镜像文件。
