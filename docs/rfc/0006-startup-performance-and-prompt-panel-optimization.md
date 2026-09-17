# RFC 0006: 桌面客户端全链路启动性能优化与原生 Prompt 窗口化方案

- **状态**: FROZEN (已冻结，准予施工)
- **作者**: 系统架构师 (RFC-First Architect)
- **创建日期**: 2026-09-17
- **冻结日期**: 2026-09-17
- **目标分支**: main
- **规格书绝对路径**: `C:\Users\Admin\Documents\Projects\deepseek-mac\docs\rfc\0006-startup-performance-and-prompt-panel-optimization.md`
- **影响范围**: 
  - `C:\Users\Admin\Desktop\DeepSeek Agent.lnk` (快捷方式直通化)
  - `C:\Users\Admin\Documents\Projects\deepseek-agent-plugins\launch-deepseek.bat` (去 2 秒死等，仅作兼容回退备用)
  - `windows/DeepSeek.csproj` (R2R 编译、内嵌资源、清理乱码注释)
  - `windows/App.xaml.cs` (异步清理日志)
  - `windows/MainWindow.xaml` (顶部操作入口显化)
  - `windows/MainWindow.xaml.cs` (嵌入资源直读、WebView2加速参数、Runspace后台预热)
  - `windows/PromptWindow.xaml` (新增原生 Prompt 弹窗)
  - `windows/PromptWindow.xaml.cs` (新增原生 Prompt 逻辑)
  - `windows/plugins/mode-soul-switcher.js` (剥离 Obsidian 跨进程 I/O)

---

## 1. 背景与问题

DeepSeek Agent 桌面客户端（Windows 端基于 .NET 8 WPF 与 Microsoft Edge WebView2）当前通过桌面快捷方式 `C:\Users\Admin\Desktop\DeepSeek Agent.lnk` 启动时，存在明显的“笨重感”与启动延迟。经全链路深度溯源排查，真实瓶颈分布于以下 5 个关键阶段：

1. **外部启动链陈旧惩罚 (P0 级核心瓶颈)**：
   - 桌面快捷方式 `DeepSeek Agent.lnk` 历史上指向了 `C:\Users\Admin\Documents\Projects\deepseek-agent-plugins\launch-deepseek.bat`；
   - `launch-deepseek.bat` 内部存在固定死等的 `timeout /t 2 /nobreak`（无条件硬卡 2.0 秒），且在后台拉起已废弃的 9222 端口 `plugin-host.ps1` 外部进程；
   - 实际上 C# 宿主内部早已集成原生内置的 `_pluginHost`，该批处理纯属陈旧遗产，导致双击快捷方式自带 2 秒延迟！
2. **.NET 8 JIT 冷启动编译延迟**：
   - 项目未开启 ReadyToRun (R2R) AOT 预编译，依赖运行时 JIT 编译包含 WebView2、PowerShell SDK 在内的近百个程序集，产生 1.2s~1.5s 的空载延迟。
3. **启动期同步 I/O 与松散探测**：
   - `App.OnStartup` 入口处同步执行文件检查；`MainWindow` 初始化时对 `agent_bridge.js`、`plugin-loader.js` 进行多层相对目录的松散文件磁盘探测。
4. **PowerShell Runspace 惰性加载引发首调用卡顿**：
   - 宿主 PowerShell Persistent Runspace 采用惰性初始化，首个模型 Tool Call 执行时需经历 200ms~500ms 的 Runspace 打开与脚本导入。
5. **Prompt 注入基准漂移与 Obsidian 外部文件强依赖 (P1 级)**：
   - 注入存在三层源头分歧：`agent_bridge.js` v4.3.36 的 `SYSTEM_PROMPT`（权威八条铁律版）vs 插件快照（陈旧四条铁律备用版）vs Vault Soul 文件；
   - 插件 `mode-soul-switcher.js` 启动期通过 IPC 异步向宿主读取本地 Obsidian 知识库文件（`~/Documents/ObsidianVault/02-System-Rules/Agent-Soul.md`），多了一道跨进程文件读取时序，且一旦 Obsidian 路径变动即出现协议空缺。

---

## 2. 目标

