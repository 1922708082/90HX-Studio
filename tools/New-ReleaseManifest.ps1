# 仅在发布机签名。密钥留在当前 Windows 用户的 CNG 密钥库，成品只包含公钥。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][ValidatePattern('^\d{1,5}\.\d{1,5}\.\d{1,5}$')][string]$Version,
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$Sequence,
    [ValidateLength(0,20000)][string]$Notes='',
    [ValidateRange(1,730)][int]$ValidDays=365
)
$ErrorActionPreference='Stop'
$file=Get-Item -LiteralPath $Package
if ($file.Name -cne "HX-Toolbox-v$Version.exe" -or $file.Length -le 0 -or $file.Length -gt 1GB) { throw '包名或大小不符合更新约定' }
$info=[Diagnostics.FileVersionInfo]::GetVersionInfo($file.FullName)
if ("$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)" -ne $Version) {throw '程序文件版本与发布版本不一致'}
$body=[ordered]@{
    Product='90HX-Studio'; Architecture='win-x64'; Version=$Version; Name=$file.Name; Notes=$Notes
    Size=$file.Length; Sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash.ToLowerInvariant()
    Sequence=$Sequence; Expires=[DateTimeOffset]::UtcNow.AddDays($ValidDays).ToUnixTimeSeconds()
}
$key=[Security.Cryptography.CngKey]::Open('90HX-Studio-Release-2026',[Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider)
$rsa=[Security.Cryptography.RSACng]::new($key)
try {
    $public=[xml](Get-Content -LiteralPath "$PSScriptRoot/../build_source/assets/update-public.xml" -Raw)
    $parts=$rsa.ExportParameters($false)
    if ($public.RSAKeyValue.Modulus -cne [Convert]::ToBase64String($parts.Modulus) -or
        $public.RSAKeyValue.Exponent -cne [Convert]::ToBase64String($parts.Exponent)) {throw '本机密钥与成品公钥不对应'}
    $bytes=[Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Compress))
    $signature=$rsa.SignData($bytes,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $envelope=[ordered]@{payload=[Convert]::ToBase64String($bytes);signature=[Convert]::ToBase64String($signature)}
    $output=Join-Path $file.DirectoryName 'stable.json'
    [IO.File]::WriteAllText($output,($envelope | ConvertTo-Json -Compress),[Text.UTF8Encoding]::new($false))
    Write-Host "已签名 $output，版本 $Version，序号 $Sequence"
} finally {
    $rsa.Dispose()
    $key.Dispose()
}
