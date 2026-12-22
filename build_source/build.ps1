param([switch]$Preview, [switch]$SkipContractAudit, [string]$AssetsPath, [switch]$CopyToDesktop, [string]$Windows40Path)
$ErrorActionPreference = 'Stop'
$OutputEncoding = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$gacPath = "$env:SystemRoot\Microsoft.NET\assembly\GAC_MSIL"
$gac64Path = "$env:SystemRoot\Microsoft.NET\assembly\GAC_64"
$csc = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

# 路径全部相对脚本自身推导，不写死盘符——否则别人克隆到别的盘就编译不了
$srcRoot  = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$repoRoot = Split-Path -Parent $srcRoot
if (!$Preview) {
    if (!$AssetsPath) { $AssetsPath=Join-Path $repoRoot 'assets.zip' }
    $AssetsPath=(Resolve-Path -LiteralPath $AssetsPath).Path
    $expected=(Get-Content -LiteralPath "$srcRoot/assets.sha256" -Raw).Trim()
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $AssetsPath).Hash -ne $expected) { throw '旧包摘要不符，已中止' }
}
node.exe --check "$srcRoot/web/js/app.js"
if ($LASTEXITCODE -ne 0) { throw "前端语法检查失败" }

Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "HX家族多功能工具箱 v7.2 绿色免安装版构建流程" -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan

# 先把 web/ 下的模块化源文件（css/ + pages/ + js/）合并成单文件 index.html，
# 再交给编译器内嵌。改了任何 css/pages/js 都必须经过这一步。
$mergeScript = "$srcRoot\scripts\merge-web.ps1"
if (Test-Path $mergeScript) {
    & $mergeScript
    if (-not $?) { Write-Host "[ERROR] 前端合并失败" -ForegroundColor Red; exit 1 }
} else {
    Write-Host "[ERROR] 未找到 scripts/merge-web.ps1，无法合并前端，构建中止（继续会内嵌上一次的 index.html）" -ForegroundColor Red
    exit 1
}

# 契约门禁：比对「前端发的/等的」与「后端实现的/发的」
# 历史上多次出现「页面等某个事件、宿主从来不推」导致整页空白，
# 这条检查让它在构建时就暴露，而不是等用户点进去发现。
$auditScript = "$srcRoot\scripts\audit_contract.py"
# 解释器路径不能写死到某台机器的用户目录：换机/换人后 Test-Path 直接 false，
# 整段检查会静默跳过，门禁等于不存在。按 环境变量 → 本机默认 → PATH 依次查找。
$pyExe = $null
foreach ($c in @($env:PYTHON, (Join-Path $env:USERPROFILE ".workbuddy\binaries\python\versions\3.13.12\python.exe"))) {
    if ($c -and (Test-Path $c)) { $pyExe = $c; break }
}
if (-not $pyExe) {
    $pc = Get-Command python -ErrorAction SilentlyContinue
    if ($pc) { $pyExe = $pc.Source }
}
if (-not $pyExe) {
    if ($SkipContractAudit) {
        Write-Host "==================================================" -ForegroundColor Yellow
        Write-Host "[SKIP] 已指定 -SkipContractAudit，契约检查跳过（本次构建不校验前后端契约）" -ForegroundColor Yellow
        Write-Host "==================================================" -ForegroundColor Yellow
    } else {
        # 不能静默降级：没有解释器就等于门禁不存在，
        # 而「页面等一个永远不发的事件」正是历史上最难排查的一类。
        Write-Host "==================================================" -ForegroundColor Red
        Write-Host "[ERROR] 未找到 Python，契约检查无法执行，构建中止" -ForegroundColor Red
        Write-Host "        安装 Python 或设置 PYTHON 环境变量；" -ForegroundColor Red
        Write-Host "        确实需要跳过请显式加 -SkipContractAudit 参数。" -ForegroundColor Red
        Write-Host "==================================================" -ForegroundColor Red
        exit 1
    }
}
if ($pyExe -and -not (Test-Path $auditScript)) {
    throw "未找到 scripts/audit_contract.py"
}
if ($pyExe -and (Test-Path $auditScript)) {
    $auditOut = & $pyExe -X utf8 $auditScript 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($auditOut -join [Environment]::NewLine) }
    # 审计输出按小节切片。
    # 不能直接用 Select-String "    - "：那是全文匹配，会把 [3] 的行也列进来
    # 每节分别标记缺失命令、缺失事件和未消费事件。
    $lines2 = @($auditOut | ForEach-Object { "$_" })
    function Get-SectionItems([string]$startTag, [string]$endTag) {
        $i1 = -1; $i2 = $lines2.Count
        for ($i = 0; $i -lt $lines2.Count; $i++) {
            if ($i1 -lt 0 -and $lines2[$i] -match $startTag) { $i1 = $i; continue }
            if ($i1 -ge 0 -and $lines2[$i] -match $endTag) { $i2 = $i; break }
        }
        if ($i1 -lt 0) { return @() }
        return @($lines2[($i1 + 1)..([Math]::Max($i1 + 1, $i2 - 1))] | Where-Object { $_ -match '    - ' })
    }

    # 真实缺失的命令阻止发布
    $missing = ($lines2 | Where-Object { $_ -match '^\[1\] 前端会发' } | Select-Object -First 1)
    if ($missing -and $missing -notmatch ": 0$") {
        Write-Host "[契约告警] 有动作前端会发但后端未实现（点了会报 NOT_SUPPORTED）：" -ForegroundColor Yellow
        Get-SectionItems '^\[1\]' '^\[2\]' | ForEach-Object { Write-Host $_ -ForegroundColor Yellow }
    }

    if (!$missing -or $missing -notmatch ": 0$") { throw "命令契约未通过" }
    $waiting = ($lines2 | Where-Object { $_ -match '^\[2\] 前端在等' } | Select-Object -First 1)
    if ($waiting -and $waiting -notmatch ": 0$") {
        Write-Host "--------------------------------------------------" -ForegroundColor Red
        Write-Host "[契约错误] 有页面在等待宿主从不发出的事件，构建中止：" -ForegroundColor Red
        Get-SectionItems '^\[2\]' '^\[3\]' | ForEach-Object { Write-Host $_ -ForegroundColor Red }
        Write-Host "--------------------------------------------------" -ForegroundColor Red
        exit 1
    }
}