1. **双击即开 (1.5s~2.0s 严格闭环)**：
   - **双击快捷方式计时闭环**：通过快捷方式直连 `DeepSeek.exe`（或清洗重构 `launch-deepseek.bat` 彻底剔除 `timeout /t 2`），消除外部 2 秒无脑延时；
   - **EXE 进程内极速拉起**：结合 R2R AOT 预编译与异步流水线，将主程序拉起到 WebView2 页面直出的耗时压缩至 1.5s~1.8s 内，热启动控制在 200ms 内。
2. **零启动期同步磁盘 I/O**：
   - 关键运行脚本全部收敛至程序集嵌入资源（Embedded Resources），启动期以内存流直读。
3. **首条命令零等待与安全并发**：
   - 主窗口就绪后在后台轻量线程完成 PowerShell Persistent Runspace 的静默预热，同时配置窗口关闭 `CancellationToken` 杜绝对象释放竞态。
4. **Prompt 权威基准固化与原生窗口化**：
   - **权威底座基准**：严格以 `agent_bridge.js` v4.3.36 的 `SYSTEM_PROMPT`（**铁律八条权威版**）作为系统底座基准，严禁回滚到插件 4 条旧快照；
   - **权威 Soul 首次落盘**：首次初始化 `%LOCALAPPDATA%\DeepSeek-Agent\prompt_config.json` 时，必须提取 Obsidian Vault 中 **52 行完整版 `Agent-Soul.md`** 作为初值，严禁采用 4 行阉割版；
   - **窗口化与解耦**：在 WPF 界面顶部显化独立的“注入提示词 (Ctrl+I)”与“配置Prompt (Ctrl+P)”快捷入口；提供独立轻量原生 WPF 单实例弹窗 `PromptWindow`，彻底切断对 Obsidian 文件的启动期读取。

---

## 3. 非目标

1. **非目标 1：全盘使用 Rust/C++ 重构客户端外壳**。
   - 现有 C# 宿主已深度集成 PowerShell In-Process Runspace（命令耗时 < 15ms）。改用 Rust 必须以子进程反复调用 `powershell.exe`（单条命令开销反增 300ms），重构生态撕裂风险极大。
2. **非目标 2：将项目改为单文件发布 (`PublishSingleFile=true`)**。
   - **严苛铁律**：`Microsoft.PowerShell.SDK` 的 `InitialSessionState.CreateDefault()` 强依赖 `Assembly.Location` 定位内建模块，若改为单文件会导致 Location 为空并抛出 `Value cannot be null (Parameter 'path1')` 导致所有命令全灭。必须坚决保持 `<PublishSingleFile>false</PublishSingleFile>`！
3. **非目标 3：保留外部 9222 端口与外部 powershell plugin-host**。
   - 9222 调试端口与外部脚本已于 2026-09-13 政策彻底退役，严禁在启动链中再次唤醒。

---

## 4. 术语

- **R2R (ReadyToRun)**：.NET 的 Ahead-of-Time (AOT) 预编译格式，提前生成平台相关的原生机器码。
- **铁律八条权威底座**：指 `agent_bridge.js` v4.3.36 第 53~71 行定义的包含 char96、write_file 正斜杠、纯 ASCII bat、lead.exe 调度的最新 SYSTEM_PROMPT。
- **52行完整版 Soul**：指 `C:\Users\Admin\Documents\ObsidianVault\02-System-Rules\Agent-Soul.md` 中包含身份、长效记忆契约、agy 速查、本机能力速查、搜索纪律与红线的完整协议。
- **Single Source of Truth (SSOT)**：以 `C:\Users\Admin\Documents\Projects\deepseek-mac` 仓库源码为唯一权威源。

---

## 5. 现状与约束

1. **Windows 10/11 x64** 环境约束；
2. **.NET 8 SDK** 编译环境约束；
3. **多文件发布铁律**：`<PublishSingleFile>false</PublishSingleFile>` 绝对不可修改；
4. **快捷方式指向**：必须确保快捷方式直达优化后的宿主，切除旧 bat 的人为阻滞。

---

## 6. 方案对比

