param([switch]$SkipBuild)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$publishRoot = Join-Path $projectRoot 'publish'
$releaseRoot = Join-Path $projectRoot 'releases'
$buildDirectory = if ($SkipBuild) { Join-Path $publishRoot 'win-x64' } else { Join-Path $publishRoot ('build-' + [Guid]::NewGuid().ToString('N')) }
$stage = Join-Path $publishRoot ('package-' + [Guid]::NewGuid().ToString('N'))

if (!$SkipBuild) {
    & dotnet publish (Join-Path $projectRoot 'PokerAssistant.csproj') -c Release -r win-x64 --self-contained true -o $buildDirectory -p:CopyBuildOutputToProjectRoot=false -p:DebugType=None -p:DebugSymbols=false -p:PublishTrimmed=false -p:TargetPlatformDisplayName=Windows --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw 'Windows x64 publish failed.' }
}
if (!(Test-Path -LiteralPath (Join-Path $buildDirectory 'PokerAssistant.exe'))) { throw 'Published executable is missing.' }
New-Item -ItemType Directory -Path $stage,$releaseRoot -Force | Out-Null

# Only deployment assets are copied; recordings, personal models and verification files are excluded.
foreach ($file in Get-ChildItem -LiteralPath $buildDirectory -File -Recurse) {
    $relative = $file.FullName.Substring($buildDirectory.Length).TrimStart('\','/')
    if ($relative -match '(^|[\\/])(x86|agent-smoke-data|agent-integration-tests|debug_dumps|AgentData|Tests)([\\/]|$)') { continue }
    # Korean resources and neutral English resources are retained.
    if ($relative -match '^(cs|de|es|fr|it|ja|pl|pt-BR|ru|tr|zh-Hans|zh-Hant)[\\/]') { continue }
    if ($file.Name -match '^(AuditVerification|ImitationVerification)\.' -or $file.Name -match '^controls-.*\.json$') { continue }
    $regressionImage = $relative -match '^Assets[\\/]TestImages[\\/]wpl-(folded-hero|river-board|current-pot|flop-board|pot-5bb|footer-check-bet|dealer-marker|empty-seat|card-back|player-fold|player-fold-top|player-raise|player-bet|bet-14bb)\.png$'
    if (!$regressionImage -and $file.Extension -notin '.dll','.exe','.json','.config','.dat','.bin','.txt','.zip','.traineddata') { continue }
    $destination = Join-Path $stage $relative
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $destination
}

Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination (Join-Path $stage 'README.md')
@'
PokerAssistant - Windows x64

1. Extract the entire ZIP into a folder.
2. Run PokerAssistant.exe. Keep all DLL and Assets folders together.
3. .NET 9 runtime is included; no .NET SDK installation is required.
4. Tesseract native OCR requires Microsoft Visual C++ x64 Redistributable.
   Official download: https://aka.ms/vc14/vc_redist.x64.exe
5. Calibrate the WPL window, card regions, action buttons and bet input before use.
6. Personal recording/learning data is created locally under:
   %LOCALAPPDATA%/PokerAssistant/Agent
7. F8 stops recording and agent execution. Opening the app does not start clicks.

See README.md for the Korean usage guide.
'@ | Set-Content -LiteralPath (Join-Path $stage 'START-HERE.txt') -Encoding UTF8

$required = @('PokerAssistant.exe','PokerAssistant.dll','PokerAssistant.deps.json','PokerAssistant.runtimeconfig.json',
    'coreclr.dll','hostfxr.dll','PresentationFramework.dll','OpenCvSharpExtern.dll','LdaNative.dll',
    'x64\tesseract50.dll','x64\leptonica-1.82.0.dll','Assets\Models\card_rank.zip','Assets\Models\card_suit.zip',
    'Assets\Models\rank_labels.txt','Assets\Models\suit_labels.txt','Assets\Ocr\tessdata\eng.traineddata',
    'Assets\Ocr\tessdata\kor.traineddata','Assets\Ocr\LICENSE-tessdata.txt')
foreach ($relative in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $stage $relative))) { throw "Missing deployment asset: $relative" }
}

# Preserve installed dependency license/notice files and their package metadata.
$licenses = Join-Path $stage 'Licenses'
New-Item -ItemType Directory -Path $licenses -Force | Out-Null
$assets = Get-Content -LiteralPath (Join-Path $projectRoot 'obj\project.assets.json') -Raw | ConvertFrom-Json
$packageRoots = @($assets.packageFolders.PSObject.Properties.Name)
$packages = @($assets.libraries.PSObject.Properties.Name)
$runtime = Get-Content -LiteralPath (Join-Path $stage 'PokerAssistant.runtimeconfig.json') -Raw | ConvertFrom-Json
foreach ($framework in $runtime.runtimeOptions.includedFrameworks) {
    $package = if ($framework.name -eq 'Microsoft.NETCore.App') { 'microsoft.netcore.app.runtime.win-x64' } else { 'microsoft.windowsdesktop.app.runtime.win-x64' }
    $packages += "$package/$($framework.version)"
}
foreach ($package in $packages | Sort-Object -Unique) {
    $packagePath = $package.Replace('/',[IO.Path]::DirectorySeparatorChar).ToLowerInvariant()
    foreach ($root in $packageRoots) {
        $directory = Join-Path $root $packagePath
        if (!(Test-Path -LiteralPath $directory)) { continue }
        $licenseFiles = @(Get-ChildItem -LiteralPath $directory -File | Where-Object { $_.Name -match '(?i)license|notice|\.nuspec$' })
        if ($licenseFiles.Count -eq 0) { continue }
        $target = Join-Path $licenses $package.Replace('/','-')
        New-Item -ItemType Directory -Path $target -Force | Out-Null
        foreach ($file in $licenseFiles) { Copy-Item -LiteralPath $file.FullName -Destination $target }
        break
    }
}

$entries = foreach ($file in Get-ChildItem -LiteralPath $stage -File -Recurse | Sort-Object FullName) {
    [PSCustomObject]@{
        path = $file.FullName.Substring($stage.Length + 1).Replace([char]92,[char]47)
        bytes = $file.Length
        sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}
$manifest = [PSCustomObject]@{
    platform = 'win-x64'
    configuration = 'Release'
    selfContained = $true
    generatedUtc = [DateTime]::UtcNow.ToString('o')
    personalDataIncluded = $false
    files = @($entries)
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $stage 'build-manifest.json') -Encoding UTF8
$archive = Join-Path $releaseRoot 'PokerAssistant-win-x64.zip'
Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
$archiveStream = [IO.File]::Create($archive)
$zip = [IO.Compression.ZipArchive]::new($archiveStream, [IO.Compression.ZipArchiveMode]::Create, $false)
try {
    foreach ($file in Get-ChildItem -LiteralPath $stage -File -Recurse) {
        $entryName = $file.FullName.Substring($stage.Length + 1).Replace([char]92,[char]47)
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $entryName, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally { $zip.Dispose(); $archiveStream.Dispose() }
$archiveFile = Get-Item -LiteralPath $archive
if ($archiveFile.Length -ge 100MB) { throw 'Deployment ZIP exceeds the GitHub 100 MiB file limit.' }
$hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  PokerAssistant-win-x64.zip" | Set-Content -LiteralPath (Join-Path $releaseRoot 'SHA256SUMS.txt') -Encoding ASCII
Write-Output "ARCHIVE=$archive"
Write-Output "BYTES=$($archiveFile.Length)"
Write-Output "STAGE=$stage"
