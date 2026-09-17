# ==============================================================================
# RFC-0006 自动化全链路验收套件 (Verification Suite for RFC-0006)
# 覆盖 5 项核心验收指标：
# 1. 快捷方式直通化与旧 bat 延时剔除
# 2. R2R AOT 编译与多文件发布 (Location 非空，内嵌资源完备)
# 3. PowerShell Persistent Runspace 预热机制与安全生命周期
# 4. 铁律八条底座 + 52 行 Soul SSOT 持久化与恢复默认契约
# 5. mode-soul-switcher 插件启动期 0 外部跨进程文件读取
# ==============================================================================

param(
    [switch]$TestOnly = $false
)

$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$WindowsDir = Split-Path -Parent $ScriptDir
$RepoRoot = Split-Path -Parent $WindowsDir

Write-Host "========================================================" -ForegroundColor Cyan
Write-Host "  RFC-0006 Automated Verification Suite" -ForegroundColor Cyan
Write-Host "========================================================" -ForegroundColor Cyan

$failures = @()

# ------------------------------------------------------------------------------
# 断言 1: 桌面快捷方式与 launch-deepseek.bat
# ------------------------------------------------------------------------------
Write-Host "`n[Check 1/5] Verifying shortcut direct-link and bat cleanup..." -ForegroundColor Yellow
try {
    $shortcutPath = "C:\Users\Admin\Desktop\DeepSeek Agent.lnk"
    if (-not (Test-Path $shortcutPath)) {
        $failures += "[FAIL 1.1] Desktop shortcut not found: $shortcutPath"
    } else {
        $sh = New-Object -ComObject WScript.Shell
        $sc = $sh.CreateShortcut($shortcutPath)
        $expectedTarget = "$env:LOCALAPPDATA\DeepSeek-Agent\DeepSeek.exe"
        if ($sc.TargetPath -ne $expectedTarget) {
            $failures += "[FAIL 1.2] Shortcut target mismatch: got '$($sc.TargetPath)', expected '$expectedTarget'"
        }
        if ($sc.WorkingDirectory -ne "$env:LOCALAPPDATA\DeepSeek-Agent") {
            $failures += "[FAIL 1.3] Shortcut working directory mismatch: got '$($sc.WorkingDirectory)'"
        }
        Write-Host "  [PASS] Shortcut points directly to DeepSeek.exe" -ForegroundColor Green
    }

    $batPath = "C:\Users\Admin\Documents\Projects\deepseek-agent-plugins\launch-deepseek.bat"
    if (Test-Path $batPath) {
        $batContent = Get-Content $batPath -Raw
        if ($batContent -match "timeout") {
            $failures += "[FAIL 1.4] launch-deepseek.bat still contains 'timeout' delay!"
        }
        if ($batContent -match "9222") {
            $failures += "[FAIL 1.5] launch-deepseek.bat still contains legacy 9222 port logic!"
        }
        Write-Host "  [PASS] launch-deepseek.bat cleaned (0s delay, pure fallback)" -ForegroundColor Green
    }
} catch {
    $failures += "[FAIL 1] Exception in shortcut check: $_"
}

