# Seguridad — ONKOS File Transfer 2.0

## Controles de seguridad implementados

1. **Canal cifrado con TLS 1.2+ y autenticación mutua:**
   * Las transferencias por TCP (`5050`) negocian TLS 1.2+ mediante `SslStream`, exigiendo identidad del equipo y verificación de huella SHA-256 tanto en cliente como en servidor.
2. **Autorización explícita por huella SHA-256 y políticas del receptor:**
   * Los equipos desconocidos quedan en estado **Pendiente**; el administrador debe aprobarlos desde **Actividad > Equipos** antes de recibir archivos.
   * Los equipos bloqueados por huella o IP se rechazan antes de escribir el contenido. La opción `Autoaceptar equipos autorizados` solo permite recibir de equipos previamente aprobados.
   * El remitente fija la primera huella observada de cada destino (TOFU) y bloquea cambios posteriores de certificado. La primera conexión todavía requiere verificación confiable de identidad fuera de banda para resistir un intermediario activo.
3. **Validación estricta de protocolo, rutas e integridad:**
   * Las cadenas recibidas por TCP tienen límites de bytes UTF-8 antes de ser decodificadas; las rutas relativas bloquean secuencias `..`, rutas absolutas, caracteres inválidos y nombres reservados de Windows.
   * Cada archivo se escribe primero en un temporal `.part`, se calcula su hash **SHA-256** durante la transmisión y solo se mueve al destino final si el hash coincide. Los paquetes `.onkosfolder` se validan antes de guardarse y la extracción fallida se revierte cuando es posible.
4. **Control de concurrencia y escritura atómica:**
   * El servicio aplica límites de concurrencia global y por IP de origen para mitigar saturación de conexiones.
   * Los archivos de configuración, contactos, historial y notificaciones usan escrituras atómicas coordinadas con `Mutex` y permisos de carpeta gestionados en `ProgramData\ONKOS`.
5. **Servicio de Windows y reglas de firewall:**
   * `ONKOS_Setup.iss` instala `ONKOSTransferService` bajo `NT AUTHORITY\LocalService` (privilegios mínimos) con reinicio automático ante fallos y configura reglas de firewall de Windows acotadas a `remoteip=LocalSubnet` en perfiles `private,domain` para TCP `5050` y UDP `5051`.
