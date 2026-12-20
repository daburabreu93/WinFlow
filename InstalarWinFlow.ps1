# Instala WinFlow de forma permanente en %LOCALAPPDATA%\WinFlow,
# lo activa para iniciar automaticamente con Windows y lo lanza independiente.

$ErrorActionPreference = "Stop"

$projectDir = $PSScriptRoot
$releaseDir = Join-Path $projectDir "bin\Release\net10.0-windows"
$installDir = Join-Path $env:LOCALAPPDATA "WinFlow"
$targetExe  = Join-Path $installDir "WinFlow.exe"

if (-not (Test-Path (Join-Path $releaseDir "WinFlow.exe"))) {
    Write-Host "Compilando WinFlow en modo Release..." -ForegroundColor Cyan
    dotnet build (Join-Path $projectDir "MacBar.csproj") -c Release
}

# 1. Cerrar cualquier instancia previa de WinFlow
$running = Get-Process -Name "WinFlow" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Cerrando instancia anterior de WinFlow..." -ForegroundColor Yellow
    $running | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 600
}

# 2. Copiar binarios a carpeta permanente del usuario
New-Item -ItemType Directory -Path $installDir -Force | Out-Null
Get-ChildItem -Path $releaseDir -File | Where-Object { $_.Extension -ne ".log" } | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination $installDir -Force
}

$backupScript = Join-Path $projectDir "RestaurarBarraWindows.ps1"
if (Test-Path $backupScript) {
    Copy-Item -Path $backupScript -Destination $installDir -Force
}

# 3. Registrar inicio automatico con Windows (HKCU\...\Run)
$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
Set-ItemProperty -Path $runKey -Name "WinFlow" -Value "`"$targetExe`""
Write-Host "Inicio automatico registrado en: $runKey -> $targetExe" -ForegroundColor Green

# 4. Sincronizar StartWithWindows = true en config.json sin perder tus ajustes/apps ancladas
$configDir  = Join-Path $env:APPDATA "WinFlow"
$configPath = Join-Path $configDir "config.json"
if (Test-Path $configPath) {
    try {
        $cfg = Get-Content -Path $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $cfg.StartWithWindows = $true
        $cfg | ConvertTo-Json -Depth 10 | Set-Content -Path $configPath -Encoding UTF8
    } catch { }
}

# 5. Crear acceso directo en el Menu Inicio
$startMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
$lnkPath = Join-Path $startMenuDir "WinFlow.lnk"
try {
    $shell = New-Object -ComObject WScript.Shell
    $sc = $shell.CreateShortcut($lnkPath)
    $sc.TargetPath = $targetExe
    $sc.IconLocation = "$targetExe,0"
    $sc.WorkingDirectory = $installDir
    $sc.Description = "WinFlow - Barra superior y Dock Fluent para Windows 11"
    $sc.Save()
    Write-Host "Acceso directo creado en el Menu Inicio: $lnkPath" -ForegroundColor Green
} catch { }

# 6. Lanzar WinFlow completamente desacoplado via explorer.exe (permanece activo al cerrar la terminal/IDE)
Start-Process -FilePath "explorer.exe" -ArgumentList "`"$targetExe`""
Start-Sleep -Milliseconds 1500

$proc = Get-Process -Name "WinFlow" -ErrorAction SilentlyContinue
if ($proc) {
    Write-Host "WinFlow instalado y ejecutandose de forma independiente (PID: $($proc.Id))!" -ForegroundColor Green
} else {
    Write-Host "Aviso: no se detecto WinFlow en ejecucion; puedes abrirlo desde el Menu Inicio." -ForegroundColor Yellow
}