$targetExe = if ($Preview) { "$repoRoot\90HX Studio 预览版.exe" } else { "$repoRoot\90HX Studio.exe" }
Write-Host "正在编译免安装可执行程序: $targetExe ..." -ForegroundColor Yellow

$argsList = @(
    "/target:winexe",
    "/platform:x64",
    "/optimize+",
    "/warn:4",
    "/warnaserror+",
    "/win32icon:$repoRoot\app.ico",
    "/resource:$srcRoot\src\MainWindow.xaml,MainWindow.xaml",
    "/resource:$srcRoot\src\SplashWindow.xaml,SplashWindow.xaml",
    "/resource:$srcRoot\assets\wechat_pay.png,wechat_pay.png",
    "/resource:$srcRoot\assets\alipay.png,alipay.png",
    "/resource:$srcRoot\assets\update-public.xml,update-public.xml",
    "/resource:$srcRoot\assets\firmware.json,firmware.json",
    "/resource:$srcRoot\assets\authorFace.png,authorFace.png",
    "/resource:$srcRoot\assets\groupFace4.jpg,groupFace4.jpg",
    "/resource:$srcRoot\assets\groupFace5.jpg,groupFace5.jpg",
    "/resource:$srcRoot\web\index.html,index.html",
    "/resource:$srcRoot\lib\webview2\Microsoft.Web.WebView2.Core.dll,Microsoft.Web.WebView2.Core.dll",
    "/resource:$srcRoot\lib\webview2\Microsoft.Web.WebView2.Wpf.dll,Microsoft.Web.WebView2.Wpf.dll",
    "/resource:$srcRoot\lib\webview2\x64\WebView2Loader.dll,wv2loader64.dll",
    "/resource:$srcRoot\lib\webview2\x86\WebView2Loader.dll,wv2loader32.dll",
    ("/out:" + $targetExe),
    "/r:System.dll",
    "/r:System.Web.Extensions.dll",
    "/r:System.Core.dll",
    "/r:System.Windows.Forms.dll",
    "/r:System.Drawing.dll",
    "/r:System.IO.Compression.dll",
    "/r:System.Management.dll",
    ("/r:" + $gacPath + "\WindowsBase\v4.0_4.0.0.0__31bf3856ad364e35\WindowsBase.dll"),
    ("/r:" + $gac64Path + "\PresentationCore\v4.0_4.0.0.0__31bf3856ad364e35\PresentationCore.dll"),
    ("/r:" + $gacPath + "\PresentationFramework\v4.0_4.0.0.0__31bf3856ad364e35\PresentationFramework.dll"),
    ("/r:" + $gacPath + "\System.Xaml\v4.0_4.0.0.0__b77a5c561934e089\System.Xaml.dll"),
    ("/r:" + $gacPath + "\UIAutomationClient\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationClient.dll"),
    ("/r:" + $gacPath + "\UIAutomationTypes\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationTypes.dll"),
    "/r:$srcRoot\lib\webview2\Microsoft.Web.WebView2.Core.dll",
    "/r:$srcRoot\lib\webview2\Microsoft.Web.WebView2.Wpf.dll",
    "$srcRoot\src\SystemDetector.cs",
    "$srcRoot\src\Devices.cs",
    "$srcRoot\src\Telemetry.cs",
    "$srcRoot\src\BoardTemperatures.cs",
    "$srcRoot\src\ReleaseFeed.cs",
    "$srcRoot\src\StudioInfo.cs"
    "$srcRoot\src\FortyTools.cs",
    "$srcRoot\src\FortyBoot.cs",
    "$srcRoot\src\FortyWindows.cs",
    "$srcRoot\src\GpuHardwareManager.cs",
    "$srcRoot\src\PcieUnlockManager.cs",
    "$srcRoot\src\GpuSpoofManager.cs",
    "$srcRoot\src\EcoPowerManager.cs",
    "$srcRoot\src\EcosystemPatchManager.cs",
    "$srcRoot\src\NativeCore.cs",
    "$srcRoot\src\VirusOverlay.cs",
    "$srcRoot\src\AppSettings.cs",
    "$srcRoot\src\SpoofCatalog.cs",
    "$srcRoot\src\Diagnostics.cs",
    "$srcRoot\src\GameScanner.cs",
    "$srcRoot\src\DlssPack.cs",
    "$srcRoot\src\UpdateChecker.cs",
    "$srcRoot\src\UpdateInstaller.cs",
    "$srcRoot\src\NvmlFan.cs",
    "$srcRoot\src\PowerPresets.cs",
    "$srcRoot\src\HardwareBridge.cs",
    "$srcRoot\src\WebShell.cs",
    "$srcRoot\src\App.cs",
    "$srcRoot\src\AssemblyInfo.cs"
)
if ($Preview) {
    # 不带任何外部工具资源，不请求管理员权限。
    $argsList += "/define:STUDIO_PREVIEW"
    $argsList += "/win32manifest:$srcRoot\preview.manifest"
} else {
    $argsList += "/win32manifest:$srcRoot\app.manifest"
}
$staged=@()
try {
    if (!$Preview) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive=[IO.Compression.ZipFile]::OpenRead($AssetsPath)
        try {
            $items=Get-Content -Raw -LiteralPath "$srcRoot/assets/firmware.json" | ConvertFrom-Json
            $expectedNames=@('mode1/NVPermissiveCompat.efi','mode2/Shell.efi','mode2/NVPermissiveEFI.efi')
            $current40=@($items | Where-Object { $_.card -ceq '40HX' -and $_.file -ceq 'cmp40hx/40HXUNLK.EFI' -and $_.usage -ceq 'boot-once' -and $_.version -ceq '3.1.0' })
            if ($items.Count -ne 4 -or $current40.Count -ne 1) { throw '固件清单不完整' }
            $efi40=Join-Path $srcRoot 'assets/cmp40hx/40HXUNLK.EFI'
            $license40=Join-Path $srcRoot 'assets/cmp40hx/LICENSE.txt'
            if ((Get-FileHash -LiteralPath $efi40).Hash -ne $current40[0].sha256 -or
                $current40[0].sha256 -cne 'D38EFFEE0A36E674778C3251F19492B3DFCB5D08E06911FE421BB06A6620E8F0' -or
                (Get-Content -Raw -LiteralPath $license40) -notmatch 'PZH1gdmu') {throw '40HX 固件摘要或许可不符'}
            $argsList+="/resource:$efi40,cmp40hx/40HXUNLK.EFI"
            $argsList+="/resource:$srcRoot/assets/cmp40hx/LICENSE.txt,cmp40hx/LICENSE.txt"
            $tools40=@{
                '40HXInstaller.exe'='7C1D00E0A4A3AC7A549AEAC75EA3316FD245DE26C4E514A93B2BEE032453960C'
                '40HXCheck.exe'='E8D287FA82891DF89AD0A07F5C0137A4B7B23FDD9B8DDF2733E416C794CDBAD9'
            }
            # 允许直接使用官方 ZIP 构建，不执行安装器或归档内脚本。
            $package40=$null
            try {
                if($Windows40Path) {
                    $path40=(Resolve-Path -LiteralPath $Windows40Path).Path
                    if((Get-FileHash -LiteralPath $path40).Hash -cne '676DF045C2E417544DA6CDF65C34E2E8C0E17F620010CCF7C9A862AFA52137F5') {
                        throw '40HX v3.1.0 上游归档校验失败'
                    }
                    $package40=[IO.Compression.ZipFile]::OpenRead($path40)
                }
                foreach ($name in $tools40.Keys) {
                    $tool=Join-Path $srcRoot "assets/cmp40hx/$name"
                    if($package40) {
                        $entry40=$package40.GetEntry($name)
                        if(!$entry40 -or $entry40.Length -gt 8MB) {throw "组件缺失或超限 $name"}
                        $tool=Join-Path $srcRoot ([Guid]::NewGuid().ToString('N')+'.tmp')
                        $staged+=$tool
                        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry40,$tool)
                    }
                    if((Get-FileHash -LiteralPath $tool).Hash -cne $tools40[$name]) {throw "40HX 组件摘要错误 $name"}
                    $argsList+="/resource:$tool,cmp40hx/$name"
                }
            } finally { if ($package40) { $package40.Dispose() } }
            foreach ($item in $items) {
                if ($item.card -ceq '40HX') {continue}
                $entries=@($archive.Entries | Where-Object { $_.FullName -ceq $item.file })
                if ($entries.Count -ne 1 -or $entries[0].Length -gt 4MB) {throw "资源缺失、重名或超限 $($item.file)"}
                $stream=$entries[0].Open()
                try { $hash=(Get-FileHash -InputStream $stream -Algorithm SHA256).Hash } finally { $stream.Dispose() }
                if ($hash -ne $item.sha256) {throw "资源摘要不符 $($item.file)"}
                if ($item.card -ne '90HX' -or $item.file -cnotin $expectedNames) {throw '存在未登记的资源'}
                $tmp=Join-Path $srcRoot ([Guid]::NewGuid().ToString('N')+'.tmp')
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[0],$tmp)
                $staged+=$tmp
                if ((Get-FileHash -LiteralPath $tmp).Hash -ne $item.sha256) {throw '临时资源校验失败'}
                $argsList+="/resource:$tmp,$($item.file)"
            }
            if($staged.Count -ne $(if($Windows40Path){5}else{3})) { throw '90HX 固件清单不完整' }
            Write-Host '[OK] 90HX 三个历史资源已校验。已核对 40HX v3.1.0 固件、两项 Windows 组件和许可。'
        } finally { $archive.Dispose() }
    }
    & $csc $argsList
} finally {
    foreach($tmp in $staged) { if(Test-Path -LiteralPath $tmp) {Remove-Item -LiteralPath $tmp} }
}
if ($LASTEXITCODE -ne 0) {
    Write-Host "[ERROR] 主程序编译失败！" -ForegroundColor Red
    exit 1
}

Write-Host "==================================================" -ForegroundColor Green
Write-Host "[OK] 构建成功！正在同步二进制文件..." -ForegroundColor Green
if ($CopyToDesktop) {
    Copy-Item -LiteralPath $targetExe -Destination ([Environment]::GetFolderPath('DesktopDirectory')) -Force
}
Get-Item -LiteralPath $targetExe | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize

