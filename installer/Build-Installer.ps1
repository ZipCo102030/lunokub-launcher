param(
    [string]$CompilerPath
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $projectRoot 'Lunokub.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+(?:\.\d+)?$') {
    throw 'Set a numeric Version in Lunokub.csproj before creating the installer.'
}

if (-not $CompilerPath) {
    $CompilerPath = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
}
if (-not $CompilerPath) {
    $compilerCandidates = @(
        "${env:ProgramFiles}\Inno Setup 7\ISCC.exe"
        "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe"
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    $CompilerPath = $compilerCandidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (-not $CompilerPath -or -not (Test-Path -LiteralPath $CompilerPath -PathType Leaf)) {
    throw 'Install Inno Setup or pass its ISCC.exe path with -CompilerPath.'
}

$output = Join-Path $projectRoot 'bin\Release\installer'
$payload = Join-Path $output ('payload-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $payload -Force | Out-Null
& dotnet publish $project -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $payload
if ($LASTEXITCODE -ne 0) { throw 'Lunokub publish failed.' }

if (-not (Test-Path -LiteralPath (Join-Path $payload 'Lunokub.exe') -PathType Leaf) -or
    -not (Test-Path -LiteralPath (Join-Path $payload 'coreclr.dll') -PathType Leaf)) {
    throw 'The payload must contain Lunokub and the self-contained .NET runtime.'
}
$localData = Get-ChildItem -LiteralPath $payload -Recurse -Force | Where-Object {
    $_.Name -match '(?i)\.(?:dpapi|pdb|jar|mca|mrpack|log)$|^\.env(?:\.|$)|^(?:settings\.json|accounts\.json|release-feed\.txt|pack-install-queue\.json|level\.dat|servers\.dat)$|^(?:profiles|saves|mods|resourcepacks|shaderpacks|logs|minecraft-cache|\.minecraft|\.lunokub)$'
}
if ($localData) { throw 'Unexpected local or debug files in the installer payload.' }

& $CompilerPath "/DAppVersion=$version" "/DPayloadDir=$payload" "/O$output" (Join-Path $PSScriptRoot 'Lunokub.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }

$name = "Lunokub-Setup-$version-Windows-x64.exe"
$setup = Join-Path $output $name
$sha256 = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$setup.sha256" -Value "$sha256  $name" -Encoding ASCII
Write-Output $setup
