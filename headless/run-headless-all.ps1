<#
  run-headless-all.ps1 — CAD 无头统一驱动入口（accoreconsole 真无头）
  =====================================================================
  用途：
    按任务列表批量执行"无头建模"：
      - CAD 侧：循环调用 D:\cad\AutoCAD 2021\accoreconsole.exe /i <dwg> /s run.scr，
        由环境变量 CADJSON_REQUEST / CADJSON_RESULT / CADJSON_SAVE 传参，
        跑完收集 result.json；
      - Revit 侧：走 revit-model-mcp 通道（scripts\mcp_revit.py），不在本脚本范围。
    每任务写日志；单项失败不中断，配合 -Resume 可失败续跑。

  环境变量（插件消费，本脚本负责设置）：
    CADJSON_REQUEST / CADJSON_RESULT / CADJSON_SAVE

  参数：
    -Mode             cad（默认）
    # ---- CAD 任务来源（可同时给，自动合并去重）----
    -CadRequest       <请求json>，字符串数组，可多次传
    -CadRequestDir    <目录>，自动收集 *.json（排除 *.result.json / *.done）
    -CadInputDwg      <种子dwg>，默认 headless\seed.dwg（CADJSON_RUN 按 XData 清场重建模）
    -CadResultDir     <目录>，默认与请求同目录，产物 <基名>.result.json
    -CadSaveDir       <目录>，默认 paths.modelOutputDir（桌面）；仅请求无 savePath 时经 CADJSON_SAVE 兜底
    # ---- 通用 ----
    -TimeoutSec       每任务超时秒数（默认 600）
    -LogFile          <日志路径>，默认 headless\run-headless-all.log
    -Resume           跳过 result 已存在且 status=ok 的任务（失败续跑）
    -NoClean          保留临时 .out/.err（默认只留 logs 汇总日志）

  用法示例：
    # 1) CAD 单请求
    .\run-headless-all.ps1 -Mode cad -CadRequest .\request.headless.json
    # 2) CAD 目录批量 + 续跑（成功过的自动跳过）
    .\run-headless-all.ps1 -Mode cad -CadRequestDir .\requests -CadResultDir .\results -Resume
    # 3) Revit 侧任务走 scripts\mcp_revit.py，不在本脚本范围
#>
param(
  [ValidateSet("cad")]
  [string]$Mode = "cad",
  [string[]]$CadRequest,
  [string]$CadRequestDir,
  [string]$CadInputDwg,
  [string]$CadResultDir,
  [string]$CadSaveDir,
  [int]$TimeoutSec = 600,
  [string]$LogFile,
  [string]$AccoreExe,
  [string]$CadDll,
  [switch]$Resume,
  [switch]$NoClean
)

$ScriptRoot = $PSScriptRoot
$SkillRoot  = Split-Path -Parent $PSScriptRoot
$ConfigFile = Join-Path $SkillRoot "config.json"
$Accore     = "D:\cad\AutoCAD 2021\accoreconsole.exe"
$CadDllPath = "D:\cad\AutoCAD 2021\CadJsonPlugin.dll"
$ModelOutputDir = ""
if (Test-Path $ConfigFile) {
  try {
    $cfg = Get-Content $ConfigFile -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($cfg.paths.accoreconsoleExe) { $Accore     = [Environment]::ExpandEnvironmentVariables([string]$cfg.paths.accoreconsoleExe) }
    if ($cfg.paths.cadJsonDll)       { $CadDllPath = [Environment]::ExpandEnvironmentVariables([string]$cfg.paths.cadJsonDll) }
    if ($cfg.paths.modelOutputDir)   { $ModelOutputDir = [Environment]::ExpandEnvironmentVariables([string]$cfg.paths.modelOutputDir) }
  } catch {
    Write-Output "config.json 解析失败，使用内置默认路径"
  }
} else {
  Write-Output "未找到 config.json，使用内置默认路径"
}
if (-not $ModelOutputDir) { $ModelOutputDir = [Environment]::GetFolderPath("Desktop") }
if ($ModelOutputDir -and -not (Test-Path $ModelOutputDir)) {
  New-Item -ItemType Directory -Path $ModelOutputDir -Force | Out-Null
}
if ($AccoreExe)     { $Accore     = [Environment]::ExpandEnvironmentVariables($AccoreExe) }
if ($CadDll)        { $CadDllPath = [Environment]::ExpandEnvironmentVariables($CadDll) }
$LogsDir  = Join-Path $ScriptRoot "logs"
if (-not (Test-Path $LogsDir)) { New-Item -ItemType Directory -Path $LogsDir -Force | Out-Null }
if (-not $LogFile) { $LogFile = Join-Path $ScriptRoot "run-headless-all.log" }

function Write-Log {
  param([string]$Msg, [string]$Level = "INFO")
  $line = "[{0}] [{1}] {2}" -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss"), $Level, $Msg
  Write-Output $line
  Add-Content -Path $LogFile -Value $line -Encoding UTF8
}

function Get-TaskRequests {
  param([string[]]$Explicit, [string]$Dir)
  $list = @()
  if ($Explicit) {
    foreach ($r in $Explicit) {
      if (Test-Path $r) { $list += (Resolve-Path $r).Path }
      else { Write-Log ("请求不存在: " + $r) "WARN" }
    }
  }
  if ($Dir) {
    if (Test-Path $Dir) {
      $files = Get-ChildItem -Path $Dir -Filter *.json -File | Where-Object {
        $_.Name -notmatch '\.result\.json$' -and $_.Name -notmatch '\.done$' -and $_.Name -notmatch '\.(out|err)$'
      }
      foreach ($f in $files) { $list += $f.FullName }
    } else { Write-Log ("请求目录不存在: " + $Dir) "WARN" }
  }
  $seen = @{}; $out = @()
  foreach ($p in $list) { if (-not $seen.ContainsKey($p)) { $seen[$p] = $true; $out += $p } }
  return $out
}

