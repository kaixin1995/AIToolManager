# AIToolManager

<p align="left">
  <img src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?logo=dotnet" alt=".NET 8 WPF"/>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?logo=windows" alt="Windows x64"/>
  <img src="https://img.shields.io/badge/Driver-netfilter2%20(WFP)-10B981" alt="netfilter2"/>
  <img src="https://img.shields.io/badge/License-GPLv3%20%2F%20CC%20BY--NC--SA%204.0-F59E0B" alt="License"/>
  <a href="https://github.com/kaixin1995/AIToolManager/actions/workflows/ci.yml"><img src="https://github.com/kaixin1995/AIToolManager/actions/workflows/ci.yml/badge.svg" alt="CI"/></a>
  <a href="https://github.com/kaixin1995/AIToolManager/releases"><img src="https://img.shields.io/github/v/release/kaixin1995/AIToolManager?label=Release&color=2563EB" alt="GitHub Release"/></a>
</p>

面向 Windows 的原生 `.NET 8 WPF` **多 AI 桌面客户端统一工作台**（支持 Google Antigravity Desktop / IDE / `agy` CLI、OpenAI Codex Desktop / CLI 及任意自定义 AI 工具），采用现代极简高密度工作台设计（原生 **曜石深色 Obsidian** / **纯净空气浅色 Air Light** 双主题、可折叠单一左侧栏与 `Ctrl+K` 全局命令面板），将五大核心能力合二为一：

- **本地多账号监控与全端切号（完全独立可用）**：Google Antigravity 5H & 周配额实时监控、新老模型套餐代际识别、一账号一独立设备指纹与一键全端切号；
- **内核级多 AI 进程透明代理（完全独立可用）**：基于 `netfilter2` 驱动按进程精准分流（完整覆盖 Antigravity Desktop / CLI、Codex Desktop / CLI 含 MSIX 与 Rust 后台引擎、自定义品牌工具），原生兼容 SOCKS5 / HTTP 上游与免 UDP 的 TCP/DoH DNS 中转，快速启动自动启用并零中断热重载规则；
- **实时连接监控与出口探测（完全独立可用）**：每秒追踪受控 AI 进程活跃连接、TLS SNI 域名、实时上下行网速、下游 Clash/代理节点与遥测识别，自动探测 Antigravity / Codex 真实落地出口 IP 并支持一键接管旁路客户端；
- **精简自主维护的 Antigravity 增强与本地用量统计（完全独立可用）**：全量中文汉化、400ms 高频多会话独立 `tok/s`、输入框内联 Gemini 5H & 周限额条、360° 仅外边框工作流光、左侧运行中任务高亮，以及默认 30 天可配置留存的运行日志、分账号流量与费用看板；
- **AI-Tool 安全云端联动（可选增强，默认关闭）**：若你自建了 AI-Tool 服务端，可按需开启 HTTPS + HMAC-SHA256 + Nonce 防重放安全联动，扩展 **Antigravity (AI-Tool)**（由 AI-Tool 统一管理并下发独立设备指纹 + 桌面独占自动停用代理池防双 IP 撞车 + 用量实时回传）与 **Codex (AI-Tool)**（纯官方 `~/.codex/auth.json` 直连切号 + 本地令牌轮换回推防互踩 + 会话日志幂等回传）。**未部署或未开启 AI-Tool 时，所有本地功能 100% 独立正常运行，无任何限制。**