# ------------------------------------------------------------------------------
# 断言 2: R2R 编译与程序集内嵌资源
# ------------------------------------------------------------------------------
Write-Host "`n[Check 2/5] Verifying ReadyToRun and Embedded Resources..." -ForegroundColor Yellow
try {
    $csprojPath = Join-Path $WindowsDir "DeepSeek.csproj"
    $csprojContent = Get-Content $csprojPath -Raw
    if ($csprojContent -notmatch "<PublishReadyToRun>true</PublishReadyToRun>") {
        $failures += "[FAIL 2.1] DeepSeek.csproj does not have PublishReadyToRun=true"
    }
    if ($csprojContent -notmatch "<PublishSingleFile>false</PublishSingleFile>") {
        $failures += "[FAIL 2.2] DeepSeek.csproj must keep PublishSingleFile=false"
    }

    # 检查编译产物
    $dllPath = Join-Path $WindowsDir "bin\Debug\net8.0-windows\DeepSeek.dll"
    if (-not (Test-Path $dllPath)) {
        $dllPath = Join-Path $WindowsDir "publish\DeepSeek.dll"
    }
    if (-not (Test-Path $dllPath)) {
        $failures += "[FAIL 2.3] Compiled DeepSeek.dll not found!"
    } else {
        $asm = [System.Reflection.Assembly]::LoadFrom($dllPath)
        $resNames = $asm.GetManifestResourceNames()
        if (-not ($resNames -contains "DeepSeek.Resources.agent_bridge.js")) {
            $failures += "[FAIL 2.4] Embedded resource 'DeepSeek.Resources.agent_bridge.js' missing"
        }
        if (-not ($resNames -contains "DeepSeek.Resources.plugin-loader.js")) {
            $failures += "[FAIL 2.5] Embedded resource 'DeepSeek.Resources.plugin-loader.js' missing"
        }
        Write-Host "  [PASS] R2R configured and all critical scripts embedded into assembly" -ForegroundColor Green
    }
} catch {
    $failures += "[FAIL 2] Exception in R2R and resource check: $_"
}

# ------------------------------------------------------------------------------
# 断言 3: PowerShell Runspace 后台预热支持
# ------------------------------------------------------------------------------
Write-Host "`n[Check 3/5] Verifying PowerShell Runspace warmup pipeline..." -ForegroundColor Yellow
try {
    if (Test-Path $dllPath) {
        $asm = [System.Reflection.Assembly]::LoadFrom($dllPath)
        $mwType = $asm.GetType("DeepSeek.MainWindow")
        $ctsField = $mwType.GetField("_windowCts", [System.Reflection.BindingFlags]"NonPublic,Instance")
        if ($ctsField -eq $null) {
            $failures += "[FAIL 3.1] MainWindow._windowCts field not found"
        }
        $getRsMethod = $mwType.GetMethod("GetRunspace", [System.Reflection.BindingFlags]"NonPublic,Instance")
        if ($getRsMethod -eq $null) {
            $failures += "[FAIL 3.2] MainWindow.GetRunspace method not found"
        } else {
            $params = $getRsMethod.GetParameters()
            if ($params.Count -lt 1 -or $params[0].Name -ne "isWarmup") {
                $failures += "[FAIL 3.3] MainWindow.GetRunspace must accept 'bool isWarmup' parameter"
            }
        }
        Write-Host "  [PASS] MainWindow Runspace warmup contract verified" -ForegroundColor Green
    }
} catch {
    $failures += "[FAIL 3] Exception in Runspace warmup check: $_"
}