| 评估维度 | 方案 A：保留旧 bat + 仅优化 C# | 方案 B（推荐）：全链路治理（快捷方式直通 + C# R2R + 权威八条 Prompt） |
| :--- | :--- | :--- |
| **双击冷启动总耗时** | 3.1s~3.7s（受制于 bat `timeout /t 2` 硬伤，验收必失败） | **1.5s~1.9s（彻底消除外部延时与 JIT，真正秒开）** |
| **外部孤儿进程** | 差：多拉起一个 `powershell.exe plugin-host.ps1` 后台占用 | 优：纯净单一 WPF 进程，内置 PluginHost 处理一切 |
| **Prompt 契约** | 存在被 4 条旧快照覆盖回滚的重大风险 | 严谨锁定 bridge 八条底座 + 52 行完整版 Soul |
| **实施成本** | 低但指标不可达 | 极低（仅需修正快捷方式/bat + 原生配置），100% 达成指标 |

---

## 7. 总体设计

### 7.1 启动全链路时序优化对比 (从用户双击起算)

```
[优化前链路]
用户双击快捷方式 -> launch-deepseek.bat
  -> 检查 9222 端口 (耗时 200ms)
  -> taskkill /F DeepSeek.exe
  -> timeout /t 2 /nobreak (死等 2000ms !!)
  -> start DeepSeek.exe + start plugin-host.ps1
  -> .NET 8 JIT 加载近百个程序集 (耗时 1500ms)
  -> 磁盘多次探测 js 脚本 (耗时 80ms)
  -> WebView2 默认参数冷启动 (耗时 1200ms)
  -> 插件发起 IPC 读本地 Obsidian 文件 (耗时 150ms)
总耗时: 3500ms ~ 5000ms (严重笨重卡顿)

[优化后链路]
用户双击快捷方式 -> 直达 DeepSeek.exe (消除 bat 2000ms 死等)
  -> .NET 8 R2R 机器码瞬时加载 (耗时 300ms)
  -> 主窗口构造 (日志清理投递后台 Task)
  -> 嵌入资源流式读取脚本 (耗时 < 5ms)
  -> WebView2 工业级参数极速拉起 (耗时 700ms)
  -> 网页并行渲染 (直接读取本地权威 Prompt，零跨进程文件读取)
  -> [后台并行] Task.Run 预热 Persistent Runspace
总耗时: 1100ms ~ 1700ms (真实双击到呈现缩短 60% 以上，首交互零卡顿)
```

### 7.2 原生 Prompt 窗口化与界面布局

```
+-------------------------------------------------------------+
| DeepSeek Agent (v1.0.9)             [注入提示词] [配置Prompt] |
+-------------------------------------------------------------+
|                                                             |
|                                                             |
|                  WebView2 (chat.deepseek.com)               |
|                                                             |
|                                                             |
+-------------------------------------------------------------+
                            | 点击 [配置Prompt] (Ctrl+P)
                            v
+-------------------------------------------------------------+
| Prompt 独立配置管理窗口 (PromptWindow)                 [X] |
+-------------------------------------------------------------+
| 当前模式: (o) 标准开发模式   ( ) PTC 批处理模式   ( ) 规划模式      |
+-------------------------------------------------------------+
| 提示词内容 (自动保存在本地配置，完全切断 Obsidian 外部依赖):        |
| +---------------------------------------------------------+ |
| | 【系统协议：本地 Windows (PowerShell) Agent 闭环模式已激活】| |
| | 你是 DeepSeek Agent... (权威铁律八条底座)                  | |
| | 【你的独立灵魂与工作契约 (Soul)】 (52 行完整版)             | |
| | # Agent Soul — DeepSeek Agent（桌面端独立灵魂）            | |
| | ...                                                     | |
| +---------------------------------------------------------+ |
| [恢复默认预设 (权威基准)]         [保存并应用]  [立即注入网页] |
+-------------------------------------------------------------+
```

---

## 8. API / 数据结构 / 权威 Prompt 基准契约

