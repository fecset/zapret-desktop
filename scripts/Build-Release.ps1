[CmdletBinding()]
param(
    [string]$Version,
    [string]$OutputDirectory,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectPath = Join-Path $repositoryRoot 'src/Zapret.Desktop/Zapret.Desktop.csproj'
[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$projectVersion = [string]$project.Project.PropertyGroup.Version
if (-not $Version) { $Version = $projectVersion }
$Version = $Version.TrimStart('v')
if ($Version -notmatch '^\d+\.\d+\.\d+$' -or $Version -ne $projectVersion) {
    throw "Release version must match the Desktop project version ($projectVersion)."
}
& git --no-optional-locks -C $repositoryRoot diff --quiet --no-ext-diff --no-textconv HEAD -- zapret
if ($LASTEXITCODE -eq 1) {
    throw 'Tracked zapret files differ from HEAD. Review the local changes before building a release; no files were changed.'
}
if ($LASTEXITCODE -ne 0) { throw 'Cannot verify tracked distribution files against HEAD.' }
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repositoryRoot 'dist' }
$outputRoot = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($outputRoot) | Out-Null
$packageName = "ZapretDesktop-v$Version-win-x64"
$zipPath = Join-Path $outputRoot "$packageName.zip"
if (Test-Path -LiteralPath $zipPath) {
    throw 'A release artifact already exists. Choose an empty output directory to avoid replacing reviewed artifacts.'
}
$temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
$publishRoot = Join-Path $temporaryRoot ('ZapretDesktop-publish-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($publishRoot) | Out-Null

try {
    if (-not $SkipTests) {
        & dotnet test (Join-Path $repositoryRoot 'ZapretDesktop.slnx') --configuration Release
        if ($LASTEXITCODE -ne 0) { throw 'Release tests failed.' }
    }
    & dotnet publish $projectPath --configuration Release --runtime win-x64 --self-contained true `
        -p:PublishProfile=WinX64 -p:Version=$Version -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:PublishTrimmed=false --output $publishRoot
    if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }

    # Export only the runtime distribution files; no local flags, backups, test history or settings.
    $distributionSource = Join-Path $repositoryRoot 'zapret'
    $distributionTarget = Join-Path $publishRoot 'zapret'
    if (Test-Path -LiteralPath $distributionTarget) {
        $resolvedDistribution = [IO.Path]::GetFullPath($distributionTarget)
        if (-not $resolvedDistribution.StartsWith($publishRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Distribution publish path escaped the temporary output directory.'
        }
        Remove-Item -LiteralPath $resolvedDistribution -Recurse -Force
    }
    [IO.Directory]::CreateDirectory($distributionTarget) | Out-Null
    # Use the repository's tracked runtime files, never recursively package arbitrary
    # user files or reports (test output may have any filename).
    $trackedFiles = @(& git -C $repositoryRoot -c core.quotepath=false ls-files -- zapret)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read the distribution packaging manifest from Git.' }
    foreach ($trackedPath in $trackedFiles) {
        $relative = $trackedPath.Substring('zapret/'.Length).Replace('\', '/')
        $runtime = $relative -match '^(?:service\.bat|general[^/]*\.bat)$' -or
            ($relative -in @('bin/winws2.exe', 'bin/winws.exe') -or $relative -match '^bin/[^/]+\.(?:dll|sys|bin)$') -or
            $relative -match '^lua/[^/]+\.lua$' -or
            $relative -match '^lists/(?:list-general|list-google|list-exclude|ipset-all|ipset-exclude)(?:-user)?\.txt$' -or
            $relative -in @('utils/test zapret.ps1', 'utils/targets.txt', '.service/version.txt')
        if (-not $runtime -or $relative -eq 'bin/TgWsProxy_windows.exe') { continue }
        $file = Get-Item -LiteralPath (Join-Path $distributionSource $relative)
        if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Linked package file: $($file.FullName)" }
        $destination = Join-Path $distributionTarget $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $destination
    }
    foreach ($name in @('list-general-user.txt', 'list-exclude-user.txt')) {
        [IO.File]::WriteAllText((Join-Path $distributionTarget "lists/$name"), '', [Text.UTF8Encoding]::new($false))
    }
    [IO.File]::WriteAllText((Join-Path $distributionTarget 'lists/ipset-exclude-user.txt'), "203.0.113.113/32`n", [Text.UTF8Encoding]::new($false))

    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'LICENSE') -Destination (Join-Path $publishRoot 'LICENSE') -Force
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'THIRD_PARTY_NOTICES.md') -Destination (Join-Path $publishRoot 'THIRD_PARTY_NOTICES.md') -Force
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'docs/README-release.md') -Destination (Join-Path $publishRoot 'README.md') -Force
    $releaseNotesPath = Join-Path $repositoryRoot "docs/releases/v$Version.md"
    if (Test-Path -LiteralPath $releaseNotesPath -PathType Leaf) {
        Copy-Item -LiteralPath $releaseNotesPath -Destination (Join-Path $publishRoot 'RELEASE_NOTES.md') -Force
    }
    [IO.Directory]::CreateDirectory((Join-Path $publishRoot 'licenses')) | Out-Null
    Copy-Item -LiteralPath (Join-Path $distributionSource 'LICENSE.txt') -Destination (Join-Path $publishRoot 'licenses/Zapret-LICENSE.txt') -Force
    foreach ($license in Get-ChildItem -LiteralPath (Join-Path $repositoryRoot 'licenses') -File) {
        Copy-Item -LiteralPath $license.FullName -Destination (Join-Path $publishRoot 'licenses') -Force
    }
    foreach ($required in @('Zapret.Desktop.exe', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'README.md',
        'licenses/Zapret-LICENSE.txt', 'licenses/TG-WS-Proxy-LICENSE.txt', 'licenses/WinDivert-LICENSE.txt', 'licenses/Avalonia-LICENSE.md',
        'licenses/DotNet-LICENSE.txt', 'licenses/Runtime-NOTICES.txt', 'licenses/Inter-OFL.txt', 'licenses/JetBrainsMono-OFL.txt', 'licenses/FluentIcons-LICENSE.txt',
        'licenses/Cygwin-NEWLIB-NOTICES.txt', 'licenses/Winws-NOTICES.txt',
        'licenses/Cygwin-LICENSE.txt', 'licenses/LGPL-3.0.txt', 'licenses/GPL-3.0.txt',
        'zapret/service.bat', 'zapret/bin/cygwin1.dll', 'zapret/bin/WinDivert.dll', 'zapret/bin/WinDivert64.sys',
        'zapret/lists/list-general.txt', 'zapret/utils/test zapret.ps1')) {
        $path = Join-Path $publishRoot $required
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
            throw "Release package is missing $required."
        }
    }
    $hasWinws2 = (Test-Path -LiteralPath (Join-Path $publishRoot 'zapret/bin/winws2.exe') -PathType Leaf) -and (Get-Item -LiteralPath (Join-Path $publishRoot 'zapret/bin/winws2.exe')).Length -gt 0
    $hasWinws = (Test-Path -LiteralPath (Join-Path $publishRoot 'zapret/bin/winws.exe') -PathType Leaf) -and (Get-Item -LiteralPath (Join-Path $publishRoot 'zapret/bin/winws.exe')).Length -gt 0
    if (-not $hasWinws2 -and -not $hasWinws) { throw 'Release package is missing zapret/bin/winws2.exe or zapret/bin/winws.exe.' }
    if ($hasWinws2 -and @(Get-ChildItem -LiteralPath (Join-Path $distributionTarget 'lua') -Filter '*.lua' -File -ErrorAction SilentlyContinue).Count -eq 0) {
        throw 'Release package with winws2.exe is missing zapret/lua/*.lua scripts.'
    }
    if (@(Get-ChildItem -LiteralPath $distributionTarget -Filter 'general*.bat' -File).Count -eq 0) { throw 'No zapret strategies were packaged.' }
    foreach ($unwanted in Get-ChildItem -LiteralPath $publishRoot -File -Recurse -Force) {
        if ($unwanted.Name -like 'TgWsProxy*' -or $unwanted.Name -like 'python*' -or $unwanted.Extension -in @('.py', '.pyc', '.pyo') -or
            $unwanted.Name -eq 'telegram-proxy.json' -or $unwanted.Extension -eq '.pdb' -or $unwanted.Name -like '*.enabled' -or $unwanted.Name -like '*.backup' -or
            $unwanted.Name -like '*.test-backup.txt' -or $unwanted.Name -like '*.tmp' -or $unwanted.Name -like '*.log' -or
            $unwanted.Name -eq 'settings.json' -or $unwanted.Name -eq 'history.json') {
            throw "Runtime or debug data entered the release: $($unwanted.FullName)"
        }
    }
    if ((Get-Item -LiteralPath (Join-Path $publishRoot 'Zapret.Desktop.exe')).Length -lt 10MB) {
        throw 'The Desktop executable is unexpectedly small for a self-contained single-file build.'
    }
    $archiveStream = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        # .NET Framework writes '\' into entry names; releases use forward slashes.
        foreach ($file in Get-ChildItem -LiteralPath $publishRoot -File -Recurse) {
            $relative = $file.FullName.Substring($publishRoot.Length + 1).Replace('\', '/')
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archiveStream, $file.FullName, $relative,
                [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    }
    finally { $archiveStream.Dispose() }
    $archive = [IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $entryNames = @($archive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
        if ($entryNames.Count -lt 10 -or -not ($entryNames -contains 'Zapret.Desktop.exe') -or
            (-not ($entryNames -contains 'zapret/bin/winws2.exe') -and -not ($entryNames -contains 'zapret/bin/winws.exe'))) { throw 'Release ZIP verification failed.' }
    }
    finally { $archive.Dispose() }
    $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Output "Verified release: $zipPath"
    Write-Output "SHA-256: $hash"
}
catch {
    if (Test-Path -LiteralPath $zipPath -PathType Leaf) { Remove-Item -LiteralPath $zipPath -Force }
    throw
}
finally {
    $resolvedPublish = [IO.Path]::GetFullPath($publishRoot)
    if (-not $resolvedPublish.StartsWith($temporaryRoot + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase)) { throw 'Temporary publish cleanup path escaped the release directory.' }
    if (Test-Path -LiteralPath $resolvedPublish) { Remove-Item -LiteralPath $resolvedPublish -Recurse -Force }
}
