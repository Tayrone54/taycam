<#
.SYNOPSIS
    Gera o TayCam-v0.1.1.exe portátil único (Windows x64, self-contained).

.DESCRIPTION
    Etapas: verifica .NET 8 SDK + CMake + MSVC (vswhere); baixa o FFmpeg 7.1
    LGPL shared win64 pinado do BtbN (com cache e validação SHA-256 contra o
    checksums.sha256 da própria release); compila a DLL DirectShow
    TayCamVirtualCamera.dll via CMake (Release x64, runtime estático /MT);
    roda os testes do TayCam.Tests; monta o staging de nativos com manifesto
    de hashes; publica o TayCam.Windows single-file self-contained win-x64
    com os nativos embutidos; gera o .sha256 e imprime o resumo.

    Roda no PC do usuário (Windows + .NET 8 SDK + CMake + Visual Studio /
    Build Tools com C++) e no runner windows-latest do GitHub Actions
    (.github/workflows/build-windows-exe.yml).

    FFmpeg pinado (não trocar sem atualizar THIRD-PARTY-NOTICES.md):
      Versão : n7.1.5-12-g1fdbca85aa (branch release/7.1 do FFmpeg)
      Build  : BtbN/FFmpeg-Builds, variante win64-lgpl-shared-7.1 (LGPL,
               sem bibliotecas GPL-only como libx264/libx265)
      Release: autobuild-2026-07-31-14-10 (build de fim de mês; o BtbN
               mantém essas por ~2 anos, ao contrário das diárias)
      URL    : https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-07-31-14-10/ffmpeg-n7.1.5-12-g1fdbca85aa-win64-lgpl-shared-7.1.zip
      Hash   : validado contra o checksums.sha256 publicado na mesma
               release; divergência aborta o build.
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$OutputDir = "",
    [string]$CacheDir = "",
    [string]$FfmpegZipPath = "",
    [switch]$SkipTests,
    [switch]$Clean
)

$ErrorActionPreference = "Stop"
# PowerShell 5.1 no Windows antigo pode negociar TLS velho com o GitHub.
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$Version = "0.1.1"
$WindowsAppDir = $PSScriptRoot
$RepoRoot = Split-Path -Parent $WindowsAppDir
$BuildDir = Join-Path $WindowsAppDir "build"
if ($OutputDir -eq "") { $OutputDir = Join-Path $RepoRoot "dist" }
if ($CacheDir -eq "") { $CacheDir = Join-Path $BuildDir "cache" }
$StagingDir = Join-Path $BuildDir "native-staging"
$VirtualCameraBuildDir = Join-Path $BuildDir "virtual-camera"
$PublishDir = Join-Path $BuildDir "publish"

# --- FFmpeg pinado (ver cabeçalho) ---
$FfmpegVersion = "n7.1.5-12-g1fdbca85aa"
$FfmpegReleaseTag = "autobuild-2026-07-31-14-10"
$FfmpegAsset = "ffmpeg-$FfmpegVersion-win64-lgpl-shared-7.1.zip"
$FfmpegUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/$FfmpegReleaseTag/$FfmpegAsset"
$FfmpegChecksumsUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/$FfmpegReleaseTag/checksums.sha256"
# DLLs que o TayCam usa (decoder + conversão). avfilter/avdevice entram
# porque o avformat as referencia nesta build shared.
$FfmpegDlls = @(
    "avcodec-61.dll", "avformat-61.dll", "avutil-59.dll",
    "swscale-8.dll", "swresample-5.dll", "avfilter-10.dll",
    "avdevice-61.dll"
)

function Write-Step([string]$Message) {
    Write-Host ""
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Invoke-Checked([string]$What, [string]$Exe, [string[]]$Arguments) {
    Write-Host "    $Exe $($Arguments -join ' ')"
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$What falhou (código $LASTEXITCODE): $Exe $($Arguments -join ' ')"
    }
}

