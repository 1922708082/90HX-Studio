# 本地 WPF + WebView2 集成测试，使用隔离的测试目录。
param([switch]$Full,[switch]$Online)
$ErrorActionPreference='Stop'
$work=Join-Path $PSScriptRoot '.artifacts'
[void][IO.Directory]::CreateDirectory($work)
$out=Join-Path $work DesktopSmoke.exe
$refs=@('WindowsBase','PresentationCore','PresentationFramework','System.Xaml') | ForEach-Object {
    $kind=if($_ -eq 'PresentationCore'){'GAC_64'}else{'GAC_MSIL'}
    "/r:$env:SystemRoot\Microsoft.NET\assembly\$kind\$_\v4.0_4.0.0.0__$(if($_ -eq 'System.Xaml'){'b77a5c561934e089'}else{'31bf3856ad364e35'})\$_.dll"
}
& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /warnaserror+ "/out:$out" @refs "$PSScriptRoot\DesktopSmoke.cs"
if($LASTEXITCODE){throw '编译宿主测试失败'}
$flags=@()
if($Online){$flags+='--online'}
if ($Full) { & $out "$PSScriptRoot\..\..\90HX Studio.exe" full @flags }
else { & $out "$PSScriptRoot\..\..\90HX Studio 预览版.exe" preview }
if($LASTEXITCODE){throw "宿主测试未通过，退出码 $LASTEXITCODE"}