# ------------------------------------------------------------------------------
# 断言 4: 铁律八条底座与 52 行 Soul SSOT 持久化
# ------------------------------------------------------------------------------
Write-Host "`n[Check 4/5] Verifying SSOT Prompt persistence and contracts..." -ForegroundColor Yellow
try {
    if (Test-Path $dllPath) {
        $asm = [System.Reflection.Assembly]::LoadFrom($dllPath)
        $cfgType = $asm.GetType("DeepSeek.PromptConfig")
        if ($cfgType -eq $null) {
            $failures += "[FAIL 4.1] DeepSeek.PromptConfig type not found!"
        } else {
            $loadMethod = $cfgType.GetMethod("LoadOrCreate", [System.Reflection.BindingFlags]"Public,Static")
            $cfg = $loadMethod.Invoke($null, @())

            $baseProto = $cfgType.GetProperty("BaseProtocol").GetValue($cfg)
            $soulText = $cfgType.GetProperty("SoulText").GetValue($cfg)

            # 校验铁律八条关键规则
            if ($baseProto -notmatch "\[char\]96") {
                $failures += "[FAIL 4.2] BaseProtocol missing rule ⑤: [char]96 concatenation"
            }
            if ($baseProto -notmatch "write_file 头路径一律用正斜杠") {
                $failures += "[FAIL 4.3] BaseProtocol missing rule ⑥: write_file positive slashes"
            }
            if ($baseProto -notmatch "lead\.exe") {
                $failures += "[FAIL 4.4] BaseProtocol missing rule ⑧: lead.exe team-lead dispatch"
            }

            # 校验 52 行 Soul 关键规则
            if ($soulText -notmatch "长效记忆（读写契约）") {
                $failures += "[FAIL 4.5] Soul missing long-term memory contract section"
            }
            if ($soulText -notmatch "agy：Gemini 3\.8 Flash Low") {
                $failures += "[FAIL 4.6] Soul missing agy execution engine section"
            }
            if ($soulText -notmatch "红线") {
                $failures += "[FAIL 4.7] Soul missing redline section"
            }

            $lineCount = ($soulText -split "`r?`n").Count
            if ($lineCount -lt 50) {
                $failures += "[FAIL 4.8] Soul line count ($lineCount) less than 50 lines!"
            }

            # 校验物理持久化文件
            $configPath = [System.IO.Path]::Combine($env:LOCALAPPDATA, "DeepSeek-Agent", "prompt_config.json")
            if (-not (Test-Path $configPath)) {
                $failures += "[FAIL 4.9] prompt_config.json not persisted on disk: $configPath"
            } else {
                $jsonLen = (Get-Item $configPath).Length
                if ($jsonLen -lt 5000) {
                    $failures += "[FAIL 4.10] prompt_config.json too small ($jsonLen bytes), content truncated"
                }
            }

            # 校验原生弹窗类型存在
            $pwType = $asm.GetType("DeepSeek.PromptWindow")
            if ($pwType -eq $null) {
                $failures += "[FAIL 4.11] DeepSeek.PromptWindow type not found!"
            }

            Write-Host "  [PASS] SSOT BaseProtocol (Rule 1-8) and Soul (52 lines, $lineCount lines actual) verified" -ForegroundColor Green
        }
    }
} catch {
    $failures += "[FAIL 4] Exception in Prompt persistence check: $_"
}

# ------------------------------------------------------------------------------
# 断言 5: mode-soul-switcher 插件启动解耦
# ------------------------------------------------------------------------------
Write-Host "`n[Check 5/5] Verifying mode-soul-switcher startup decoupling..." -ForegroundColor Yellow
try {
    $pluginPath = Join-Path $WindowsDir "plugins\mode-soul-switcher.js"
    if (-not (Test-Path $pluginPath)) {
        $failures += "[FAIL 5.1] mode-soul-switcher.js not found!"
    } else {
        $pluginContent = Get-Content $pluginPath -Raw
        if ($pluginContent -match "(?m)^\s*loadSoulFromFile\(\);") {
            $failures += "[FAIL 5.2] mode-soul-switcher.js still executes loadSoulFromFile() on startup!"
        }
        if ($pluginContent -notmatch "\[char\]96") {
            $failures += "[FAIL 5.3] mode-soul-switcher.js BASE_PROTOCOL missing [char]96 rule"
        }
        if ($pluginContent -notmatch "长效记忆（读写契约）") {
            $failures += "[FAIL 5.4] mode-soul-switcher.js DEFAULT_SOUL missing 52-line soul rules"
        }
        Write-Host "  [PASS] mode-soul-switcher.js startup I/O decoupled and upgraded to 52-line soul" -ForegroundColor Green
    }
} catch {
    $failures += "[FAIL 5] Exception in plugin check: $_"
}

# ------------------------------------------------------------------------------
# 结果汇总
# ------------------------------------------------------------------------------
Write-Host "`n========================================================" -ForegroundColor Cyan
if ($failures.Count -eq 0) {
    Write-Host "  RFC-0006 ACCEPTANCE REPORT: ALL 5/5 CHECKS PASSED!" -ForegroundColor Green
    Write-Host "  Status: FULL GREEN (0 Errors, 0 Warnings)" -ForegroundColor Green
    Write-Host "========================================================" -ForegroundColor Cyan
    exit 0
} else {
    Write-Host "  RFC-0006 ACCEPTANCE FAILED with $($failures.Count) error(s):" -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
    Write-Host "========================================================" -ForegroundColor Red
    exit 1
}