function Get-Sha256([string]$Path) {
    return (Get-FileHash -Path $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

# ---------------------------------------------------------------- pré-checagens
Write-Step "Verificando ferramentas (.NET 8 SDK, CMake, MSVC)"

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnet) {
    throw "dotnet não encontrado no PATH. Instale o .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0"
}
$sdks = & dotnet --list-sdks
if ($LASTEXITCODE -ne 0 -or -not ($sdks | Where-Object { $_ -match '^8\.' })) {
    throw ".NET 8 SDK não encontrado (instalados: $($sdks -join '; ')). Instale o .NET 8 SDK."
}
Write-Host "    .NET SDK: $(($sdks | Where-Object { $_ -match '^8\.' } | Select-Object -Last 1))"

$cmake = Get-Command cmake -ErrorAction SilentlyContinue
if ($null -eq $cmake) {
    throw "cmake não encontrado no PATH. Instale o CMake ou o componente 'Ferramentas do CMake para Windows' do Visual Studio."
}
Write-Host "    CMake: $(& cmake --version | Select-Object -First 1)"

$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "vswhere não encontrado. Instale o Visual Studio 2022 ou Build Tools com a carga 'Desenvolvimento para desktop com C++'."
}
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($vsPath)) {
    throw "Nenhuma instalação do Visual Studio com ferramentas C++ x64 encontrada (vswhere). Instale a carga 'Desenvolvimento para desktop com C++'."
}
$vsVersion = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationVersion
$vsMajor = [int]($vsVersion -split '\.')[0]
$cmakeGenerator = switch ($vsMajor) {
    16 { "Visual Studio 16 2019" }
    17 { "Visual Studio 17 2022" }
    18 { "Visual Studio 18 2026" }
    default { "" }
}
Write-Host "    Visual Studio: $vsPath (versão $vsVersion)"