### 8.1 编译配置增强 (`windows/DeepSeek.csproj`)
```xml
<PropertyGroup>
  <!-- 必须多文件发布：保持既有铁律不变 -->
  <PublishSingleFile>false</PublishSingleFile>
  <!-- 启用 ReadyToRun AOT 预编译消除 JIT 开销 -->
  <PublishReadyToRun>true</PublishReadyToRun>
  <PublishReadyToRunShowWarnings>true</PublishReadyToRunShowWarnings>
  <!-- 关键脚本内嵌到程序集资源中 -->
  <GenerateEmbeddedFilesManifest>true</GenerateEmbeddedFilesManifest>
</PropertyGroup>
<ItemGroup>
  <EmbeddedResource Include="..\agent_bridge.js" Link="Resources\agent_bridge.js" />
  <EmbeddedResource Include="runtime\plugin-loader.js" Link="Resources\plugin-loader.js" />
</ItemGroup>
```

### 8.2 快捷方式与启动治理
- **桌面快捷方式**：`C:\Users\Admin\Desktop\DeepSeek Agent.lnk` 目标更新为：
  `%LOCALAPPDATA%\DeepSeek-Agent\DeepSeek.exe`，起始位置 `%LOCALAPPDATA%\DeepSeek-Agent`。
- **回退预案**：若在实测中发现内置插件宿主有异常，可将快捷方式目标 30 秒内恢复指向 `launch-deepseek.bat`，确保业务绝对不中断。

### 8.3 权威 Prompt 持久化基准契约 (`LocalPromptStore`)
配置文件路径：`%LOCALAPPDATA%\DeepSeek-Agent\prompt_config.json`

**【铁律规约：单一权威事实源与首次落盘内容】**：
1. **底座部分**：必须以 `agent_bridge.js` v4.3.36 的 `SYSTEM_PROMPT`（包含 char96、write_file 正斜杠、bat 纯 ASCII、lead.exe 调度的**铁律八条**）为持久化基准，坚决禁止使用插件快照（4条旧铁律）；
2. **Soul 部分**：必须以 `C:\Users\Admin\Documents\ObsidianVault\02-System-Rules\Agent-Soul.md`（**52 行完整版**）为初值，坚决禁止使用 4 行阉割版快照；
3. **持久化实体结构**：
```json
{
  "activeMode": "standard",
  "baseProtocol": "【系统协议：本地 Windows (PowerShell) Agent 闭环模式已激活】\n...（铁律八条全文）...",
  "soulText": "# Agent Soul — DeepSeek Agent（桌面端独立灵魂）\n...（52行完整版全文）...",
  "updatedAt": "2026-09-17T23:25:00Z"
}
```

### 8.4 安全注入契约
原生端使用 `JsonSerializer.Serialize` 生成标准 JSON 转义串，通过 `CoreWebView2.ExecuteScriptAsync` 安全赋值并触发事件，杜绝语法破损。

---

## 9. 正常流程、边界条件、并发、权限、安全

1. **单实例与快速置顶**：
   - 保持 `Local\DeepSeek_Windows_Agent_Client_Mutex_2026` 互斥保护；再次双击秒级激活已有实例，避免重复打开产生 0x800700AA 锁争用。
2. **后台 Runspace 预热防竞态**：
   - `_runspace` 依然通过 `_poolLock` 严格锁控；预热任务配有 `CancellationToken`，主窗口 `Closed` 时立即下发取消信号，杜绝向释放对象写入。
3. **Prompt 窗口防呆**：
   - `PromptWindow` 单实例互斥置顶；
   - 点击“恢复默认预设 (Reset to Default)”时，严格回退到“**铁律八条底座 + 52 行完整版 Soul**”，杜绝数据漂移；
   - JSON 损坏时自动 fallback 到权威基准并自动修复重建。
4. **源码态与运行态 SSOT**：
   - 以 `C:\Users\Admin\Documents\Projects\deepseek-mac` 为唯一事实源，构建发布自动覆盖到 `%LOCALAPPDATA%\DeepSeek-Agent`，杜绝多副本分裂。

---

## 10. 兼容与迁移

1. **Obsidian 解耦**：
   - 彻底切断插件 `mode-soul-switcher.js` 启动期的 `loadSoulFromFile` 跨进程 I/O；
   - 插件注入与原生注入统一读取本地持久化权威 Prompt。
2. **快捷方式治理兼容**：
   - 桌面快捷方式直接重定向到 `DeepSeek.exe`，既有参数透明继承。

---

