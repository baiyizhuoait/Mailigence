# =============================================================================
# Builds the Windows green (portable) package for Mailigence.
#
#   powershell -ExecutionPolicy Bypass -File packaging\build-portable.ps1
#
# Output:  dist\Mailigence-win64.zip
#          -> extract -> double-click Mailigence.exe -> browser opens
#
# What ends up inside the zip:
#   Mailigence-<ver>-win64\
#     Mailigence.exe        tray launcher (compiled here from launcher\Mailigence.cs)
#     app\                  FastAPI backend source + run.py
#     web\                  compiled React SPA, served by the backend itself
#     runtime\python\       embedded Python 3.11 + all backend dependencies
#     pgsql\                portable PostgreSQL 16 (bin, lib, share only)
#     licenses\             every license the bundle has to ship
#     使用说明.txt
#
# Nothing in the bundle points at GitHub, Docker, Python or a terminal: the
# audience is office workers who will give up if the first step needs a shell.
# =============================================================================
param(
    [string]$Version = "0.2.0",
    [switch]$SkipFrontendBuild,
    [switch]$SkipZip
)

$ErrorActionPreference = 'Stop'
$Repo  = Split-Path -Parent $PSScriptRoot
$Build = Join-Path $Repo 'build'
$Cache = Join-Path $Build 'cache'
$StageRoot = Join-Path $Build 'portable'
$Stage = Join-Path $StageRoot ('Mailigence-' + $Version + '-win64')
$Dist  = Join-Path $Repo 'dist'

$PgSrc  = Join-Path $Repo '.pginstall\pgsql'
$PyExe  = Join-Path $Repo 'backend\.venv\Scripts\python.exe'
$CscExe = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

$EmbedVer = '3.11.9'
$EmbedZip = Join-Path $Cache ('python-' + $EmbedVer + '-embed-amd64.zip')
$EmbedUrl = 'https://www.python.org/ftp/python/' + $EmbedVer + '/python-' + $EmbedVer + '-embed-amd64.zip'

function Step([string]$Message) {
    Write-Host ''
    Write-Host ('==> ' + $Message) -ForegroundColor Cyan
}

# Native tools: $ErrorActionPreference is 'Stop' script-wide, and under it any
# stderr line from a native tool becomes a terminating NativeCommandError (pip
# prints notes to stderr, robocopy prints everything to stdout). Success is
# judged by the exit code instead.
function Invoke-Native {
    param(
        [Parameter(Mandatory = $true)][string]$Exe,
        [string[]]$Arguments = @(),
        [string]$WorkDir = $null
    )
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        if ($WorkDir) { Push-Location $WorkDir }
        try { & $Exe @Arguments | Out-Host }
        finally { if ($WorkDir) { Pop-Location } }
        return $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }
}

# Explorer-quality icon: a 256px PNG inside an .ico (the one form Windows has
# supported since Vista). Without this the exe and the tray show a generic icon,
# which is exactly what a user reads as "untrusted download".
function New-IconFile {
    param([string]$PngPath, [string]$IcoPath)
    Add-Type -AssemblyName System.Drawing
    $src = [System.Drawing.Image]::FromFile($PngPath)
    try {
        $size = 256
        $bmp = New-Object System.Drawing.Bitmap -ArgumentList $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $g.DrawImage($src, 0, 0, $size, $size)
        } finally { $g.Dispose() }
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $png = $ms.ToArray()
        $ms.Dispose()
        $bmp.Dispose()
    } finally { $src.Dispose() }

    $fs = [System.IO.File]::Create($IcoPath)
    $bw = New-Object System.IO.BinaryWriter($fs)
    try {
        $bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]1)   # ICONDIR
        $bw.Write([byte]0); $bw.Write([byte]0)                             # 256px = 0
        $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([UInt16]1); $bw.Write([UInt16]32)
        $bw.Write([UInt32]$png.Length)
        $bw.Write([UInt32]22)                                              # offset = 6 + 16
        $bw.Write($png)
    } finally { $bw.Dispose(); $fs.Dispose() }
}

