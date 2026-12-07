# 发布便携版构建：自包含 Windows App SDK、按架构产出可解压即用的目录，并打成 zip。
# 单文件模式额外产出一个自包含 exe（首次运行解压到 %TEMP%）。
# 用法:
#   pwsh -File scripts\release.ps1 -SingleFile -Runtime win-x64,win-arm64 -Version 0.2.1-beta
#   pwsh -File scripts\release.ps1 -SingleFile -Runtime win-x64 -Version 0.0.0
param(
    [string]$Version = "",
    [string[]]$Runtime = @("win-x64"),
    [string]$Configuration = "Release",
    [switch]$NoZip,
    [switch]$SingleFile,
    [string]$Repo = "CakewthinSUm/Solar_Launcher",
    [string]$Notes = "",
    [string]$NotesFile = "",
    [string]$Tag = "",
    [switch]$Prerelease
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$outRoot = Join-Path $root "publish"

# 兼容 pwsh -File ... -Runtime win-x64,win-arm64（-File 会把逗号参数当成单个字符串）
$Runtime = @($Runtime | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })

# 未显式传 -Version 时，从 Directory.Build.props 读取 <Version>
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$props = Get-Content (Join-Path $root "Directory.Build.props") -Raw
    $Version = $props.Project.PropertyGroup.Version | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "无法从 Directory.Build.props 读取默认版本号，请通过 -Version 显式指定。"
    }
}

$effectiveTag = if (-not [string]::IsNullOrWhiteSpace($Tag)) {
    $Tag.Trim()
} elseif ($Version -match '^[vV]') {
    $Version
} else {
    "v$Version"
}

$isPrerelease = $Prerelease.IsPresent -or ($Version -match '-')

# MSBuild/NuGet 只接受数字开头的版本号；dev 这类标签只用于产物命名
$publishVersion = if ($Version -match '^\d+(\.\d+){1,3}(-[0-9A-Za-z.-]+)?$') { $Version } else { "0.0.0-$Version" }
$assemblyVersion = if ($Version -match '^(\d+\.\d+\.\d+)') { "$($Matches[1]).0" } else { "0.0.0.0" }

$generatedArtifacts = [System.Collections.Generic.List[string]]::new()
$manifestAssets = [ordered]@{}

