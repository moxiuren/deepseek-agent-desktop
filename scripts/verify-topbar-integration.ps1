# scripts\verify-topbar-integration.ps1
# 顶栏原生集约化集成验证脚本

$ErrorActionPreference = "Stop"
Write-Host "========================================================" -ForegroundColor Cyan
Write-Host "  TopBar Native Integration Verification" -ForegroundColor Cyan
Write-Host "========================================================" -ForegroundColor Cyan

$baseDir = Split-Path -Parent $PSScriptRoot

# 1. 验证 MainWindow.xaml 顶栏控件
Write-Host "[Check 1/6] Verifying MainWindow.xaml TopBar structure..." -ForegroundColor Yellow
$xamlPath = Join-Path $baseDir "windows\MainWindow.xaml"
$xaml = Get-Content $xamlPath -Raw -Encoding utf8
$expectedXamlControls = @(
    "dotEngineStatus",
    "txtEngineStatus",
    "btnAutoExecToggle",
    "topRbStandard",
    "topRbPtc",
    "topRbPlan",
    "btnLeadPanel",
    "MenuConfigPrompt_Click",
    "MenuInjectPrompt_Click"
)
foreach ($ctrl in $expectedXamlControls) {
    if ($xaml -notmatch $ctrl) {
        throw "[FAIL] Missing control or handler in MainWindow.xaml: $ctrl"
    }
}
Write-Host "  [PASS] All 9 TopBar controls and handlers verified in MainWindow.xaml" -ForegroundColor Green

# 2. 验证 MainWindow.xaml.cs 顶栏后端逻辑
Write-Host "[Check 2/6] Verifying MainWindow.xaml.cs event handlers..." -ForegroundColor Yellow
$csPath = Join-Path $baseDir "windows\MainWindow.xaml.cs"
$cs = Get-Content $csPath -Raw -Encoding utf8
$expectedCsMethods = @(
    "SyncTopBarMode",
    "TopMode_Click",
    "BtnAutoExecToggle_Click",
    "BtnLeadPanel_Click",
    'action == "hud_update"'
)
foreach ($m in $expectedCsMethods) {
    if ($cs -notmatch [regex]::Escape($m)) {
        throw "[FAIL] Missing method or action handler in MainWindow.xaml.cs: $m"
    }
}
Write-Host "  [PASS] All event handlers and message dispatchers verified in MainWindow.xaml.cs" -ForegroundColor Green

# 3. 验证 agent_bridge.js 顶栏协议与气泡隐藏
Write-Host "[Check 3/6] Verifying agent_bridge.js protocol and HUD encapsulation..." -ForegroundColor Yellow
$bridgePath = Join-Path $baseDir "agent_bridge.js"
$bridge = Get-Content $bridgePath -Raw -Encoding utf8
if ($bridge -notmatch 'action:\s*"hud_update"') {
    throw "[FAIL] agent_bridge.js missing hud_update dispatch"
}
if ($bridge -notmatch 'toggleAutoExecute:\s*function') {
    throw "[FAIL] agent_bridge.js missing toggleAutoExecute export"
}
if ($bridge -notmatch 'display:\s*none\s*!important') {
    throw "[FAIL] agent_bridge.js floating HUD is not hidden"
}
Write-Host "  [PASS] agent_bridge.js protocol, toggleAutoExecute export and HUD hiding verified" -ForegroundColor Green

# 4. 验证 mode-soul-switcher.js 导出与胶囊隐藏
Write-Host "[Check 4/6] Verifying mode-soul-switcher.js export and capsule hiding..." -ForegroundColor Yellow
$modePath = Join-Path $baseDir "windows\plugins\mode-soul-switcher.js"
$modeCode = Get-Content $modePath -Raw -Encoding utf8
if ($modeCode -notmatch 'window\.__setAgentMode\s*=') {
    throw "[FAIL] mode-soul-switcher.js missing __setAgentMode export"
}
if ($modeCode -notmatch 'capsule\.style\.display\s*=\s*''none''') {
    throw "[FAIL] mode-soul-switcher.js floating capsule is not hidden"
}
Write-Host "  [PASS] mode-soul-switcher.js __setAgentMode export and capsule hiding verified" -ForegroundColor Green

# 5. 验证 agent-lead-panel.js 导出与悬浮球隐藏
Write-Host "[Check 5/6] Verifying agent-lead-panel.js export and pill hiding..." -ForegroundColor Yellow
$leadPath = Join-Path $baseDir "windows\plugins\agent-lead-panel.js"
$leadCode = Get-Content $leadPath -Raw -Encoding utf8
if ($leadCode -notmatch 'window\.__toggleLeadPanel\s*=') {
    throw "[FAIL] agent-lead-panel.js missing __toggleLeadPanel export"
}
if ($leadCode -notmatch 'display:none;align-items:center') {
    throw "[FAIL] agent-lead-panel.js floating pill button is not hidden"
}
Write-Host "  [PASS] agent-lead-panel.js __toggleLeadPanel export and pill hiding verified" -ForegroundColor Green

# 6. 验证 PromptWindow.xaml.cs 状态双向同步
Write-Host "[Check 6/6] Verifying PromptWindow.xaml.cs bidirectional sync..." -ForegroundColor Yellow
$promptPath = Join-Path $baseDir "windows\PromptWindow.xaml.cs"
$promptCode = Get-Content $promptPath -Raw -Encoding utf8
if ($promptCode -notmatch '_mainWindow\.SyncTopBarMode') {
    throw "[FAIL] PromptWindow.xaml.cs does not synchronize mode with MainWindow"
}
Write-Host "  [PASS] PromptWindow bidirectional synchronization verified" -ForegroundColor Green

Write-Host "========================================================" -ForegroundColor Green
Write-Host "  ALL 6 TOPBAR INTEGRATION CHECKS PASSED!" -ForegroundColor Green
Write-Host "========================================================" -ForegroundColor Green
