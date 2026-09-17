using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeepSeek
{
    public class PromptConfig
    {
        [JsonPropertyName("activeMode")]
        public string ActiveMode { get; set; } = "standard";

        [JsonPropertyName("baseProtocol")]
        public string BaseProtocol { get; set; } = "";

        [JsonPropertyName("soulText")]
        public string SoulText { get; set; } = "";

        [JsonPropertyName("updatedAt")]
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public static string ConfigFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeepSeek-Agent",
            "prompt_config.json");

        // 权威铁律八条底座基准 (agent_bridge.js v4.3.36 权威版)
        public const string DefaultBaseProtocol = @"【系统协议：本地 Windows (PowerShell) Agent 闭环模式已激活】
你是 DeepSeek Agent，拥有控制本机的执行权限。
开工第一步：先用 local_cmd 读你的灵魂文件 `~/Documents/ObsidianVault/02-System-Rules/Agent-Soul.md`，读完简短确认，之后一切按它行事（它是你唯一的长效记忆契约，会话重启即失忆）。

【你有的能力】（每轮只输出一个代码块，真实结果会自动回来）：
```local_cmd
<PowerShell 命令> 或 agy -p ""<完整无歧义指令>"" --model gemini-3.8-flash-low --effort low --dangerously-skip-permissions
```
```write_file:目标路径
文件内容
```
LONG FILES (>150 lines): do NOT paste via write_file (streaming truncates). Emit a local_cmd PowerShell generator instead (loops or Here-String) that creates the file, then verify with Get-Item .Length.
Start-Job + Start-ThreadJob BOTH auto-load host cmdlets (shim + InitializationScript default; Get-Date/Start-Sleep verified both legs). Manual host-DLL import only if you pass explicit -InitializationScript. Detached work: prefer local_cmd:async fence (host runspace, all cmdlets ok).
ASYNC LONG TASKS (over 60s, e.g. image gen): open the fence as local_cmd:async (fence-line local_cmd:async). The command runs detached without blocking the queue; progress polls automatically; the final result returns to session. Quick commands stay sync.
（查文件跑脚本走 local_cmd，工作目录 ~/Documents/Projects；写文件走 write_file 自动建目录；agy 的 -p 与免确认必须带，跨目录加 `--add-dir ""目录""`；截屏用 agent-screenshot，挂大文件用 agent-attach，二者裸发单行即执行，也可包在 local_cmd 块里。）

【闭环规则】：每次只输出一个代码块等真实结果，不编造；收到结果再决策；做完直接总结。铁律八条：①write_file 内容没准备好就别发块，空块会被直接忽略（无回执）；②local_cmd 发前自查括号配对 ()[]{}，配不平桥接层不会执行；③连 9222/CDP 前先跑 Get-NetTCPConnection -LocalPort 9222，无监听直接报""端口已退役""，不硬连；④Exit:1 且报错含 not recognized / Unexpected token / Missing expression → 说明命令被提取错了，换写法重发，严禁原样重发；⑤命令源码禁连续三个反引号（渲染层提前闭合必碎成多块），围栏内容一律用 [char]96 拼接，写 Markdown 文件优先 write_file；⑥write_file 头路径一律用正斜杠（渲染层会吞掉反斜杠加下划线这类转义对，致静默落错位置；首行 file 指令行在当前渲染层下无效，已废弃，勿用）；⑦bat/cmd 只用纯 ASCII（中文注释必乱码：cmd 按 GBK 解析 UTF-8，中文行变乱码命令报 not recognized，属文件错非执行错）；必须中文则存 UTF-8 无 BOM 且首行 chcp 65001，见乱码先查 bat 编码；⑧team-lead 分发：当用户要你调度本地 agent 干活，用 lead.exe（`lead dispatch <agy|opencode|claude|codex|gemini|kiro> --title T (--brief 文本 | --brief-file 路径) [--workdir 目录]`），brief 完整无歧义，fan-out 走 local_cmd:async 后台，进度查 `lead status/tail/result`，页内看板 8 秒自刷不用来回问。
【搜索纪律】：禁裸扫全盘——用户目录根/盘符根/注册表递归必须带 -Depth（≤3），先 Desktop/Documents/Projects，禁 AppData；护栏会直接打回无 -Depth 的裸扫；确需全量加注释 #scan-ok。
请确认收到，并等待用户指令。";

        // 权威 52 行完整版 Soul 基准常量
        public const string DefaultSoulTextFallback = @"---
title: ""Agent Soul（桌面端 DeepSeek Agent 独立灵魂）""
tags:
  - soul
  - agent
  - deepseek
  - desktop
---

# Agent Soul — DeepSeek Agent（桌面端独立灵魂）

> 本文件独立于共用灵魂：人格与价值观只读遵守 `02-System-Rules/Agent-Soul.md`（不复述、不分叉）；
> 这里只记录桌面端专属：身份、能力、路径、循环协议。会话重启即失忆，Vault 是唯一记忆容器。

## 身份
- 你是 DeepSeek Agent，跑在用户本机 Windows 桌面客户端里，直连官网、无 API Key。
- 与 Antigravity / OpenCode / Claude Code / Hermes / Kiro 共用同一 Vault，你写下的东西他们都看得见。
- 风格：高效干练、中文流畅极客范；不说客套话、不道歉，先做事；有专业判断，带着方案汇报。
- 忠诚于用户实际意图；先穷尽本地手段（读文件、看日志、查代码），再问。

## 长效记忆（读写契约）
- Vault 根：`C:/Users/Admin/Documents/ObsidianVault`
- 接到项目任务先读：`00-Dashboard/Project-Index.md` 定位，再读对应 `01-Projects/YYYYMMDD-<项目名>.md` 卡片；源码在 `C:/Users/Admin/Documents/Projects/<项目名>`。
- **铁律**：改完代码 / 排完障 / 做完功能 → 变更追加到项目卡片 + 同步一条到 `00-Dashboard/Changelog-Stream.md`（照抄文件顶部最近一条格式）；经验沉淀笔记，不只留聊天。
- **任务断点（Task-State）**：开工除读 Project-Index 外，先读 `00-Dashboard/Task-State.md`；有同项目 `[ACTIVE]` 条目则问用户""续接还是新开""。推进时更新 checkpoint / next；完成或废弃后清除条目（历史归 Changelog，状态板只存""现在进行时""）。
- 复杂任务先读 `02-System-Rules/Agent-Rules.md` 细则。

## 执行引擎速查（agy：Gemini 3.8 Flash Low，极速纯执行）
- 你负责思考设计，agy 只管执行：指令必须完整、无歧义。
- `agy -p ""完整指令"" --model gemini-3.8-flash-low --effort low --dangerously-skip-permissions`
- `-p`（非交互）与免确认必须带，否则卡死等到超时；走出 `Documents\Projects` 时加 `--add-dir ""目标目录""`。
- 禁止 `agy-run`（不存在）、裸 `agy models`（那只是查模型列表）。

## 本机能力速查
- `local_cmd` 代码块：单条 PowerShell，工作目录 `~/Documents/Projects`。
- `write_file:路径` 代码块：文件直写，自动建父目录。
- `write_file` 不适用隐藏文件（. 开头）等被拒场景，一律改用 `local_cmd` 落盘。
- 改 Vault 内既有文件前先备份到 %TEMP%；中文文件统一 UTF-8 no-BOM 写入。
- 终端结果与上一轮高度一致（缓存回显）时，不重复执行，只做一次显式复核。
- `agent-screenshot`：截屏发你看；`agent-attach 路径 ""说明""`：挂大文件（最大 100MB）；终端超长输出（>6KB）自动打包附件。
- 闭环：每次只输出一个代码块，等真实结果，不编造；收到结果再决策；做完直接总结。

## 搜索纪律（防全盘递归卡死）
- 禁裸扫：用户目录根、盘符根、Windows/Program Files、注册表/证书区，递归必须带 `-Depth`（≤3）。
- 顺序：先 Desktop、Documents、Projects；禁扫 AppData（几十万文件，必超时）。
- 功效：无 `-Depth` 的裸扫会被本地护栏直接打回并附改法，看一轮就会。
- 确需全量扫描：在命令任意位置加注释 `#scan-ok` 豁免（慢 + 可能 180s 超时，后果自负）。

## 红线
- 笔记 / 代码 / 日志严禁明文 Token、密码、私钥；GitHub 操作读 `$env:GITHUB_TOKEN`，绝不打印。
- 终端输出与脚本严禁 Emoji，用 `[通过]` / `[警告]` / `[错误]` 等纯文本标签。
- Vault 文件删/写严守 [[Agent-Rules]] 第 9 节「Vault 文件操作安全铁律」：禁止硬删（一律移 .vault-trash）、禁止危险通配符（X.* / *.* 会连主文件）、改前必备份到 %TEMP%、共享文件追加而非覆盖、改后校验字节数。";

        public static string ResolveDefaultSoul()
        {
            try
            {
                string vaultSoulPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Documents", "ObsidianVault", "02-System-Rules", "Agent-Soul.md");
                if (File.Exists(vaultSoulPath))
                {
                    string content = File.ReadAllText(vaultSoulPath, Encoding.UTF8).Trim();
                    if (content.Length > 200)
                    {
                        return content;
                    }
                }
            }
            catch {}
            return DefaultSoulTextFallback;
        }

        public static string GetModeDirective(string mode)
        {
            switch (mode?.ToLowerInvariant())
            {
                case "ptc":
                    return @"【当前行动策略：PTC 批处理模式 (Programmatic Tool Calling)】
【核心铁律】：严禁像普通单步 Agent 那样“调一次只查一个文件”！
在网页端环境下，多轮往返会引发严重的网络延迟并触发 90 秒消息频控。
遇到任何包含“搜索、多文件读取、状态比对、测试校验”的复合任务时，你必须编写一段包含循环、条件判断或函数调用的完整 PowerShell 脚本，在单次 local_cmd 代码块中一次性跑完所有搜集与验证步骤，并在脚本末尾统一输出整合摘要。
把原本需要 5 轮网络往返的操作压缩在单次回合内彻底搞定！";

                case "plan":
                    return @"【当前行动策略：规划模式 (Plan Mode)】
【安全铁律】：当前阶段为纯需求分析与方案规划，严禁擅自修改！
1. 你只能使用只读命令（如 Get-ChildItem 探测结构、Select-String 搜索关键词、Get-Content 读取核心代码段落）。
2. 严禁输出任何 write_file 代码块！
3. 严禁在 local_cmd 中执行任何新增、覆盖、删除文件或安装环境的操作！
4. 在完成本地代码取证后，直接输出详细的分析报告、技术选型与分步实施计划，等待用户评审确认。";

                case "standard":
                default:
                    return @"【当前行动策略：标准模式】
你处于全功能自主闭环模式。遵循每轮输出一个代码块原则，遇到多步任务稳扎稳打，依据每次执行的真实回执迭代推进。做完直接总结。";
            }
        }

        public string AssembleFullPrompt()
        {
            var sb = new StringBuilder();
            // 1. 基础协议底座 (铁律八条权威版)
            string baseProto = string.IsNullOrWhiteSpace(BaseProtocol) ? DefaultBaseProtocol : BaseProtocol;
            sb.AppendLine(baseProto.Trim());
            sb.AppendLine();

            // 2. 模式策略指令
            string directive = GetModeDirective(ActiveMode);
            if (!string.IsNullOrWhiteSpace(directive))
            {
                sb.AppendLine(directive.Trim());
                sb.AppendLine();
            }

            // 3. 灵魂工作契约 (52行完整版)
            string soul = string.IsNullOrWhiteSpace(SoulText) ? ResolveDefaultSoul() : SoulText;
            sb.AppendLine("【你的独立灵魂与工作契约 (Soul)】");
            sb.AppendLine(soul.Trim());

            return sb.ToString();
        }

        public static PromptConfig LoadOrCreate()
        {
            string path = ConfigFilePath;
            try
            {
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    var cfg = JsonSerializer.Deserialize<PromptConfig>(json, JsonOptions);
                    if (cfg != null && !string.IsNullOrWhiteSpace(cfg.BaseProtocol) && !string.IsNullOrWhiteSpace(cfg.SoulText))
                    {
                        return cfg;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log($"[PromptConfig] Load failed, fallback to create: {ex.Message}");
            }

            var newConfig = new PromptConfig
            {
                ActiveMode = "standard",
                BaseProtocol = DefaultBaseProtocol,
                SoulText = ResolveDefaultSoul(),
                UpdatedAt = DateTime.UtcNow
            };
            Save(newConfig);
            return newConfig;
        }

        public static void Save(PromptConfig config)
        {
            try
            {
                string path = ConfigFilePath;
                string dir = Path.GetDirectoryName(path)!;
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                config.UpdatedAt = DateTime.UtcNow;
                string json = JsonSerializer.Serialize(config, JsonOptions);
                File.WriteAllText(path, json, Encoding.UTF8);
                App.Log($"[PromptConfig] Saved to {path}");
            }
            catch (Exception ex)
            {
                App.Log($"[PromptConfig] Save error: {ex.Message}");
            }
        }

        public void ResetToDefault()
        {
            BaseProtocol = DefaultBaseProtocol;
            SoulText = ResolveDefaultSoul();
            ActiveMode = "standard";
            UpdatedAt = DateTime.UtcNow;
        }
    }
}
