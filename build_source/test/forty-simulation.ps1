$ErrorActionPreference='Stop'
$work=Join-Path $PSScriptRoot '.artifacts'
[void][IO.Directory]::CreateDirectory($work)
$out=Join-Path $work 'FortySimulation.exe'
& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /warnaserror+ "/out:$out" "$PSScriptRoot\FortySimulation.cs" "$PSScriptRoot\..\src\FortyBoot.cs"
if($LASTEXITCODE){throw '内存测试编译失败'}
& $out
if($LASTEXITCODE){throw '40HX 内存测试失败'}
