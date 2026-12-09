# ONKOS TLS LocalService Probe
# Read-only diagnostic. Does not modify certificates, registry, peer stores, or service configuration.
# Run from an elevated Windows PowerShell 5.1 window:
# powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\LocalServiceTlsProbe.ps1"

param([switch]$RunAsProbe)

$ErrorActionPreference = "Stop"
$taskName = "ONKOS-TLS-LocalService-Diagnostic"
$securityDir = "C:\ProgramData\ONKOS\security"
$pfxPath = Join-Path $securityDir "identidad_equipo.pfx"
$logPath = "C:\ProgramData\ONKOS\security\ONKOS_TLS_LocalService_Diagnostic.txt"
$resultPath = "C:\ProgramData\ONKOS\security\ONKOS_TLS_LocalService_Result.txt"

function Write-ProbeLine {
    param([string]$Message)
    $Message | Out-File -FilePath $logPath -Append -Encoding utf8
}

if ($RunAsProbe) {
    try {
        "ONKOS TLS LocalService probe" | Out-File -FilePath $logPath -Encoding utf8
        Write-ProbeLine ("Fecha: " + (Get-Date -Format "yyyy-MM-dd HH:mm:ss"))
        Write-ProbeLine ("Equipo: " + $env:COMPUTERNAME)
        Write-ProbeLine ("Identidad efectiva: " + [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)
        Write-ProbeLine ("PFX existe: " + (Test-Path -LiteralPath $pfxPath))

        if (-not (Test-Path -LiteralPath $pfxPath)) {
            throw "No se encuentra el PFX en la ruta esperada."
        }

        $flags = [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet -bor
                 [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::Exportable

        $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2
        $cert.Import($pfxPath, [string]::Empty, $flags)

        Write-ProbeLine ("Certificado cargado: SI")
        Write-ProbeLine ("Asunto: " + $cert.Subject)
        Write-ProbeLine ("Huella: " + $cert.Thumbprint)
        Write-ProbeLine ("Tiene llave privada: " + $cert.HasPrivateKey)

        if (-not $cert.HasPrivateKey) {
            throw "El certificado se cargó, pero HasPrivateKey es False."
        }

        $rsa = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
        if ($null -eq $rsa) {
            throw "GetRSAPrivateKey devolvió null."
        }

        $data = [System.Text.Encoding]::UTF8.GetBytes("ONKOS LocalService TLS diagnostic")
        $signature = $rsa.SignData(
            $data,
            [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.RSASignaturePadding]::Pkcs1
        )

        $rsa.Dispose()
        $cert.Dispose()

        Write-ProbeLine "Firma SHA-256: CORRECTA"
        "SUCCESS" | Out-File -FilePath $resultPath -Encoding ascii
    }
    catch {
        Write-ProbeLine ("ERROR: " + $_.Exception.ToString())
        "ERROR" | Out-File -FilePath $resultPath -Encoding ascii
    }
    exit
}

# Launcher: create a temporary Scheduled Task that runs the probe as LocalService.
try {
    if (-not (Test-Path -LiteralPath $pfxPath)) {
        throw "No se encuentra $pfxPath. Ejecute este diagnóstico en un equipo con ONKOS instalado."
    }

    Remove-Item -LiteralPath $logPath, $resultPath -Force -ErrorAction SilentlyContinue
    $scriptPath = $MyInvocation.MyCommand.Path
    $actionArgs = '-NoProfile -ExecutionPolicy Bypass -File "' + $scriptPath + '" -RunAsProbe'
    $action = New-ScheduledTaskAction -Execute "powershell.exe" -Argument $actionArgs
    $principal = New-ScheduledTaskPrincipal -UserId "NT AUTHORITY\LOCAL SERVICE" -LogonType ServiceAccount -RunLevel Limited
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 2) -StartWhenAvailable

    Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName $taskName

    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and -not (Test-Path -LiteralPath $resultPath)) {
        Start-Sleep -Seconds 1
    }

    if (Test-Path -LiteralPath $logPath) {
        Get-Content -LiteralPath $logPath
    }

    if (Test-Path -LiteralPath $resultPath) {
        $status = (Get-Content -LiteralPath $resultPath -Raw).Trim()
        Write-Host ""
        Write-Host ("Resultado: " + $status)
    }
    else {
        Write-Warning "La tarea no generó resultado en 30 segundos. Consulte el Programador de tareas y el registro de la tarea."
    }
}
catch {
    Write-Host ("No se pudo ejecutar la prueba: " + $_.Exception.Message) -ForegroundColor Red
}
finally {
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
}
