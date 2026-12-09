# Historial de cambios - ONKOS File Transfer

## 2.0.2 - 2026-12-09
- Diagnóstico de recepción por etapas: conexión TCP, negociación TLS, huella remota, cabecera, autorización y escritura del archivo.
- Registro de excepciones completas y trazas en el servicio receptor para investigar errores de acceso y cierres durante TLS.
- Registro de excepciones completas en los reintentos de envío del cliente.
- No se modifican certificados, huellas de confianza ni datos existentes de los equipos.

## 2.0.1 - 2026-12-07
- Primera versión con numeración de mantenimiento formalizada.
- Correcciones de carga de identidad/certificado para el servicio y la interfaz.
- Política TLS 1.2 uniforme; Windows 7 SP1 requiere actualizaciones compatibles de Schannel y .NET.
- Registro ampliado de errores de negociación TLS.
- Instalador y artefactos de GitHub Actions identificados con la versión del producto.

## 2.0.0
- Versión inicial de ONKOS File Transfer 2.0.
