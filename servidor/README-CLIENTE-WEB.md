# PuenteZebra cliente web QZ (sin instalar exe)

Para otra computadora donde Windows bloquea el cliente sin firma
(Control inteligente de aplicaciones administrado): no se instala nada.

## Uso

1. En la otra computadora, abrir en el navegador:
   `http://192.168.88.89:9180/`
2. La página se conecta sola al QZ Tray de la PC servidor y lista sus
   impresoras; queda elegida la Zebra (ZDesigner ZD220-203dpi ZPL).
3. Pegar el ZPL o subir archivo .zpl/.txt, elegir copias y dar
   **Imprimir etiqueta por QZ Tray**.
4. Botón de respaldo: **Imprimir directo sin QZ** manda el ZPL al puerto
   9100 del servidor, misma Zebra.

## Cómo funciona (servidor v2.3.0)

- 9180: página cliente + `qz-tray.js` (del QZ Tray instalado) +
  certificado público + firma de mensajes SHA512.
- 9182: túnel WebSocket inseguro (LAN) a QZ Tray 8182. Se usa este y no
  el 9181→8181 seguro porque el certificado wss de QZ solo vale para
  `localhost`, no para la IP del servidor.
- 9181: túnel seguro a 8181, se conserva como estaba.
- 9100 etiquetas ZPL y 9101 documentos: sin cambios.
- Mensajes QZ firmados con certificado autofirmado SEMAIN
  (CN=PuenteZebra Cliente). El certificado público está instalado como
  `C:\Program Files\QZ Tray\override.crt` para que QZ confíe sin pedir
  permiso; la clave privada vive solo en `C:\PuenteZebra\qz-private.pem`
  (ACL solo usuario) y nunca se sirve por web ni va al repo.
- Firewall: regla entrante TCP 9180,9181,9182 perfiles Privada/Dominio.
- Autostart igual: PuenteZebra SERVIDOR y QZ Tray inician con Windows.

## Verificado 2026-12-18

- Conexión QZ por `ws://192.168.88.89:9182`, 11 impresoras listadas,
  Zebra detectada, sin diálogo de permiso.
- 1 etiqueta de prueba impresa por QZ a la ZDesigner.
