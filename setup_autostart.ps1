# Poker Assistant - Windows 시작 프로그램 등록/해제
param([switch]$Disable)
$ErrorActionPreference = 'Stop'

$scriptDir = $PSScriptRoot
$registryPath = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$valueName = 'PokerAssistant'
$startupFolder = [Environment]::GetFolderPath([Environment+SpecialFolder]::Startup)
if ([string]::IsNullOrWhiteSpace($startupFolder)) { throw 'Windows 시작 폴더를 찾지 못했습니다.' }
$shortcutPath = Join-Path $startupFolder 'PokerAssistant.lnk'

if ($Disable) {
    $failures = @()
    try {
        if (Test-Path -LiteralPath $registryPath) {
            $runKey = Get-Item -LiteralPath $registryPath
            if ($runKey.GetValueNames() -contains $valueName) {
                Remove-ItemProperty -LiteralPath $registryPath -Name $valueName
            }
        }
    } catch { $failures += $_.Exception.Message }
    try {
        if (Test-Path -LiteralPath $shortcutPath) { Remove-Item -LiteralPath $shortcutPath -Force }
    } catch { $failures += $_.Exception.Message }
    if ($failures.Count -gt 0) { throw ('자동 실행을 완전히 해제하지 못했습니다: ' + ($failures -join '; ')) }
    Write-Host '[OK] 레지스트리와 이전 시작 폴더 바로가기의 자동 실행 등록을 해제했습니다.' -ForegroundColor Green
    exit 0
}

$targetExe = $null
foreach ($relative in @('PokerAssistant.exe', 'bin\Debug\net9.0-windows\PokerAssistant.exe',
    'bin\Release\net9.0-windows\win-x64\PokerAssistant.exe', 'publish\win-x64\PokerAssistant.exe',
    'publish\PokerAssistant.exe')) {
    $candidate = Join-Path $scriptDir $relative
    if (Test-Path -LiteralPath $candidate -PathType Leaf) { $targetExe = [IO.Path]::GetFullPath($candidate); break }
}
if ($null -eq $targetExe) { throw 'PokerAssistant.exe를 찾지 못했습니다. 먼저 프로젝트를 빌드하세요.' }

# 앱의 WindowsStartupService와 동일하게 HKCU Run 한 곳만 등록합니다.
# 이전 버전의 바로가기를 제거하지 못하면 중복 실행을 추가하지 않습니다.
if (Test-Path -LiteralPath $shortcutPath) { Remove-Item -LiteralPath $shortcutPath -Force }
if (!(Test-Path -LiteralPath $registryPath)) { New-Item -Path $registryPath -Force | Out-Null }
New-ItemProperty -LiteralPath $registryPath -Name $valueName -Value ('"' + $targetExe + '"') -PropertyType String -Force | Out-Null
Write-Host "[OK] 자동 실행 등록 완료: $targetExe" -ForegroundColor Green