if ($Clean -and (Test-Path $BuildDir)) {
    Write-Step "Limpando $BuildDir"
    Remove-Item $BuildDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $BuildDir, $CacheDir, $OutputDir | Out-Null

# ---------------------------------------------------------------- FFmpeg
Write-Step "FFmpeg $FfmpegVersion (LGPL shared win64, BtbN)"
Write-Host "    URL: $FfmpegUrl"

$ffmpegZip = Join-Path $CacheDir $FfmpegAsset
$checksumsFile = Join-Path $CacheDir "checksums-$FfmpegReleaseTag.sha256"

if ($FfmpegZipPath -ne "") {
    if (-not (Test-Path $FfmpegZipPath)) {
        throw "FfmpegZipPath não existe: $FfmpegZipPath"
    }
    Copy-Item $FfmpegZipPath $ffmpegZip -Force
    Write-Host "    Usando zip local informado: $FfmpegZipPath"
}

# checksums.sha256 da release (cache reutilizável; baixa se faltar).
if (-not (Test-Path $checksumsFile)) {
    Write-Host "    Baixando checksums.sha256 da release..."
    Invoke-WebRequest -Uri $FfmpegChecksumsUrl -OutFile $checksumsFile -UseBasicParsing
}
$expectedHash = $null
foreach ($line in Get-Content $checksumsFile) {
    if ($line -match '^([0-9a-fA-F]{64})\s+\*?(.+)$' -and $Matches[2].Trim() -eq $FfmpegAsset) {
        $expectedHash = $Matches[1].ToLowerInvariant()
        break
    }
}
if ($null -eq $expectedHash) {
    throw "checksums.sha256 da release $FfmpegReleaseTag não lista $FfmpegAsset. O pin pode ter expirado; atualize a versão pinada neste script e no THIRD-PARTY-NOTICES.md."
}
Write-Host "    SHA-256 esperado (checksums da release): $expectedHash"

$needDownload = $true
if (Test-Path $ffmpegZip) {
    if ((Get-Sha256 $ffmpegZip) -eq $expectedHash) {
        Write-Host "    Cache válido: $ffmpegZip"
        $needDownload = $false
    } else {
        Write-Host "    Cache com hash divergente; baixando de novo."
        Remove-Item $ffmpegZip -Force
    }
}
if ($needDownload) {
    Write-Host "    Baixando $FfmpegAsset..."
    Invoke-WebRequest -Uri $FfmpegUrl -OutFile $ffmpegZip -UseBasicParsing
    $actualHash = Get-Sha256 $ffmpegZip
    if ($actualHash -ne $expectedHash) {
        Remove-Item $ffmpegZip -Force
        throw "SHA-256 do FFmpeg divergiu (esperado $expectedHash, obtido $actualHash). Download descartado; nada foi embutido."
    }
    Write-Host "    SHA-256 conferido: $actualHash"
}

$ffmpegExtractDir = Join-Path $BuildDir "ffmpeg-extract"
if (Test-Path $ffmpegExtractDir) { Remove-Item $ffmpegExtractDir -Recurse -Force }
Expand-Archive -Path $ffmpegZip -DestinationPath $ffmpegExtractDir -Force
$avcodec = Get-ChildItem $ffmpegExtractDir -Recurse -Filter "avcodec-61.dll" | Select-Object -First 1
if ($null -eq $avcodec) {
    throw "avcodec-61.dll não encontrada no zip do FFmpeg; estrutura inesperada em $ffmpegExtractDir."
}
$ffmpegBinDir = $avcodec.Directory.FullName
foreach ($dll in $FfmpegDlls) {
    if (-not (Test-Path (Join-Path $ffmpegBinDir $dll))) {
        throw "DLL esperada do FFmpeg ausente no zip: $dll (pasta $ffmpegBinDir)."
    }
}
Write-Host "    DLLs do FFmpeg encontradas em $ffmpegBinDir"

# ---------------------------------------------------------------- DLL DirectShow
Write-Step "Compilando TayCamVirtualCamera.dll (CMake + MSVC, $Configuration x64)"
$cmakeConfigureArgs = @(
    "-S", (Join-Path $WindowsAppDir "virtual-camera"),
    "-B", $VirtualCameraBuildDir
)
if ($cmakeGenerator -ne "") {
    $cmakeConfigureArgs += @("-G", $cmakeGenerator, "-A", "x64")
} else {
    Write-Host "    Versão do VS sem gerador CMake mapeado; usando o gerador padrão."
}
Invoke-Checked "Configuração do CMake" "cmake" $cmakeConfigureArgs
Invoke-Checked "Build da DLL DirectShow" "cmake" @(
    "--build", $VirtualCameraBuildDir, "--config", $Configuration, "--parallel"
)
$virtualCameraDll = @(
    (Join-Path $VirtualCameraBuildDir "$Configuration\TayCamVirtualCamera.dll"),
    (Join-Path $VirtualCameraBuildDir "TayCamVirtualCamera.dll")
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($null -eq $virtualCameraDll) {
    throw "TayCamVirtualCamera.dll não encontrada após o build em $VirtualCameraBuildDir."
}
Write-Host "    DLL: $virtualCameraDll ($((Get-Item $virtualCameraDll).Length) bytes)"

# ---------------------------------------------------------------- testes
if (-not $SkipTests) {
    Write-Step "Rodando TayCam.Tests"
    Invoke-Checked "Testes do TayCam.Tests" "dotnet" @(
        "run", "--project", (Join-Path $WindowsAppDir "TayCam.Tests"),
        "-c", $Configuration
    )
} else {
    Write-Host "    Testes pulados (-SkipTests)."
}

# ---------------------------------------------------------------- staging + manifesto
Write-Step "Montando staging de nativos com manifesto de hashes"
if (Test-Path $StagingDir) { Remove-Item $StagingDir -Recurse -Force }
$stagingFfmpegDir = Join-Path $StagingDir "ffmpeg"
New-Item -ItemType Directory -Force -Path $stagingFfmpegDir | Out-Null

$manifestFiles = @()
foreach ($dll in $FfmpegDlls) {
    $destination = Join-Path $stagingFfmpegDir $dll
    Copy-Item (Join-Path $ffmpegBinDir $dll) $destination -Force
    $manifestFiles += [ordered]@{
        name   = $dll
        kind   = "ffmpeg"
        size   = (Get-Item $destination).Length
        sha256 = Get-Sha256 $destination
    }
}
$stagingVirtualCameraDll = Join-Path $StagingDir "TayCamVirtualCamera.dll"
Copy-Item $virtualCameraDll $stagingVirtualCameraDll -Force
$manifestFiles += [ordered]@{
    name   = "TayCamVirtualCamera.dll"
    kind   = "virtual-camera"
    size   = (Get-Item $stagingVirtualCameraDll).Length
    sha256 = Get-Sha256 $stagingVirtualCameraDll
}

# Licença do FFmpeg que acompanha o zip (embutida junto, ver EmbeddedNatives).
$ffmpegLicense = Get-ChildItem $ffmpegExtractDir -Recurse -Filter "LICENSE.txt" |
    Select-Object -First 1
if ($null -ne $ffmpegLicense) {
    Copy-Item $ffmpegLicense.FullName (Join-Path $StagingDir "ffmpeg-license.txt") -Force
    Write-Host "    Licença do FFmpeg copiada para o staging."
} else {
    Write-Host "    Aviso: LICENSE.txt não encontrado no zip do FFmpeg."
}

$manifest = [ordered]@{
    ffmpegVersion = $FfmpegVersion
    ffmpegSource  = $FfmpegUrl
    files         = $manifestFiles
}
$manifest | ConvertTo-Json -Depth 5 |
    Set-Content -Path (Join-Path $StagingDir "manifest.json") -Encoding UTF8
Write-Host "    Staging: $StagingDir ($($manifestFiles.Count) arquivos no manifesto)"

# ---------------------------------------------------------------- publish
Write-Step "Publicando TayCam single-file self-contained win-x64"
if (Test-Path $PublishDir) { Remove-Item $PublishDir -Recurse -Force }
Invoke-Checked "Publish do TayCam.Windows" "dotnet" @(
    "publish", (Join-Path $WindowsAppDir "TayCam.Windows"),
    "-c", $Configuration,
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:TayCamNativeStagingDir=$StagingDir\",
    "-o", $PublishDir
)
$publishedExe = Join-Path $PublishDir "TayCam.exe"
if (-not (Test-Path $publishedExe)) {
    throw "TayCam.exe não encontrado após o publish em $PublishDir."
}

$finalExe = Join-Path $OutputDir "TayCam-v$Version.exe"
Copy-Item $publishedExe $finalExe -Force
$finalHash = Get-Sha256 $finalExe
"$finalHash  TayCam-v$Version.exe" |
    Set-Content -Path "$finalExe.sha256" -Encoding ASCII
# Compatibilidade: o workflow do GitHub ainda espera o nome v0.1.0 (a
# instalação do app não tem permissão Workflows para atualizá-lo). Copia
# o mesmo binário com o nome antigo para a run não quebrar; o arquivo
# entregue ao usuário é o TayCam-v$Version.exe.
$legacyExe = Join-Path $OutputDir "TayCam-v0.1.0.exe"
Copy-Item $publishedExe $legacyExe -Force
"$finalHash  TayCam-v0.1.0.exe" |
    Set-Content -Path "$legacyExe.sha256" -Encoding ASCII

# ---------------------------------------------------------------- resumo
Write-Step "Resumo"
$exeSizeMb = [Math]::Round((Get-Item $finalExe).Length / 1MB, 1)
Write-Host "    Executável : $finalExe ($exeSizeMb MB)"
Write-Host "    SHA-256    : $finalHash"
Write-Host "    Checksum   : $finalExe.sha256"
Write-Host "    FFmpeg     : $FfmpegVersion (LGPL shared, BtbN $FfmpegReleaseTag)"
Write-Host "    DLL câmera : TayCamVirtualCamera.dll embutida ($((Get-Item $stagingVirtualCameraDll).Length) bytes)"
Write-Host ""
Write-Host "Pronto. Rode o TayCam-v$Version.exe, conecte ao iPhone e clique em"
Write-Host "'Registrar Câmera Virtual' (UAC uma vez) ou use o Modo Zero-Admin."