function Test-ResultOk {
  param([string]$Result)
  if (-not $Result -or -not (Test-Path $Result)) { return $false }
  try {
    $j = Get-Content $Result -Raw -Encoding UTF8 | ConvertFrom-Json
    return ($j.status -eq "ok")
  } catch { return $false }
}

function Invoke-CadTask {
  param([string]$Request, [string]$Result, [string]$Save, [string]$InputDwg)
  if (-not (Test-Path $Accore)) { Write-Log ("accoreconsole 不存在: " + $Accore) "WARN"; return $false }
  if (-not (Test-Path $CadDllPath)) { Write-Log ("CAD 插件 DLL 不存在: " + $CadDllPath) "WARN"; return $false }
  $base = [IO.Path]::GetFileNameWithoutExtension($Request)
  $out  = Join-Path $LogsDir ("cad-" + $base + ".out")
  $err  = Join-Path $LogsDir ("cad-" + $base + ".err")
  $tmpScr = Join-Path $env:TEMP ("cadjson_" + [guid]::NewGuid().ToString("N") + ".scr")
  $oldReq = $env:CADJSON_REQUEST; $oldRes = $env:CADJSON_RESULT; $oldSave = $env:CADJSON_SAVE
  try {
    $resParent = Split-Path -Parent $Result
    if ($resParent -and -not (Test-Path $resParent)) { New-Item -ItemType Directory -Path $resParent -Force | Out-Null }
    $scrLines = @("NETLOAD", ('"' + $CadDllPath + '"'), "CADJSON_RUN")
    [IO.File]::WriteAllText($tmpScr, (($scrLines -join "`r`n") + "`r`n"), (New-Object System.Text.UTF8Encoding($false)))
    $env:CADJSON_REQUEST = $Request
    $env:CADJSON_RESULT  = $Result
    if ($Save) { $env:CADJSON_SAVE = $Save }
    Write-Log ("CAD 开始: {0} -> {1} (dwg={2})" -f $Request, $Result, $InputDwg)
    $p = Start-Process -FilePath $Accore `
         -ArgumentList ('/i "' + $InputDwg + '" /s "' + $tmpScr + '"') `
         -RedirectStandardOutput $out -RedirectStandardError $err -PassThru -NoNewWindow
    if (-not $p.WaitForExit($TimeoutSec * 1000)) {
      $p.Kill()
      Write-Log ("CAD 超时已终止: " + $Request) "WARN"
      return $false
    }
    if (-not (Test-Path $Result)) { Write-Log ("CAD 未生成 result: " + $Result) "WARN"; return $false }
    $j = Get-Content $Result -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($j.status -ne "ok") { Write-Log ("CAD status=" + $j.status + " : " + $Request) "WARN"; return $false }
    Write-Log ("CAD 成功: {0} entityCount={1}" -f $Result, $j.entityCount)
    return $true
  } catch {
    Write-Log ("CAD 异常: " + $_.Exception.Message) "WARN"
    return $false
  } finally {
    if ($oldReq) { $env:CADJSON_REQUEST = $oldReq } else { Remove-Item Env:CADJSON_REQUEST -ErrorAction SilentlyContinue }
    if ($oldRes) { $env:CADJSON_RESULT = $oldRes } else { Remove-Item Env:CADJSON_RESULT -ErrorAction SilentlyContinue }
    if ($oldSave) { $env:CADJSON_SAVE = $oldSave } else { Remove-Item Env:CADJSON_SAVE -ErrorAction SilentlyContinue }
    Remove-Item $tmpScr -Force -ErrorAction SilentlyContinue
    if (-not $NoClean) {
      Remove-Item $out, $err -Force -ErrorAction SilentlyContinue
    }
  }
}

# ---------- 主流程 ----------
Write-Log ("========== CAD 无头驱动启动 resume=" + $Resume + " ==========")

$okCount = 0; $skipCount = 0; $failCount = 0
$failList = @()

# --- CAD 任务 ---
$cadReqs = @(Get-TaskRequests -Explicit $CadRequest -Dir $CadRequestDir)
  if (-not $CadInputDwg) { $CadInputDwg = Join-Path $ScriptRoot "seed.dwg" }
  Write-Log ("CAD 任务数: " + $cadReqs.Count)
  foreach ($req in $cadReqs) {
    $base   = [IO.Path]::GetFileNameWithoutExtension($req)
    $resDir = if ($CadResultDir) { $CadResultDir } else { [IO.Path]::GetDirectoryName($req) }
    $result = Join-Path $resDir ($base + ".result.json")
    $save   = $null
    $saveDir = if ($CadSaveDir) { $CadSaveDir } else { $ModelOutputDir }
    if ($saveDir) { $save = Join-Path $saveDir ($base + ".dwg") }
    if ($Resume -and (Test-ResultOk $result)) { $skipCount++; Write-Log ("CAD 跳过(已成功): " + $result); continue }
    if (Invoke-CadTask -Request $req -Result $result -Save $save -InputDwg $CadInputDwg) { $okCount++ }
    else { $failCount++; $failList += $req }
  }

Write-Log ("========== CAD 完成: 成功=" + $okCount + " 跳过=" + $skipCount + " 失败=" + $failCount + " ==========")
if ($failCount -gt 0) {
  Write-Log ("失败任务列表（可修正后加 -Resume 续跑）:")
  foreach ($f in $failList) { Write-Log ("  - " + $f) "WARN" }
  exit 1
}
exit 0