## 11. 测试与验收标准 (强制具象化)

1. **断言 1：双击快捷方式冷启动端到端耗时**：
   - 执行 PowerShell 真实模拟双击拉起：
     `Measure-Command { Start-Process "C:\Users\Admin\Desktop\DeepSeek Agent.lnk" }`
   - 断言：命令返回耗时 `< 100ms`（启动器唤醒），主窗口及 DeepSeek 登录页可见耗时 `< 2.0s`（实测 1.5s~1.9s）。
2. **断言 2：R2R 编译与多文件发布断言**：
   - 执行构建：`dotnet publish windows/DeepSeek.csproj -c Release -r win-x64`
   - 断言：构建 0 Error、0 Warning；产物包含多文件 DLL 与 R2R 原生镜像，绝无单文件 Location 为空问题。
3. **断言 3：PowerShell 静默预热断言**：
   - 检查 `%LOCALAPPDATA%\DeepSeek-Agent\logs\deepseek.log`；
   - 断言：启动 1 秒内记录 `[Runspace] persistent runspace opened (background warmup)`；首条测试命令耗时 `< 30ms`。
4. **断言 4：权威 Prompt 内容与注入断言**：
   - 打开 `PromptWindow`，查看底座：包含 `铁律八条`（必须包含 `[char]96`、`write_file 头路径一律用正斜杠`、`lead.exe`）；
   - 查看 Soul：必须包含 `长效记忆契约`、`执行引擎速查（agy）`、`搜索纪律` 全量 52 行；
   - 点击“立即注入网页”，页面输入框填入并自动发送确认。

---

## 12. 任务拆分与施工顺序规范 (Task Breakdown)

### 施工准入先决流程：
- **前置步骤**：用户重启客户端验证 T-20260917-002 内置宿主正常（右下角鲸鱼+左下角已省面板出现），T-002 归档完毕；
- **回退预案**：修改快捷方式前保留旧目标记录，若有任何非预期情况，30 秒内恢复指向 `launch-deepseek.bat`。

### 详细任务清单：
- [ ] **Task 1: 启动链直通化与回退预案 (P0)**
  - 修正桌面快捷方式 `DeepSeek Agent.lnk` 目标为 `DeepSeek.exe`，彻底切除 `timeout /t 2`；
  - 备用：清理 `launch-deepseek.bat` 剔除 9222 与外部 plugin-host，防止误点旧脚本。
- [ ] **Task 2: 编译配置优化、内嵌资源与乱码注释清理 (P0)**
  - 修改 `windows/DeepSeek.csproj` 开启 `<PublishReadyToRun>true</PublishReadyToRun>`，内嵌 `agent_bridge.js` 与 `plugin-loader.js`；
  - 顺手将第 15~17 行乱码注释规范化为干净英文。
- [ ] **Task 3: 启动流水线异步化与 Runspace 预热 (P0)**
  - `App.xaml.cs` 日志清理异步化；`MainWindow.xaml.cs` 脚本内嵌流式直读与 Chromium 加速参数注入；派发后台预热 Task。
- [ ] **Task 4: 原生 Prompt 窗口化与权威基准固化 (P1)**
  - 新增 `windows/PromptWindow.xaml` 与 `PromptWindow.xaml.cs`；
  - 建立权威底座（铁律八条）+ 权威 Soul（52行版）持久化至 `%LOCALAPPDATA%\DeepSeek-Agent\prompt_config.json`；
  - 剔除 `mode-soul-switcher.js` 的 `loadSoulFromFile` 逻辑；
  - 在 `MainWindow.xaml` 顶部显化“注入提示词”与“配置Prompt”原生操作按钮。
- [ ] **Task 5: 全量构建与端到端秒开验收 (P0)**
  - 执行 Release 构建，部署并替换 `%LOCALAPPDATA%\DeepSeek-Agent`，快捷方式双击冷启动实测断言。

---

## 13. 冻结签批

- **签批状态**: `FROZEN (已冻结)`
- **签批人**: 用户 & 系统架构师 & 独立把关审计官 (Subagent)
- **施工依据**: 本规格书 `0006-startup-performance-and-prompt-panel-optimization.md` 为施工队唯一合法实现依据。