# ---- 0. preflight ------------------------------------------------------------
Step 'Checking build inputs'
foreach ($required in @($PgSrc, $PyExe, $CscExe)) {
    if (-not (Test-Path $required)) {
        throw "Missing build input: $required"
    }
}
if (-not (Test-Path (Join-Path $PgSrc 'bin\initdb.exe'))) {
    throw "Portable PostgreSQL not found in $PgSrc"
}
New-Item -ItemType Directory -Force -Path $Cache, $Dist | Out-Null
if (Test-Path $Stage) { Remove-Item $Stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Stage | Out-Null
Write-Host ('    target: ' + $Stage)

# ---- 1. PostgreSQL (bin/lib/share only) --------------------------------------
# The binaries zip also carries pgAdmin 4 (628 MB), doc, include and
# StackBuilder. None of it is needed to run a server, and pgAdmin alone would
# triple the download size.
Step 'Copying portable PostgreSQL (bin, lib, share)'
$pgExit = Invoke-Native -Exe 'robocopy.exe' -Arguments @(
    $PgSrc, (Join-Path $Stage 'pgsql'), '/E',
    '/XD', 'pgAdmin 4', 'doc', 'include', 'StackBuilder',
    '/XF', '*.pdb',
    '/NFL', '/NDL', '/NJH', '/NJS', '/R:1', '/W:1'
)
if ($pgExit -ge 8) { throw "robocopy failed copying PostgreSQL (exit $pgExit)" }

# ---- 2. Embedded Python ------------------------------------------------------
Step ('Preparing embedded Python ' + $EmbedVer)
if (-not (Test-Path $EmbedZip)) {
    Write-Host '    downloading python.org embeddable package...'
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest -Uri $EmbedUrl -OutFile $EmbedZip -UseBasicParsing
}
$PyRoot = Join-Path $Stage 'runtime\python'
New-Item -ItemType Directory -Force -Path $PyRoot | Out-Null
Expand-Archive -Path $EmbedZip -DestinationPath $PyRoot -Force

# The stock ._pth only exposes python311.zip and the cwd, and it disables
# `site` — so nothing in Lib\site-packages would ever be importable.
$pthFile = Join-Path $PyRoot 'python311._pth'
@(
    'python311.zip',
    '.',
    'Lib\site-packages',
    'import site'
) | Set-Content -Path $pthFile -Encoding ASCII
New-Item -ItemType Directory -Force -Path (Join-Path $PyRoot 'Lib\site-packages') | Out-Null

Step 'Installing backend dependencies into the bundle'
$SitePackages = Join-Path $PyRoot 'Lib\site-packages'
$pipExit = Invoke-Native -Exe $PyExe -Arguments @(
    '-m', 'pip', 'install',
    '--disable-pip-version-check',
    '--no-warn-script-location',
    '--prefer-binary',
    '--target', $SitePackages,
    '-r', (Join-Path $Repo 'backend\requirements.txt')
)
if ($pipExit -ne 0) { throw "pip install failed (exit $pipExit)" }

# A broken bundle must fail here, not on the user's desktop. The probe string
# deliberately contains no double quotes: PowerShell 5 rewrites embedded quotes
# when handing arguments to a native exe, which silently truncated this line the
# first time it was written.
$probe = Invoke-Native -Exe (Join-Path $PyRoot 'python.exe') -Arguments @(
    '-c', 'import fastapi, uvicorn, sqlalchemy, psycopg, pydantic, alembic, cryptography, httpx, multipart, dotenv, email_validator; print(1)'
)
if ($probe -ne 0) { throw 'The bundled interpreter cannot import the backend dependencies.' }

# ---- 3. Backend source -------------------------------------------------------
Step 'Copying backend source'
$backendExit = Invoke-Native -Exe 'robocopy.exe' -Arguments @(
    (Join-Path $Repo 'backend'), (Join-Path $Stage 'app'), '/E',
    '/XD', '.venv', 'tests', '__pycache__', '.pytest_cache',
    '/XF', '.env', '*.log',
    '/NFL', '/NDL', '/NJH', '/NJS', '/R:1', '/W:1'
)
if ($backendExit -ge 8) { throw "robocopy failed copying the backend (exit $backendExit)" }

# ---- 4. Frontend build -------------------------------------------------------
$WebDir = Join-Path $Stage 'web'
if (-not $SkipFrontendBuild) {
    Step 'Building the frontend (tsc + vite)'
    if (-not (Test-Path (Join-Path $Repo 'frontend\node_modules'))) {
        $npmExit = Invoke-Native -Exe 'npm.cmd' -Arguments @('install') -WorkDir (Join-Path $Repo 'frontend')
        if ($npmExit -ne 0) { throw "npm install failed (exit $npmExit)" }
    }
    $buildExit = Invoke-Native -Exe 'npm.cmd' -Arguments @('run', 'build') -WorkDir (Join-Path $Repo 'frontend')
    if ($buildExit -ne 0) { throw "npm run build failed (exit $buildExit)" }
}
Step 'Copying compiled web assets'
$distDir = Join-Path $Repo 'frontend\dist'
if (-not (Test-Path (Join-Path $distDir 'index.html'))) { throw "No build output in $distDir" }
New-Item -ItemType Directory -Force -Path $WebDir | Out-Null
$webExit = Invoke-Native -Exe 'robocopy.exe' -Arguments @(
    $distDir, $WebDir, '/E',
    '/NFL', '/NDL', '/NJH', '/NJS', '/R:1', '/W:1'
)
if ($webExit -ge 8) { throw "robocopy failed copying the web assets (exit $webExit)" }

# ---- 5. Launcher -------------------------------------------------------------
Step 'Compiling the launcher'
$iconPath = Join-Path $Build 'mailigence.ico'
$iconArg = @()
try {
    New-IconFile -PngPath (Join-Path $Repo 'frontend\public\icon-192.png') -IcoPath $iconPath
    $iconArg = @('/win32icon:"' + $iconPath + '"')
    Write-Host '    icon embedded'
} catch {
    Write-Host ('    icon skipped: ' + $_.Exception.Message) -ForegroundColor Yellow
}

$cscArgs = @(
    '/nologo', '/codepage:65001', '/target:winexe', '/platform:anycpu', '/optimize+',
    ('/out:"' + (Join-Path $Stage 'Mailigence.exe') + '"'),
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll'
) + $iconArg + @((Join-Path $PSScriptRoot 'launcher\Mailigence.cs'))
$cscExit = Invoke-Native -Exe $CscExe -Arguments $cscArgs
if ($cscExit -ne 0) { throw "csc failed (exit $cscExit)" }

# ---- 6. Licenses + readme ----------------------------------------------------
Step 'Collecting licenses'
$LicDir = Join-Path $Stage 'licenses'
New-Item -ItemType Directory -Force -Path $LicDir | Out-Null
Copy-Item (Join-Path $Repo 'LICENSE') (Join-Path $LicDir 'Mailigence-MIT.txt') -Force
Copy-Item (Join-Path $PSScriptRoot 'licenses\PostgreSQL.txt') (Join-Path $LicDir 'PostgreSQL.txt') -Force
$psfLicense = Join-Path $PyRoot 'LICENSE.txt'
if (Test-Path $psfLicense) {
    Copy-Item $psfLicense (Join-Path $LicDir 'Python-PSF.txt') -Force
}

# Every wheel ships its own license inside <package>.dist-info; collect them so
# the zip carries the notices instead of only linking to them.
$pkgLicDir = Join-Path $LicDir 'python-packages'
New-Item -ItemType Directory -Force -Path $pkgLicDir | Out-Null
Get-ChildItem -Path $SitePackages -Directory -Filter '*.dist-info' | ForEach-Object {
    $pkgName = ($_.Name -split '-')[0]
    Get-ChildItem -Path $_.FullName -File | Where-Object {
        $_.Name -match '^(LICENSE|LICENCE|COPYING|NOTICE)'
    } | ForEach-Object {
        Copy-Item $_.FullName (Join-Path $pkgLicDir ($pkgName + '-' + $_.Name)) -Force
    }
}

Copy-Item (Join-Path $PSScriptRoot '使用说明.txt') (Join-Path $Stage '使用说明.txt') -Force

# ---- 7. Zip ------------------------------------------------------------------
if ($SkipZip) {
    Step ('Staging only (zip skipped): ' + $Stage)
    exit 0
}

Step 'Creating the zip'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$ZipPath = Join-Path $Dist 'Mailigence-win64.zip'
if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $Stage, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $true
)

$zipMb = [math]::Round((Get-Item $ZipPath).Length / 1MB, 1)
$hash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash

Step 'Done'
Write-Host ('    ' + $ZipPath)
Write-Host ('    size:   ' + $zipMb + ' MB')
Write-Host ('    sha256: ' + $hash)
Write-Host ''
Write-Host 'Next: upload dist\Mailigence-win64.zip as a GitHub Release asset named' -ForegroundColor Yellow
Write-Host '      Mailigence-win64.zip, then https://mailigence.online/download/Mailigence-win64.zip' -ForegroundColor Yellow
Write-Host '      serves it directly (see worker\index.js).' -ForegroundColor Yellow
