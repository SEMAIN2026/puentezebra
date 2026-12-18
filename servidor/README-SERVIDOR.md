# PuenteZebra SERVIDOR v2.1.0

Código fuente: `PuenteZebraServidor.cs` (C#, se compila con csc.exe de .NET Framework).

## Qué cambió (2026-12-18)
El servidor anterior (v2.0.3, Go) mandaba TODO lo que llegaba al puerto 9101
crudo por el spooler RAW a la Epson L3250. Resultado: el ESC/P-R de la app
no imprimía nada, y cualquier sondeo HTTP (GET /) salía impreso como texto
crudo en la hoja. Con PCL salían símbolos.

Ahora:
- **9100 etiquetas**: ZPL crudo por spooler RAW a la Zebra ZD220 (igual que antes).
  Peticiones HTTP se descartan.
- **9101 documentos**: 
  - ESC/P-R de la app: se decodifica la trama (líneas `dsnd`, RLE) a imagen
    y se imprime por el controlador de Windows de la Epson (hoja carta).
  - PDF: se imprime con SumatraPDF.
  - Texto plano: se imprime como texto por el controlador.
  - HTTP y formatos no reconocidos: se descartan, no se imprimen.
- **9181**: túnel a QZ Tray local (127.0.0.1:8181), igual que antes.

## Instalación en la PC
- Exe en `C:\PuenteZebra\PuenteZebra-SERVIDOR.exe`, arranque automático por
  registro Run "PuenteZebra SERVIDOR", regla de firewall "PuenteZebra SERVIDOR v2.1".
- Respaldo del exe anterior: `C:\PuenteZebra\respaldo-PuenteZebra-SERVIDOR-v2.0.3.exe`.
- Log: `%LOCALAPPDATA%\PuenteZebra\log-SERVIDOR.txt` (mismo de antes).
- Compilar: `csc /target:winexe /reference:System.Drawing.dll PuenteZebraServidor.cs`
