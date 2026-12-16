param([string]$Manifest,[switch]$Preview,[switch]$Online)
$ErrorActionPreference='Stop'
$work=Join-Path $PSScriptRoot '.artifacts'
[void][IO.Directory]::CreateDirectory($work)
$test=Join-Path $work 'ReadOnly.exe'
& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /r:System.IO.Compression.dll /warnaserror+ "/out:$test" "$PSScriptRoot\ReadOnly.cs"
if($LASTEXITCODE){throw '编译测试失败'}
$name=if($Preview){'90HX Studio 预览版.exe'}else{'90HX Studio.exe'}
$argList=@("$PSScriptRoot\..\..\$name","$work\ui.json")
if($Manifest){$argList+=$Manifest}
if($Preview){$argList+='--preview'}
if($Online){$argList+='--online'}
& $test @argList
if($LASTEXITCODE){throw '只读测试失败'}
$events=Get-Content -LiteralPath "$work\ui.json" -Raw | ConvertFrom-Json
$events[2].payload.gpus | Select-Object slot,currentDesc,bus,vram,supported,healthy | Format-Table
$events[1].payload | Select-Object valid,source,temp,fanPercent,fans,powerMinLimit,powerMaxLimit,memTotalMB | Format-List