foreach ($rid in $Runtime) {
    if ($SingleFile) {
        $assetName = "SolarLauncher-$Version-$rid-singlefile"
        $out = Join-Path $outRoot "$Version-$rid-singlefile"
        Write-Host "==> 发布单文件 $rid -> $out"

        if (Test-Path $out) { Remove-Item $out -Recurse -Force }

        # 程序集名与资产名一致，WinUI 才能按 exe 文件名找到同名 .pri
        dotnet publish (Join-Path $root "src\Solar.App\Solar.App.csproj") `
            -c $Configuration `
            -r $rid `
            --self-contained true `
            -p:WindowsAppSDKSelfContained=true `
            -p:EnableMsixTooling=true `
            -p:IncludeAllContentForSelfExtract=true `
            -p:PublishSingleFile=true `
            -p:EnableCompressionInSingleFile=true `
            -p:DisableTransitiveFrameworkReferences=true `
            -p:SingleFileAssemblyName=$assetName `
            -p:Version=$publishVersion `
            -p:AssemblyVersion=$assemblyVersion `
            -p:FileVersion=$assemblyVersion `
            -p:InformationalVersion=$Version `
            -o $out `
            --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败 ($rid)" }

        # 便携版会把运行数据写在 exe 旁边，发布包里不该带上本地开发产生的数据
        foreach ($junk in 'SolarData', '.minecraft') {
            $path = Join-Path $out $junk
            if (Test-Path $path) { Remove-Item $path -Recurse -Force }
        }

        Get-ChildItem $out -Filter *.pdb -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

        $exe = Join-Path $out "$assetName.exe"
        if (-not (Test-Path $exe)) { throw "单文件 exe 未生成: $exe" }
        $final = Join-Path $outRoot "$assetName.exe"
        Copy-Item $exe $final -Force
        $generatedArtifacts.Add($final)
        $size = (Get-Item $final).Length
        $sizeMb = [math]::Round($size / 1MB, 1)
        $fileName = [System.IO.Path]::GetFileName($final)
        $sha256 = (Get-FileHash -Path $final -Algorithm SHA256).Hash.ToLowerInvariant()
        $manifestAssets["$rid-singlefile"] = [ordered]@{
            name   = $fileName
            url    = "https://github.com/$Repo/releases/download/$effectiveTag/$fileName"
            sha256 = $sha256
            size   = $size
        }
        Write-Host "    $final ($sizeMb MB)"
        continue
    }

    $out = Join-Path $outRoot "$Version-$rid"
    Write-Host "==> 发布 $rid -> $out"

    if (Test-Path $out) { Remove-Item $out -Recurse -Force }

    # 只发布 UI 项目；它会带上 Solar.Core 与 Windows App SDK 的自包含运行时
    dotnet publish (Join-Path $root "src\Solar.App\Solar.App.csproj") `
        -c $Configuration `
        -r $rid `
        --self-contained false `
        -p:Version=$publishVersion `
        -p:AssemblyVersion=$assemblyVersion `
        -p:FileVersion=$assemblyVersion `
        -p:InformationalVersion=$Version `
        -o $out `
        --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败 ($rid)" }

    # 便携版会把运行数据写在 exe 旁边，发布包里不该带上本地开发产生的数据
    foreach ($junk in 'SolarData', '.minecraft') {
        $path = Join-Path $out $junk
        if (Test-Path $path) { Remove-Item $path -Recurse -Force }
    }

    # 保留 pdb 之外的调试文件没必要，体积能小一半
    Get-ChildItem $out -Filter *.pdb -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

    if (-not $NoZip) {
        $zip = Join-Path $outRoot "SolarLauncher-$Version-$rid.zip"
        if (Test-Path $zip) { Remove-Item $zip -Force }
        Write-Host "==> 打包 $zip"
        Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip -CompressionLevel Optimal
        $generatedArtifacts.Add($zip)
        $size = (Get-Item $zip).Length
        $sizeMb = [math]::Round($size / 1MB, 1)
        $fileName = [System.IO.Path]::GetFileName($zip)
        $sha256 = (Get-FileHash -Path $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        $manifestAssets["$rid-portable"] = [ordered]@{
            name   = $fileName
            url    = "https://github.com/$Repo/releases/download/$effectiveTag/$fileName"
            sha256 = $sha256
            size   = $size
        }
        Write-Host "    $zip ($sizeMb MB)"
    }
}

if ($generatedArtifacts.Count -gt 0) {
    $sumsPath = Join-Path $outRoot "SHA256SUMS.txt"
    $lines = foreach ($artifact in $generatedArtifacts) {
        $hash = (Get-FileHash -Path $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
        $name = [System.IO.Path]::GetFileName($artifact)
        "$hash  $name"
    }
    [System.IO.File]::WriteAllLines($sumsPath, $lines, [System.Text.UTF8Encoding]::new($false))
    Write-Host "==> 校验清单 $sumsPath"

    $effectiveNotes = $Notes
    if ([string]::IsNullOrWhiteSpace($effectiveNotes) -and -not [string]::IsNullOrWhiteSpace($NotesFile)) {
        if (-not (Test-Path $NotesFile)) {
            throw "指定的更新日志文件不存在: $NotesFile"
        }
        $effectiveNotes = Get-Content $NotesFile -Raw -Encoding UTF8
    }

    $manifestPath = Join-Path $outRoot "latest.json"
    $mergedAssets = [ordered]@{}
    if (Test-Path $manifestPath) {
        try {
            $existing = Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($existing.version -eq $Version -and $null -ne $existing.assets) {
                foreach ($prop in $existing.assets.PSObject.Properties) {
                    $mergedAssets[$prop.Name] = $prop.Value
                }
            }
        }
        catch {
            Write-Warning "读取已有 latest.json 失败，将重新生成: $_"
        }
    }

    foreach ($key in $manifestAssets.Keys) {
        $mergedAssets[$key] = $manifestAssets[$key]
    }

    $manifest = [ordered]@{
        version     = $Version
        tag         = $effectiveTag
        title       = $effectiveTag
        prerelease  = $isPrerelease
        publishedAt = [DateTimeOffset]::UtcNow.ToString("O")
        notes       = if ($null -eq $effectiveNotes) { "" } else { $effectiveNotes.Trim() }
        releaseUrl  = "https://github.com/$Repo/releases/tag/$effectiveTag"
        assets      = $mergedAssets
    }

    $json = $manifest | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText($manifestPath, $json, [System.Text.UTF8Encoding]::new($false))
    Write-Host "==> 静态更新清单 $manifestPath"

    # 同步更新仓库内的双通道静态清单 updates/latest.json（供客户端直连 raw.githubusercontent.com 读取）
    $repoManifestDir = Join-Path $root "updates"
    if (-not (Test-Path $repoManifestDir)) { New-Item -ItemType Directory -Path $repoManifestDir -Force | Out-Null }
    $repoManifestPath = Join-Path $repoManifestDir "latest.json"

    $stableChannel = $null
    $prereleaseChannel = $null
    if (Test-Path $repoManifestPath) {
        try {
            $existingRepo = Get-Content $repoManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($null -ne $existingRepo.channels) {
                $stableChannel = $existingRepo.channels.stable
                $prereleaseChannel = $existingRepo.channels.prerelease
            }
        }
        catch {
            Write-Warning "读取已有 updates/latest.json 失败，将重新生成: $_"
        }
    }

    $targetExistingChannel = if ($isPrerelease) { $prereleaseChannel } else { $stableChannel }
    $channelAssets = [ordered]@{}
    if ($null -ne $targetExistingChannel -and $targetExistingChannel.version -eq $Version -and $null -ne $targetExistingChannel.assets) {
        foreach ($prop in $targetExistingChannel.assets.PSObject.Properties) {
            $channelAssets[$prop.Name] = $prop.Value
        }
    }
    foreach ($key in $manifestAssets.Keys) {
        $channelAssets[$key] = $manifestAssets[$key]
    }

    $channelEntry = [ordered]@{
        version     = $Version
        tag         = $effectiveTag
        title       = $effectiveTag
        prerelease  = $isPrerelease
        publishedAt = $manifest.publishedAt
        notes       = $manifest.notes
        releaseUrl  = $manifest.releaseUrl
        assets      = $channelAssets
    }

    if ($isPrerelease) {
        $prereleaseChannel = $channelEntry
    } else {
        $stableChannel = $channelEntry
    }

    $repoManifest = [ordered]@{
        schemaVersion = 2
        updatedAt     = [DateTimeOffset]::UtcNow.ToString("O")
        channels      = [ordered]@{
            stable     = $stableChannel
            prerelease = $prereleaseChannel
        }
    }
    $repoJson = $repoManifest | ConvertTo-Json -Depth 7
    [System.IO.File]::WriteAllText($repoManifestPath, $repoJson, [System.Text.UTF8Encoding]::new($false))
    Write-Host "==> 双通道清单 $repoManifestPath"
    Write-Host "    发版时请将 latest.json 与 SHA256SUMS.txt 随安装包一并上传到 GitHub Release，并提交 updates/latest.json 到 main。"
}

Write-Host "完成。"
