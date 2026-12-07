# Auditoría técnica — ONKOS File Transfer 2.0

**Rama revisada:** `v2-architecture`  
**Commit de referencia:** `8916c351f4c6a27b63209301108a7dd99b9f7f9f`  
**Fecha:** 2026-12-07

## Alcance

Revisión estática de la arquitectura modular `ONKOS.Core`, `ONKOS.Service`, `ONKOS.UI`, `ONKOS.Tests`, el flujo de compilación de GitHub Actions, el instalador Inno Setup y las rutas críticas de transferencia, recepción, autenticación, almacenamiento y limpieza de temporales.

La revisión del código y la compilación no sustituyen las pruebas de integración entre dos equipos Windows.

## Correcciones aplicadas

1. **Diálogos modales:** la superposición de la interfaz ya no se entrega deshabilitada como propietario de `ShowDialog`.
2. **Autorización entrante:** los equipos nuevos quedan pendientes; el servicio comprueba bloqueo por huella/IP, estado de autorización y política de autoaceptación antes de aceptar el contenido.
3. **Persistencia de confianza:** los estados desconocidos o inválidos no se consideran aprobados; los registros heredados marcados por el comportamiento anterior como `AutoAceptar` pasan a revisión pendiente.
4. **Huella del destinatario:** se valida el formato SHA-256; un cambio de huella para un destino conocido bloquea el envío en vez de reemplazar silenciosamente la huella fijada.
5. **Carpetas:** el remitente usa `.onkosfolder`, extensión que reconoce el receptor; los paquetes se validan antes de moverlos al destino final.
6. **Extracción:** si falla la extracción de un paquete, se intenta retirar la carpeta parcialmente extraída.
6b. **Contenido de carpetas:** el paquete conserva el nombre de la carpeta como destino y comprime solo su contenido, evitando crear una carpeta duplicada dentro de otra con el mismo nombre.
7. **Espacio disponible:** los errores al consultar espacio libre ya no se interpretan como disponibilidad suficiente.
8. **Temporales:** la limpieza al iniciar la cola solo elimina paquetes y archivos `.part` con más de 24 horas, evitando borrar transferencias activas.
9. **Preparación de lotes:** se limpian los ZIP temporales creados si falla la preparación de un lote.
10. **Cálculo de carpetas:** el cálculo de tamaño continúa aunque encuentre subcarpetas sin permiso de lectura.
11. **Concurrencia de confianza:** el almacén de autorización usa un mutex entre procesos; las esperas agotadas del historial no continúan como si se hubiera adquirido el bloqueo.
12. **Protección de datos:** si DPAPI falla al guardar la lista de confianza, la aplicación ya no recurre a guardar esa información en texto plano.
13. **Diagnóstico:** el registro incluye la excepción completa y su stack trace.
14. **Protocolo de red:** las cadenas UTF-8 recibidas desde TCP tienen límites de tamaño antes de reservar memoria; se añadió una prueba de regresión para cadenas sobredimensionadas.
15. **Descubrimiento LAN:** se descartan datagramas vacíos, sobredimensionados, con estructura incorrecta o huella SHA-256 inválida.
16. **Cierre del servicio:** los sockets aceptados tienen una ruta de cierre incluso si el servicio se detiene antes de programar el manejador.
17. **Instalador/actualización:** el instalador espera a que Windows libere el servicio eliminado antes de recrearlo, evitando el error `ERROR_SERVICE_MARKED_FOR_DELETE`; el acceso directo se crea en el escritorio común en instalación administrativa.
18. **Visor de eventos:** el instalador registra el origen `ONKOS Transfer Service` en el registro Application antes de iniciar el servicio, evitando advertencias por origen inexistente cuando los permisos lo permiten.
19. **Avisos de autorización:** las solicitudes pendientes usan la categoría de notificación de autorización, separada de los bloqueos de seguridad.
20. **Espacio de extracción:** el receptor calcula el tamaño descomprimido del paquete y comprueba el espacio disponible antes de extraerlo; se añadieron pruebas para tamaño expandido y rechazo de ZIP traversal.

## Validaciones automatizadas

El workflow de Windows compila en Release/AnyCPU:

- `ONKOS.Core`
- `ONKOS.Service`
- `ONKOS.UI`
- `ONKOS.Tests`

La suite de consola cubre reglas de rutas, hash, broadcast, caché, cola, notificaciones, estados de confianza, formato de huella, extensión de paquete, decodificación de cadenas acotadas, tamaño expandido y rechazo de rutas ZIP maliciosas.

**Importante:** los workflows de los commits `5692aa3`, `745995b`, `514e6f8`, `142ca2b` y `8609bef` finalizaron correctamente. El commit más reciente debe validarse por separado cuando termine su ejecución.

## Riesgos pendientes que requieren trabajo adicional

### Crítico — clave privada del equipo

`DeviceIdentityStore` guarda un PFX exportable, sin contraseña, en `C:\ProgramData\ONKOS\security\identidad_equipo.pfx`. La ACL aplicada a la carpeta concede lectura/ejecución al grupo local **Users**. Por tanto, usuarios locales estándar pueden leer y copiar la clave privada y suplantar la identidad compartida del equipo.

No se ha cambiado este diseño porque la UI y el servicio comparten actualmente la misma identidad; restringir la ACL sin separar las identidades podría impedir que la UI envíe o que el servicio reciba. La solución correcta requiere separar la identidad TLS del servicio (privada para LocalService/SYSTEM) de la identidad cliente de cada usuario, o implantar un almacén de certificados con permisos de clave privada bien definidos.

### Alto — confianza inicial TLS

Los callbacks de validación de `SslStream` aceptan el certificado durante el handshake porque se usan certificados autofirmados. La huella se valida después mediante aprobación entrante y fijación TOFU saliente. La fijación protege conexiones posteriores, pero la primera conexión no está protegida contra un intermediario que suplante al destino. Se requiere verificación fuera de banda de la huella o una PKI interna.

### Alto — reinicio de confianza del destinatario

Si un equipo reinstala ONKOS y genera un certificado nuevo, el remitente detectará el cambio y bloqueará la conexión. Falta una función administrativa controlada para revisar y restablecer una huella de destino después de verificar físicamente el equipo.

### Integración pendiente

No se ejecutaron desde este entorno pruebas reales de:

- Transferencia entre dos computadores en la LAN.
- Instalación, actualización y desinstalación en equipos de laboratorio.
- Servicio bajo LocalService, ACL efectivas y reglas de firewall.
- Recepción de archivos/carpetas grandes, concurrencia, cancelación, reintentos y cortes de red.
- Escalas DPI y temas en Windows reales.

## Nota sobre proyectos heredados

Las carpetas `ONKOSFileTransfer` y `ONKOSTransferService` contienen una implementación anterior. El workflow y el instalador de la arquitectura modular usan `ONKOS.UI` y `ONKOS.Service`. No deben mezclarse binarios de ambas generaciones.
