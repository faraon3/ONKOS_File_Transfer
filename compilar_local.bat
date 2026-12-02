@echo off
setlocal EnableExtensions
title Compilador Local - ONKOS File Transfer 2.0

set "ISCC=C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
if not exist "%ISCC%" set "ISCC=C:\Program Files\Inno Setup 6\ISCC.exe"

echo [1/4] Compilando ONKOS.Core, ONKOS.Service y ONKOS.UI (Release)...
msbuild ONKOS.Core\ONKOS.Core.csproj /p:Configuration=Release /p:Platform=AnyCPU /m
if errorlevel 1 (
    echo ERROR compilando ONKOS.Core.
    pause
    exit /b 1
)

msbuild ONKOS.Service\ONKOS.Service.csproj /p:Configuration=Release /p:Platform=AnyCPU /m
if errorlevel 1 (
    echo ERROR compilando ONKOS.Service.
    pause
    exit /b 1
)

msbuild ONKOS.UI\ONKOS.UI.csproj /p:Configuration=Release /p:Platform=AnyCPU /m
if errorlevel 1 (
    echo ERROR compilando ONKOS.UI.
    pause
    exit /b 1
)

echo.
echo [2/4] Compilando y ejecutando ONKOS.Tests (Release)...
msbuild ONKOS.Tests\ONKOS.Tests.csproj /p:Configuration=Release /p:Platform=AnyCPU /m
if errorlevel 1 (
    echo ERROR compilando ONKOS.Tests.
    pause
    exit /b 1
)

"ONKOS.Tests\bin\Release\ONKOS.Tests.exe"
if errorlevel 1 (
    echo ERROR en las pruebas de ONKOS.Tests.
    pause
    exit /b 1
)

echo.
echo [3/4] Generando Instalador con Inno Setup...
if exist "%ISCC%" (
    "%ISCC%" ONKOS_Setup.iss
    if errorlevel 1 (
        echo ERROR generando el instalador.
        pause
        exit /b 1
    )
    echo.
    echo ====================================================
    echo  LISTO! Instalador generado en:
    echo  Output\Instalador_ONKOS_File_Transfer_2.0.exe
    echo ====================================================
) else (
    echo ISCC.exe no encontrado. Binarios compilados en bin\Release de cada proyecto.
)

pause
exit /b 0
