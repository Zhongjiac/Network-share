# 🚀 局域网极速快传 (LAN Fast Share)

基于 Rust 高性能异步并发引擎 [sigoden/dufs](https://github.com/sigoden/dufs) 与全原生 Windows 桌面主控架构构建的局域网免客户端极速文件互传方案。**零 Python / 零 `.bat` / 零 `.ps1` 胶水脚本**，双击 `启动局域网快传.exe` 开箱即用，支持手机、平板、电脑跨设备极速互联。

---

## 🌟 核心特性

- **全原生 Windows EXE 架构（零黑框、毫秒级冷启动）**：
  - `启动局域网快传.exe`（< 100 KB）：基于 Windows 出厂自带 .NET Framework 4.x 原生编译，零第三方运行库依赖；
  - 高 DPI 清爽桌面主控面板 + 右下角系统托盘驻留，防误关断流；
  - 内置纯原生离线 ISO/IEC 18004 二维码引擎与毫秒级物理网卡识别（自动过滤 WSL / VMware / VirtualBox / VPN / `198.18.*` 代理 TUN）；
  - 本机极速物理直拷服务（`CopyFileEx`）直接内置于主进程后台线程运行，彻底移除隐藏 PowerShell 子进程；
  - 通过 Win32 **Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`)** 绑定 `dufs.exe` 生命周期，主程序退出或被强杀时内核同步回收子进程，零孤儿进程残留。
- **单实例冲突智能检测与一键接管**：
  - 重复双击 `启动局域网快传.exe`（或拖拽新文件夹启动）时，自动检测当前服务是否已在运行（含未受托管的同目录残留 `dufs.exe`）；
  - 弹出中文管理对话框，清晰展示当前访问地址、PID 与共享目录，支持：
    - **【直接打开当前服务】**：唤醒托盘中的主控窗口并在浏览器打开当前网页，传输任务零中断；
    - **【强制关闭并重启新服务】**：优雅通知或强杀旧实例与残留 `dufs.exe`，端口释放后立即启动全新服务实例；
    - **【仅停止当前服务】** / **【取消】**。
- **独立原生 EXE 便携发行打包**：
  - 双击 `打包便携发行版.exe`（亦支持 `--cli` 静默模式），一键校验核心资产并打包生成纯净的 `LAN-Fast-Share-Portable.zip`；
  - 压缩包内零 `.bat` / `.ps1` / `.py` 脚本，解压到任意未装 Python 的 Windows 电脑，双击 `启动局域网快传.exe` 即可满血运行。
- **现代化网盘级 UI（媲美 AList / 阿里云盘）**：
  - 100% 纯本地离线原生 ES6+/CSS3，零外网 CDN 与第三方网络依赖，支持 **浅色 / 深色模式**、列表/网格缩略图切换、拖拽上传与实时搜索；
  - **极速流式直传与断点续传**：全新文件 `PUT` 裸流直传、任务归属隔离（`ownsTarget`）+ `PATCH append` 断点续传、大小自适应分级查重秒传（`≤ 16 MiB` 完整 `SHA-256`、`> 16 MiB` 随机微切片并发比对）；
  - **浏览器大文件下载进度实时同步**：`> 50 MiB` 大文件依然交由浏览器原生下载器落盘（防内存爆仓、支持熄屏后台下载），同时自动接入内置 `DownloadProgressServer` 通道（复用 `5000-5050` 防火墙端口段，支持 `Range 206` 断点续传），传输中心实时同步服务端已发送字节、进度条、速率与 ETA；不可达时无感降级回 `dufs` 直链；
  - **跨设备共享快贴板**：内置隐藏文件 `.lan-clipboard.json` 实时共享文本与网址；
  - **多媒体画廊预览**：图片、视频、音频与 PDF 原生在线预览，支持键盘/触屏滑动切换；
  - **WebDAV 磁盘挂载**：原生兼容 WebDAV 协议，手机「文件」App 或 Windows 网络驱动器可直接挂载。

---

## 📁 目录结构

```text
LAN-Fast-Share/
│  启动局域网快传.exe           # 唯一主程序入口（原生桌面主控 + 系统托盘 + 防火墙放行 + 冲突接管）
│  打包便携发行版.exe           # 独立原生打包工具（一键生成纯净 LAN-Fast-Share-Portable.zip）
│  README.md                   # 项目技术说明与使用指南
│  benchmark_test.py           # 吞吐速率与完整性基准测试脚本（开发测试用）
│  benchmark_web.py            # 前端与断点续传协议自动化闭环测试脚本（开发测试用）
├─ bin/
│      dufs.exe                # Rust 高性能文件传输核心引擎 (v0.47.0)
├─ web/                        # 现代化网盘级离线前端资产目录
│      index.html              # SPA 页面骨架与模板标记
│      style.css               # 纯原生 CSS3（毛玻璃、暗黑模式、栅格响应式）
│      app.js                  # 纯原生 ES6+（传输队列、断点续传、快贴板、画廊预览）
│      qrcode.min.js           # 纯原生离线矢量二维码生成引擎
│      sha256.js / sha256-worker.js
├─ shared_files/               # 默认文件收发共享目录 (受 .gitignore 保护)
│      请将要分享的文件放入此目录.txt
└─ src/                        # 原生 EXE C# 核心源码与开发者构建脚本
       build.ps1               # 调用系统 csc.exe 一键编译生成两个 EXE
       Program.cs              # 主入口、参数解析与单实例接管调度
       MainForm.cs             # 高 DPI 桌面主控面板与系统托盘实现
       ConflictDialog.cs       # 服务已运行冲突选择弹窗
       NetworkScanner.cs       # 毫秒级物理网卡与主路由跃点数识别
       QrCodeGenerator.cs      # 纯原生离线 ISO/IEC 18004 二维码矩阵与位图渲染
       LanNativeServer.cs      # 进程内 CopyFileEx 物理直拷辅助服务（Origin + Token 鉴权）
       DownloadProgressServer.cs # 轻量流式下载与服务端发送进度追踪通道（支持 Range 206）
       ProcessSupervisor.cs    # Win32 Job Object 托管 dufs.exe（防孤儿进程）
       InstanceCoordinator.cs  # 跨进程实例检测、唤醒与强杀重启协调器
       FirewallHelper.cs       # 防火墙规则检测与 UAC 管理员提权放行
       PackerProgram.cs        # 独立便携发行版打包器（GUI + --cli）
       IconGenerator.cs        # 构建期多尺寸高清 .ico 图标生成器
```

---

## 🚀 快速上手

### 1. 启动共享
- **默认共享**：直接双击 **`启动局域网快传.exe`**。
  - 自动识别真实物理局域网 IP、探测可用端口（默认 `5000`，占用自动顺延至 `5001~5050`）；
  - 展示原生桌面主控面板与高清离线二维码，并自动在默认浏览器打开本机网盘界面；
  - 点击右上角 `×` 自动最小化至右下角系统托盘，保持后台稳定传输。
- **共享任意指定目录**：
  - 将任意文件夹直接**拖拽到 `启动局域网快传.exe` 图标上**启动；
  - 或在已打开的主控窗口中点击【切换...】/ 直接将文件夹**拖放到主控窗口内**实时热切换。
- **重复双击处理**：
  - 若服务已在后台运行，再次双击 **`启动局域网快传.exe`** 将弹出管理对话框，可一键 **【直接打开当前服务】**、**【强制关闭并重启新服务】** 或 **【仅停止当前服务】**。

### 2. 首次放行 Windows 防火墙（如手机无法打开网页）
- 直接在主控面板点击 **【一键放行防火墙】** 按钮（自动请求 UAC 管理员提权并放行 `bin\dufs.exe` 与 TCP `5000-5050` 端口段）。

### 3. 一键打包跨电脑便携发行版
- 双击运行 **`打包便携发行版.exe`**，等待数秒即可在根目录生成 **`LAN-Fast-Share-Portable.zip`**；
- 将压缩包拷贝至任何 Windows 电脑解压，双击里面的 **`启动局域网快传.exe`** 即可直接使用，全程无需安装 Python 或任何组件。

### 4. 高级命令行参数（`启动局域网快传.exe` / `打包便携发行版.exe`）
- `启动局域网快传.exe [共享目录]`：启动并共享指定目录；
- `启动局域网快传.exe --check`：环境自检（输出物理网卡、端口、二维码矩阵尺寸至 `self_check_result.txt`）；
- `启动局域网快传.exe --restart`：静默强制关闭旧实例并重启新服务；
- `启动局域网快传.exe --stop`：静默停止当前运行中的服务；
- `启动局域网快传.exe --no-browser`：启动时不自动打开浏览器；
- `启动局域网快传.exe --setup-firewall`：直接触发防火墙入站规则配置；
- `打包便携发行版.exe --cli`：命令行静默模式打包便携发行包。

---

## 🛠️ 开发者构建与验证

重新编译 EXE（仅依赖 Windows 系统自带 .NET Framework 4.x `csc.exe`）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File src\build.ps1
```

自动化回归测试：

```powershell
node --check web/app.js
node --check web/qrcode.min.js
python benchmark_test.py
python benchmark_web.py
```

---

## 📄 开源许可证

本项目基于 [MIT License](LICENSE) 开源。核心文件服务器基于 [sigoden/dufs](https://github.com/sigoden/dufs) (Apache-2.0 / MIT)。