> 📦 **一键下载**：前往 [GitHub Releases](https://github.com/kaixin1995/AIToolManager/releases) 获取最新 Windows x64 自动构建发布包（提供独立免运行时版与轻量 `.NET 8` 版，均已内置并校验 SHA-256 的 Netch v1.9.7 原生驱动）。
> 🔗 **源码仓库**：`https://github.com/kaixin1995/AIToolManager.git`

---

## 目录

- [核心解决的痛点](#核心解决的痛点)
- [工作台快捷键一览](#工作台快捷键一览)
- [参考与致谢（Acknowledgements）](#参考与致谢acknowledgements)
- [全界面高清预览（全脱敏示例数据）](#全界面高清预览全脱敏示例数据)
- [三步上手：保姆级操作指南](#三步上手保姆级操作指南)
  - [第一步：配置代理与网络（进程代理与连接监控）](#第一步配置代理与网络进程代理与连接监控)
  - [第二步：管理账号、区分新老套餐与一键切号（账号管理页）](#第二步管理账号区分新老套餐与一键切号账号管理页)
  - [第三步：日常监控、最优推荐与快速启动（仪表盘与系统设置）](#第三步日常监控最优推荐与快速启动仪表盘与系统设置)
- [可选增强：AI-Tool 安全云端联动（非必须）](#可选增强ai-tool-安全云端联动非必须)
- [Antigravity 增强与用量费用统计](#antigravity-增强与用量费用统计)
- [自动化构建与发版（GitHub Actions CI/CD）](#自动化构建与发版github-actions-cicd)
- [从源码构建与本地发布](#从源码构建与本地发布)
- [常见问题排查（FAQ）](#常见问题排查faq)
- [项目结构](#项目结构)
- [开源协议与合规声明](#开源协议与合规声明)

---

## 核心解决的痛点

1. **无需开全局 VPN / TUN 网卡**：基于 `netfilter2` 内核驱动按**进程路径**精准分流，只代理 `Antigravity` / `language_server` / `agy` / `Codex`（含 Microsoft Store MSIX 与 `%LOCALAPPDATA%\OpenAI\Codex\bin\<hash>\codex.exe` 后台引擎），完全不影响微信、WPS、浏览器与国内软件直连。
2. **彻底告别 `no such host` 与 Codex 首次提问重连 5 次**：
   - 内置 **`LocalSocks5RelayBridge` + `DnsTcpResolver`**，在本地将 UDP DNS 转为**纯 TCP DNS / DoH (TCP 443)** 经上游代理安全解析，**100% 摆脱上游 UDP 依赖**；
   - 专门补齐 Codex Desktop 后台 Rust WebSocket 引擎路径规则并在快速启动前自动启用与热重载内核规则，彻底解决新会话首包直连被重置、反复「正在重新连接 1/5 → 5/5」的问题。
3. **一眼区分「新模型套餐」与「旧模型套餐」**：由于 Google 默认向新老套餐均开放了基础款 `Gemini 4 Hydrogen`，仅凭 `Hydrogen` 无法区分套餐代际；本程序严格依据账号是否解锁 **`Gemini 4 Argon / Neon`** 核心高阶模型，精准标注 **`✦ 新模型`**（解锁 `Argon / Neon / Carbon + Claude 5.5`）与 **`旧模型`**（仅含默认 `Hydrogen + Gemini 3.8 + Claude 4.6`）。
4. **适配 Google 最新统一双池配额（5H + 周配额）**：同步监控每个账号的 **5 小时滑动窗口（5H）** 与 **7 天周配额** 进度条及精确重置倒计时，切号时一键同步所有已安装客户端并自动闭启运行中的程序。

---

## 工作台快捷键一览

| 快捷键 | 功能说明 |
| :--- | :--- |
| `Ctrl + K` | 打开全局快捷命令面板（支持模糊搜索切页、切换深浅主题、启停代理、一键快速启动 AI 客户端） |
| `Ctrl + B` | 折叠 / 展开左侧导航栏（`228px` 完整工作台侧栏 ↔ `44px` 极简图标轨无缝切换） |
| `Ctrl + Shift + T` | 一键切换 **曜石深色（Obsidian Dark）** / **纯净空气浅色（Air Light）** 原生双主题 |
| `Alt + 1` ~ `Alt + 8` | 极速切换 8 大功能页面（仪表盘 / 账号管理 / 进程代理 / 连接监控 / Antigravity 增强 / 用量与费用 / 运行日志 / 系统设置） |
| `Esc` | 关闭快捷命令面板 |

---

## 参考与致谢（Acknowledgements）

本项目站在以下三个优秀开源项目的肩膀上构建，特此致谢：

| 参考项目 | 开源协议 | 本项目借鉴与复用说明 |
| :--- | :--- | :--- |
| **[lbjlaq/Antigravity-Manager](https://github.com/lbjlaq/Antigravity-Manager)** | `CC BY-NC-SA 4.0` | 参考并移植了其 Google OAuth 多客户端授权管线、`cloudcode-pa.googleapis.com/v1internal` 配额拉取、跨客户端（`state.vscdb` / Keyring / `storage.json` 设备指纹）切号机制。 |
| **[netchx/netch](https://github.com/netchx/netch)** (v1.9.7) | `GPLv3` | 进程透明代理层复用了 Netch v1.9.7 的原生二进制组件（`Redirector.bin` + `nfapi.dll` + `nfdriver.sys`），并在 C# 托管层扩展了**内置 SOCKS5/HTTP 混合中转桥**、**免上游 UDP 的 TCP/DoH DNS 中转桥**、**实时连接与 SNI 监控**及**零下行黑洞看门狗自愈引擎**。 |
| **[WhiteBr1ck/agy-powertools](https://github.com/WhiteBr1ck/agy-powertools)** | `MIT` | 「Antigravity 增强」最初参考了该项目的注入桥接与本地会话解析思路（`src/Core.Enhancement/`），现已完全独立维护与深度定制裁剪：移除冗余页面/多账号/独立代理/提示词改写，新增 400ms 多会话独立流式 `tok/s`、内联 Gemini 5H/周限额条、360° 仅边框流光、侧栏运行任务高亮与 360+ 条 Antigravity 2.35+ 补充汉化词条。 |

---

## 全界面高清预览（全脱敏示例数据）

> 以下截图均由本软件 WPF 真实界面在 100% 脱敏示例数据下渲染生成，展示最新版高密度工作台视觉效果。

### 1. 仪表盘（纯净空气浅色 & 曜石深色双主题）
![仪表盘 - 浅色模式](docs/images/dashboard-light.png)
![仪表盘 - 深色模式](docs/images/dashboard-dark.png)

### 2. 账号管理 — 本地独立模式（新老模型代际识别 & 2×2 双池配额矩阵）
![账号管理页 - 本地独立模式](docs/images/accounts-light.png)

### 3. 账号管理 — 可选 AI-Tool 云端联动（独立设备指纹 + 桌面独占 + Codex 纯官方切号）
![账号管理页 - Antigravity AI-Tool 深色模式](docs/images/accounts-aitool-dark.png)
![账号管理页 - Codex AI-Tool 浅色模式](docs/images/accounts-codex-light.png)

### 4. 进程代理（Antigravity & Codex 多工具内核透明分流）
![进程代理页](docs/images/proxy-light.png)

### 5. 实时连接监控（双平台落地出口探测 · SNI 域名 · 实时网速与节点链）
![实时连接监控页](docs/images/connections-dark.png)

### 6. Antigravity 增强（界面全量汉化 · 实时 `tok/s` · 内联限额 · 360° 流光 · 运行任务高亮）
![Antigravity 增强页 - 浅色模式](docs/images/enhancement-light.png)
![Antigravity 增强页 - 深色模式](docs/images/enhancement-dark.png)

### 7. 用量与费用（顶部 5 栏多页切换：用量概览 · 最近会话 · 请求事件 · 错误事件 · 模型单价）
![用量与费用页 - 浅色模式](docs/images/pricing-light.png)
![用量与费用页 - 深色模式](docs/images/pricing-dark.png)

### 8. 系统设置（主题 · 自动刷新 · 启动行为 · 客户端路径 · 可选 AI-Tool 安全联动）
![系统设置页](docs/images/settings-light.png)

---

## 三步上手：保姆级操作指南

> **运行前提**：双击 `AIToolManager.exe` 启动时，请在 Windows UAC 弹窗中点击 **「是」**（安装 `netfilter2` 内核驱动与拦截进程流量必须具备管理员权限，程序已内置自动提权）。

---

### 第一步：配置代理与网络（进程代理与连接监控）

打开软件后，点击左侧导航栏的 **「进程代理」**（或按 `Alt + 3`），按以下 4 步完成一次性网络配置：

![进程代理配置指南](docs/images/proxy-light.png)

1. **确认要代理的目标 AI 客户端（4 张卡片支持独立勾选，运行中修改自动原地热重载）**：
   - **Antigravity Desktop** / **Antigravity CLI**：自动扫描本机安装路径（含 `language_server` 子进程），非标准便携目录可点 **「浏览…」** 手动指定；
   - **Codex Desktop** / **Codex CLI**：自动识别 Microsoft Store MSIX 包主程序（`app\ChatGPT.exe`）、`%LOCALAPPDATA%\OpenAI\Codex\bin\<hash>\codex.exe` Rust 后台引擎及 `npm`/`cargo` 原生二进制。**通过左侧「快速启动」打开受控客户端时，若对应内核目标尚未勾选，程序会自动勾选并同步热重载分流规则。**
2. **设置「本程序自身」出站网络（中间通栏卡片）**：
   - 控制**本管理器自己**去 Google 登录 OAuth 和刷新配额时的网络出口（独立于上方内核驱动开关）：
     - **`跟随系统`**（默认）：当电脑开启 Clash / v2rayN 系统代理时自动借道，关闭时自动直连；
     - **`上游代理`**（推荐软路由 / 旁路由用户）：无需系统代理，也无需启动上方进程代理，直接走下方 SOCKS5 / HTTP 代理拉取配额；
     - 配置后可点 **「测试 Google 连通性」**，出现绿色 `✓ Google OAuth 连通正常` 即表示通道畅通。
3. **填写「上游代理（SOCKS5 / HTTP）」**：
   - 选择 **`SOCKS5`** 或 **`HTTP`** 协议并填写地址与端口（如本机 `127.0.0.1 : 10808`），点击 **「测试上游代理」** 验证握手与 Google API 连通性。
4. **保持勾选核心策略开关（「DNS 与过滤策略」）**：
   - ✅ **断线自动重连**（推荐开启）：监测驱动、本地中转桥、休眠唤醒与「有上传无下载」假死黑洞，异常时自动全量重启恢复；
   - ✅ **DNS 经代理远程解析** & ✅ **DNS 走 TCP/DoH 中转**（**强烈推荐开启**）：自动在本地将 UDP DNS 转为纯 TCP / DoH 443 查询，彻底解决无 UDP 节点报 `no such host`；
   - ⚪ **拦截局域网流量**：**请保持默认关闭**（避免误拦内网 DNS 或局域网通信）。

启动代理后，可切换至 **「连接监控」**（`Alt + 4`）查看 Antigravity / Codex 实时公网出口 IP、延迟、命中节点与每一条活跃连接的 TLS SNI 域名与速率；如发现旁路直连客户端，可直接一键重启接管。

---

### 第二步：管理账号、区分新老套餐与一键切号（账号管理页）

点击左侧导航栏的 **「账号管理」**（`Alt + 2`），管理您的本地 Google Antigravity 账号（或在开启可选 AI-Tool 联动后管理云端 Antigravity & Codex 账号）：

![账号管理操作指南](docs/images/accounts-light.png)

#### 1. 添加本地账号
- **方式 A（OAuth 浏览器登录）**：点击右上角 **「＋ 添加账号」** → 点击「打开浏览器授权」（或复制授权链接到任意已登录 Google 的浏览器）→ 登录成功后自动回调；跨设备授权时将回调完整 `http://localhost:...` 网址粘贴回弹窗即可自动提取 `code`。
- **方式 B（Token / 备份批量导入）**：点击 **「批量导入」**，支持单行/多行 `1//0xxx` Refresh Token 或导出的 JSON 备份数组。

#### 2. 一眼看懂「新老套餐代际」与模型能力徽章
同样是 `PRO` 或 `FREE` 账号，开放的模型存在代际差异（Google 默认向新老套餐均开放了 `Gemini 4 Hydrogen`，因此以 **`Gemini 4 Argon / Neon`** 作为判定基准），筛选栏支持按 **`✦ 新模型`** / **`旧模型`** 一键过滤：

| 代际标签 | 判定标准 | 解锁模型阵容 | 卡片底部能力徽章 |
| :--- | :--- | :--- | :--- |
| **`✦ 新模型`** | 模型目录包含 **`Gemini 4 Argon`** 或 **`Gemini 4 Neon`** | 全系新一代模型（含 `Gemini 4 Argon`、`Neon`、`Carbon`、`Hydrogen`、`Claude Opus/Sonnet 5.5`、`GPT-OSS 120B`） | `✦ Argon/Neon · G4` + `Claude 5.5` + `GPT-120B` |
| **`旧模型`** | 模型目录**不含** `Gemini 4 Argon` 与 `Neon`（即使默认带有 `Hydrogen`） | 基础模型（仅含默认 `Gemini 4 Hydrogen`、`Gemini 3.8 Flash`、`Claude 4.6`、`GPT-OSS 120B`） | `Hydrogen · 3.8` + `Claude 4.6` + `GPT-120B` |

> **小贴士**：悬停卡片底部 **`N 个模型`** 徽章或点击 **「详情」** 可查看单模型剩余百分比与重置时间，并在详情弹窗中为本地账号绑定**独立设备指纹**。

#### 3. 2×2 双池配额进度条与一键全端切号
- **第一行（5H 窗口）**：`Gemini 5H` 与 `Claude / GPT 5H` —— 5 小时高频滑动限流窗口与精确恢复倒计时；
- **第二行（周配额）**：`Gemini 周配额` 与 `Claude / GPT 周配额` —— 7 天长周期总配额硬顶与周重置倒计时；
- 点击 **「切换账号」** 时：自动检测已安装的 `Antigravity Desktop` / `IDE` / `agy CLI` → **仅关闭当前运行中的客户端与 `language_server`** → 原子写入凭据库、Keyring 与设备指纹 → 自动重开原已打开的程序（未打开的程序绝不强行弹窗）。

---

### 第三步：日常监控、最优推荐与快速启动（仪表盘与系统设置）

#### 1. 仪表盘（首页工作台）
- **顶部三大 KPI 卡**：总览账号底座（总数 / 健康 / 异常 / `✦ 新模型`）与 Gemini / Claude 双算力池的 5H & 周配额均值；
- **中部双卡**：左侧「最优账号推荐」综合套餐等级、`✦ 新模型` 代际加分、5H（60%）+ 周配额（40%）余量自动推荐最优号；右侧「进程代理实况」实时展示纳管数、上下行速率与累计流量；
- **底部「客户端状态与快速启动」**：实时展示各端进程数/PID、透明代理分流态、凭据同步介质与一键启动。

#### 2. 快速启动代理预热守卫（防首屏加载失败）
当您点击左侧栏或仪表盘的快速启动按钮打开受代理保护的客户端，但此时**进程代理尚未开启**时，程序会自动弹出**代理启动守卫**：

<p align="center">
  <img src="docs/images/proxy-guard-light.png" width="480" alt="进程代理启动守卫与 2 秒预热弹窗"/>
</p>

- 点击 **「开启代理并启动（推荐）」** 后，程序会先拉起 `netfilter2` 内核驱动与本地中转桥，并**自动倒计时预热 2.0 秒**待拦截通道完全稳定后再打开客户端，避免代理尚未就绪导致模型列表加载失败或首包直连。

#### 3. 系统设置与多品牌快速启动管理
- 支持 **Obsidian 深色 / Air 浅色** 即时切换、自动刷新档位与防风控节流、管理员计划任务无弹窗开机自启、静默托盘启动、自定义左侧栏快速启动品牌与可执行路径，以及 1 ~ 365 天（默认 30 天）统一数据留存周期。

---

## 可选增强：AI-Tool 安全云端联动（非必须）

> **重要说明**：AI-Tool 联动完全是**可选增强模块**（默认关闭，不预置任何服务器地址）。如果你没有部署 AI-Tool，保持默认关闭即可，所有本地功能 100% 独立可用。

如果你同时运行了自建 AI-Tool 服务端，可在 **「系统设置 → AI-Tool 安全联动」** 中按需填入自己的服务地址与专用同步令牌（`atsync_...`，本机以 Windows DPAPI 加密保存）：

- **安全传输与防重放**：公网地址强制校验 HTTPS，每次请求均执行 `Bearer 哈希 + HMAC-SHA256 全请求体签名 + ±5 分钟时间窗 + 一次性 Nonce` 校验。
- **本地 / 云端严格二选一互斥**：开启 AI-Tool 联动后，账号管理页自动隐藏「本地」页签（仅保留 `Antigravity (AI-Tool)` 与 `Codex (AI-Tool)`），同时暂停本机后台定时刷新并将托盘切号引导至安全云端模式，避免本机 IP 与服务端代理池双开撞车；随时关闭联动即可立即恢复纯本地独立模式。
- **Antigravity (AI-Tool) 云端切号与防封号隔离**：
  - **AI-Tool 唯一指纹权威**：每个云端 Google 账号由 AI-Tool 服务端统一管理并下发全局唯一 4 元组设备指纹（`machineId` / `macMachineId` / `devDeviceId` / `sqmId`），切号时原子写入本地，绝不跨号共用也不反向覆盖服务端指纹；
  - **桌面独占防双开撞车**：默认开启「桌面独占」，切号时原子停用 AI-Tool 代理池调度并锁定手动停用状态，杜绝服务端 IP 与本机桌面 IP 同号并发；
  - **本机用量实时增量回传**：切号后本机产生的 Antigravity 对话记录增量、幂等回传 AI-Tool 统计看板，并在账号页实时刷新回传状态。
- **Codex (AI-Tool) 纯官方直连切号**：
  - 自动守护 `~/.codex/config.toml` 纯官方配置，原子写入 `~/.codex/auth.json` 并按需安全重启已运行的 Codex Desktop（未运行时绝不擅自拉起）；
  - 后台监测本地 Codex 主动触发的 OAuth Token 轮换并带乐观锁安全回推 AI-Tool（遇 409 冲突自动拉取服务端权威最新版），杜绝两端 `refresh_token` 互踩；
  - 增量扫描 `~/.codex/sessions` 官方记录与失败 turn，幂等回传 AI-Tool 原有 Codex 分析看板。

---

## Antigravity 增强与用量费用统计

增强功能将精简自研的界面脚本通过本机调试端口注入 Antigravity 桌面版，不修改任何客户端安装文件，只保留高频实用体验，并将全部统计看板与分账号明细收归本程序管理。

### 怎么用

1. 打开 **「Antigravity 增强」** 页（`Alt + 5`），确认 **「启用 Antigravity 增强」** 已勾选（默认开启）；
2. **从本软件启动 Antigravity**（左侧边栏或仪表盘的启动按钮），启动时会自动附加仅本机可连的调试端口；
3. 如果 Antigravity 已在外部启动而未开启调试端口，增强页会提示并提供 **「重启 Antigravity 以启用」**。

### 核心能力

- **全量界面汉化**（简体 / 繁体 / 英文）：内置针对 Antigravity `2.35+` 全面补齐的 360+ 条界面词条与动态步骤/时间/工具摘要翻译规则；
- **400ms 高频多会话独立 `tok/s`**：按 `conversationId` 独立增量流式采样，分屏多会话互不串值，生成结束后无缝回落 SQLite 精确值；
- **输入框内联 Gemini 5H & 周限额条** + **360° 仅外边框工作流光**（6 套配色）+ **左侧运行中任务翡翠胶囊高亮** + **上下文占用圆环**；
- **用量与费用看板（`Alt + 6`）**：支持按时间范围与账号筛选，顶部切换 **用量概览 / 最近会话 / 请求事件 / 错误事件 / 模型单价** 5 个独立视图；
- **免编译秒级热覆盖与 AI 接管适配**：将脚本放入 `<程序根目录>\data\enhancement\scripts-override\`（若程序目录不可写则回退 `%APPDATA%\AIToolManager\enhancement\scripts-override\`）后点 **「重新注入」** 即刻生效；内置 [`scripts/adapt-antigravity.ps1`](scripts/adapt-antigravity.ps1) 与 [`.agent/skills/maintain-enhancement/SKILL.md`](.agent/skills/maintain-enhancement/SKILL.md) 方便 Antigravity 升级时快速诊断与替身演练。

---

## 自动化构建与发版（GitHub Actions CI/CD）

仓库内置两套全自动 GitHub Actions 流水线（位于 [`.github/workflows/`](.github/workflows/)），**无需本机手动打包上传**，也无需将 Netch 二进制文件入库：

- **持续集成（[`.github/workflows/ci.yml`](.github/workflows/ci.yml)）**：每次推送 `main` 或发起 PR 时自动在 `windows-latest` 执行 Release 编译并运行 4 大核心测试套件（313 项自动化单测）。
- **自动构建与发版（[`.github/workflows/release.yml`](.github/workflows/release.yml)）**：每次创建并推送 `v*` 版本标签（或手动触发）时全自动完成：
  1. 解析版本号并同步注入 `Version` / `AssemblyVersion` / `FileVersion`；
  2. 自动下载 Netch v1.9.7 官方包，提取 `Redirector.bin`、`nfapi.dll`、`nfdriver.sys` 并执行**逐文件 SHA-256 哈希强校验**；
  3. 编译 Release 解决方案并运行全量核心单元测试门禁（不通过绝不发版）；
  4. 同步发布两个 Windows x64 单文件发行包（均已将校验后的原生驱动内嵌自解压）：
     - `AIToolManager-<tag>-win-x64-standalone.zip`（独立免运行时版，开箱即用）；
     - `AIToolManager-<tag>-win-x64-net8-lite.zip`（轻量版约 6.5 MB，适合已安装 .NET 8 Desktop Runtime 的机器）；
  5. 生成 `SHA256SUMS.txt` 与中文安装说明 + GitHub 自动变更日志，并自动创建正式 **GitHub Release**（带 `-beta` / `-rc` 后缀自动标记为 Pre-release）。

### 三种一键发版方式

1. **推荐 · 一键脚本发版（自动改 `.csproj` 版本 + 提交 + 打标签 + 推送触发）**：
   ```powershell
   .\scripts\release.ps1 -Version 1.0.0.17
   # 可先加 -DryRun 预演检查：
   .\scripts\release.ps1 -Version 1.0.0.17 -DryRun
   ```
2. **标准 Git Tag 发版**：
   ```powershell
   git tag -a v1.0.0.17 -m "Release v1.0.0.17"
   git push origin v1.0.0.17
   ```
3. **GitHub 网页手动触发**：进入仓库 **Actions → Release → Run workflow**，填入版本号（例如 `v1.0.0.17`）即可全自动编译并发布 Release。

---

## 从源码构建与本地发布

### 环境要求
- **操作系统**：Windows 10 (1809+) / Windows 11 x64
- **SDK**：[.NET 8.0 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)

### 1. 准备 Netch 原生二进制组件（仅本地编译需要，CI/CD 自动拉取校验）
出于仓库体积与 GPLv3 合规要求，`Redirector.bin`、`nfapi.dll`、`nfdriver.sys` 不直接入库。本地首次编译前请放入 [`src/assets/bin/`](src/assets/bin/README.md) 目录：

1. 下载 [netchx/netch v1.9.7 官方发布包 `Netch.7z`](https://github.com/netchx/netch/releases/download/1.9.7/Netch.7z)；
2. 解压后，将 `Netch/bin/` 目录下的 **`Redirector.bin`**、**`nfapi.dll`**、**`nfdriver.sys`** 复制到 `src/assets/bin/`。

### 2. 编译、测试与单文件打包

```powershell
# 1. 编译 Release 版本
dotnet build src\AIToolManager.sln -c Release

# 2. 运行全量自动化单元测试（AIToolManager.Tests 会在屏幕外真实渲染窗口验证 6 档 DPI 排版，需桌面会话）
dotnet test src\AIToolManager.sln -c Release --no-build

# 3. 本地发布独立单文件（零运行时依赖）
dotnet publish src\AIToolManager\AIToolManager.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true

# 或发布轻量单文件（约 6.5 MB，需已安装 .NET 8 Desktop Runtime）
dotnet publish src\AIToolManager\AIToolManager.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

---

## 常见问题排查（FAQ）

<details>
<summary><b>Q0：我没有部署 AI-Tool 服务端，可以正常使用 AIToolManager 吗？</b></summary>

完全可以！AI-Tool 联动只是**默认关闭的可选增强功能**。不配置 AI-Tool 时，本地 Antigravity 多账号管理与一键全端切号、多品牌内核级进程透明代理（含 Antigravity / Codex / 自定义程序）、实时连接监控、Antigravity 界面增强与本地用量费用统计全部 100% 独立正常运行。
</details>

<details>
<summary><b>Q1：为什么 Codex 桌面版每次新开对话第一次提问总是「正在重新连接 1/5 → 5/5」？</b></summary>

Codex Desktop（Microsoft Store MSIX）的 Rust 后台引擎位于 `%LOCALAPPDATA%\OpenAI\Codex\bin\<hash>\codex.exe`，新会话首次请求默认优先直连 WebSocket 且不走 Windows 系统代理，直连被重置 5 次后才会回退到 HTTP 系统代理。

**解决方法**：
1. 在「进程代理」确认已勾选 **Codex Desktop** 并启动代理（或直接通过左侧栏「快速启动 → Codex 桌面版」，程序会自动启用 Codex Desktop 内核规则并热重载）；
2. 重启一次当前已打开的 Codex 桌面版即可，后续每次新对话首包都会直接经内核透明代理与远程 DNS 建连，零重试。
</details>

<details>
<summary><b>Q2：打开 Antigravity 提示 <code>dial tcp: lookup oauth2.googleapis.com: no such host</code> 怎么办？</b></summary>

1. 进入 **「进程代理」** 页，确保已同时勾选 **「DNS 经代理远程解析」** 与 **「DNS 走 TCP/DoH 中转（兼容无 UDP 与 HTTP，推荐）」**；
2. 确保 **「拦截局域网流量」** 处于**关闭**状态；
3. 先启动进程代理（或通过侧栏「快速启动」由 2 秒预热守卫拉起客户端），不要在未开代理时提前打开客户端。
</details>

<details>
<summary><b>Q3：代理运行一段时间后如果上游节点闪断或出现「只有上传、没有下载」，需要手动关开代理吗？</b></summary>

不需要。请确保勾选了 **「断线自动重连」**：
- 内置看门狗每 8 秒会对 `netfilter2` 驱动、本地 `127.0.0.1` 中转桥和上游代理做端到端健康探活；
- 一旦检测到连续 2 个周期持续有上行请求（`↑ ≥ 1 KiB`）但下行恒为 `0 B`（`↓ = 0 B`），看门狗会自动执行完整的「释放中转桥与 `aio_free` → 内核排空 → 重新 `aio_init`」全量停启自愈。
</details>

<details>
<summary><b>Q4：账号数据、使用情况与配置文件保存在哪里？如何迁移旧版本数据？</b></summary>

- **默认路径（开箱便携）**：程序根目录下的 `data\` 文件夹（内含 `config.json`、`accounts.json` / `accounts/`、`device_original.json`、`enhancement/` 增强统计与价目表、`traffic-history.json`、`codex-usage-cursor.json`、`google-usage-cursor.json`、`logs/` 等全部数据）；仅当程序目录只读不可写时，才自动回退到 `%APPDATA%\AIToolManager`；
- **自动无损迁移**：首次启动新版本时，若 `data\` 为空，程序会自动按优先级从旧目录 `%APPDATA%\AIToolManager` 或更早的 `%APPDATA%\AntigravityAccountManager` 无损复制全部数据（跳过临时 `warmup-profiles\`，**绝不删除旧目录**，保留作备份）；如需手动重新导入，可在 **「系统设置 → 本地数据、日志与备份」** 中点击 **「从旧目录迁移」**（覆盖前自动生成 `.pre-migrate.bak` 备份）。
</details>

<details>
<summary><b>Q5：增强页一直显示「等待 Antigravity」，或者界面里没有出现增强效果？</b></summary>

- 增强只在 Antigravity **从本软件启动**时生效：请用左侧边栏或仪表盘的启动按钮打开它；若已在外部运行，在增强页点击 **「重启 Antigravity 以启用」**；
- 增强页显示 **「与当前 Antigravity 不兼容」** 说明客户端大版本升级后脚本需适配，期间账号与进程代理完全不受影响；可使用 `$env:AGY_STANDIN = "1"; dotnet test src\tests\Core.Enhancement.Tests --filter StandInRehearsalTests` 无重启演练验证。
</details>

---

## 项目结构

```text
AIToolManager/
├── .github/
│   └── workflows/
│       ├── ci.yml            # Push / PR 持续集成：Release 构建 + 313 项核心单测
│       └── release.yml       # 打 v* 标签或手动触发自动拉取校验 Netch、双包打包并发布 GitHub Release
├── docs/
│   └── images/               # README 全界面 100% 脱敏高清预览截图（浅色 / 深色双主题）
├── scripts/
│   ├── adapt-antigravity.ps1 # Antigravity 增强脚本一键诊断与热覆盖调试工具
│   └── release.ps1           # 本地一键升版、打标签并推送触发自动发版脚本
├── src/
│   ├── AIToolManager.sln
│   ├── AIToolManager/        # WPF 主程序（Obsidian/Air 双主题、可折叠侧栏、Ctrl+K 命令面板、8 大工作台视图与托盘守卫）
│   ├── Core.Accounts/        # 账号领域层（OAuth 授权管线、双池配额刷新、新老套餐代际分析、全端切号与指纹、可选 AI-Tool 安全联动）
│   ├── Core.Proxy/           # 进程代理层（netfilter2 驱动服务、混合中转桥、TCP/DoH DNS 解析器、实时连接与出口探测、看门狗自愈）
│   ├── Core.Common/          # 公共基础层（多端客户端自动发现含 MSIX/Codex、配置原子读写、老目录平滑迁移、滚动日志）
│   ├── Core.Enhancement/     # Antigravity 增强层（自研精简界面脚本与热覆盖、调试端口注入宿主、本地会话统计引擎与单价估算）
│   ├── assets/bin/           # Netch v1.9.7 原生二进制放置目录（不入库，CI 自动校验拉取）
│   └── tests/                # xUnit 自动化单元测试套件（共 332 个用例；覆盖账号、代理、AI-Tool 联动、平滑迁移、增强与 6 档 DPI 排版）
└── README.md
```

---

## 开源协议与合规声明

- **Netch 原生组件（GPLv3）**：进程代理所使用的 `Redirector.bin`、`nfapi.dll`、`nfdriver.sys` 来自 [netchx/netch](https://github.com/netchx/netch)（遵循 **GPLv3** 协议）。分发本软件或其衍生版本时，必须以 GPLv3 兼容方式开源并提供显著的来源声明。
- **Antigravity-Manager 参考设计（CC BY-NC-SA 4.0）**：账号管理与切号逻辑参考自 [lbjlaq/Antigravity-Manager](https://github.com/lbjlaq/Antigravity-Manager)（遵循 `CC BY-NC-SA 4.0` 署名-非商业性使用-相同方式共享协议），**严禁将本项目用于任何闭源分发或商业售卖用途**。
- **agy-powertools 参考实现（MIT）**：「Antigravity 增强」早期参考了 [WhiteBr1ck/agy-powertools](https://github.com/WhiteBr1ck/agy-powertools)（遵循 **MIT** 协议），现已独立裁剪与二次开发，原许可证全文保留于 [`src/Core.Enhancement/Injection/LICENSE-agy-powertools.txt`](src/Core.Enhancement/Injection/LICENSE-agy-powertools.txt)。
- **隐私与免责声明**：本工具仅供个人学习与管理自有 AI 客户端账号使用。未启用可选的 AI-Tool 联动时，所有 OAuth Token、配额快照与设备指纹均仅保存在用户本地计算机磁盘，绝不上传至任何第三方服务器；启用联动时也仅与用户自行配置的私有 AI-Tool 地址加密通信。
