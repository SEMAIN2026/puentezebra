using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// PuenteZebra SERVIDOR v2.1.1
// 9100 etiquetas ZPL -> spooler RAW a la Zebra.
// 9101 documentos ESC/P-R -> se DECODIFICA la trama a imagen y se imprime
//      por el controlador de Windows de la Epson. (Antes se mandaba el
//      ESC/P-R crudo por el spooler RAW al puerto EpsonNet y la impresora
//      no hacía nada; y con PCL salían símbolos.)
//      Si llega un PDF, se imprime con SumatraPDF si está disponible.
// 9181 túnel QZ Tray -> 127.0.0.1:8181.
class PuenteZebraServidor
{
    const string Version = "2.1.1";
    const string ImpresoraEtiquetas = "ZDesigner ZD220-203dpi ZPL";
    const string ImpresoraDocumentos = "L3250 Series(Red)";
    static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PuenteZebra");
    static readonly object LogLock = new object();
    static readonly object PrintLock = new object();

    static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            lock (LogLock)
                File.AppendAllText(Path.Combine(LogDir, "log-SERVIDOR.txt"),
                    DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss") + "   " + msg + "\r\n", Encoding.UTF8);
        }
        catch { }
        Console.WriteLine(msg);
    }

    static void Main(string[] args)
    {
        Log("---- sesión iniciada " + DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss") + " ----");
        Log("PuenteZebra v" + Version + " (SERVIDOR) iniciado");
        new Thread(() => Escuchar(9100, "etiqueta")).Start();
        new Thread(() => Escuchar(9101, "documento")).Start();
        new Thread(TunelQz).Start();
        Log("Escuchando en los puertos 9100 (etiquetas), 9101 (documentos) y 9181 (QZ Tray) — listo para la red");
        Thread.Sleep(Timeout.Infinite);
    }

    static void Escuchar(int puerto, string tipo)
    {
        var listener = new TcpListener(IPAddress.Any, puerto);
        listener.Start();
        while (true)
        {
            TcpClient cliente = listener.AcceptTcpClient();
            new Thread(() => Atender(cliente, puerto, tipo)).Start();
        }
    }

    static void Atender(TcpClient cliente, int puerto, string tipo)
    {
        string origen = ((IPEndPoint)cliente.Client.RemoteEndPoint).Address.ToString();
        try
        {
            cliente.ReceiveTimeout = 15000;
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[65536];
                NetworkStream ns = cliente.GetStream();
                int n;
                try { while ((n = ns.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n); }
                catch (IOException) { /* timeout: se procesa lo recibido */ }
                byte[] datos = ms.ToArray();
                if (datos.Length == 0)
                {
                    Log(origen + " probó la conexión (puerto " + puerto + ", OK)");
                    return;
                }
                lock (PrintLock)
                {
                    if (tipo == "etiqueta")
                    {
                        string ini = Encoding.ASCII.GetString(datos, 0, Math.Min(8, datos.Length));
                        if (ini.StartsWith("GET ") || ini.StartsWith("POST ") || ini.StartsWith("HEAD "))
                        {
                            Log("etiqueta descartada: es una petición HTTP");
                            return;
                        }
                        Log("etiqueta de " + origen + ": " + datos.Length + " bytes -> imprimiendo en '" +
                            ImpresoraEtiquetas + "' (puerto " + puerto + ")");
                        RawPrint(ImpresoraEtiquetas, datos);
                        Log("OK: etiqueta enviado a la impresora");
                    }
                    else
                    {
                        Log("documento de " + origen + ": " + datos.Length + " bytes -> imprimiendo en '" +
                            ImpresoraDocumentos + "' (puerto " + puerto + ")");
                        ImprimirDocumento(datos);
                        Log("OK: documento enviado a la impresora");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log("ERROR " + tipo + " de " + origen + ": " + ex.Message);
        }
        finally { try { cliente.Close(); } catch { } }
    }

    // ---------------- documentos ----------------
    static void ImprimirDocumento(byte[] datos)
    {
        if (datos.Length > 4 && datos[0] == '%' && datos[1] == 'P' && datos[2] == 'D' && datos[3] == 'F')
        {
            string pdf = Path.Combine(Path.GetTempPath(), "PuenteZebra-" + Guid.NewGuid().ToString("N") + ".pdf");
            File.WriteAllBytes(pdf, datos);
            string sumatra = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"SumatraPDF\SumatraPDF.exe");
            if (!File.Exists(sumatra)) throw new Exception("PDF recibido pero no se encontró SumatraPDF");
            var psi = new System.Diagnostics.ProcessStartInfo(sumatra,
                "-print-to \"" + ImpresoraDocumentos + "\" -silent \"" + pdf + "\"");
            psi.CreateNoWindow = true; psi.UseShellExecute = false;
            using (var p = System.Diagnostics.Process.Start(psi)) { p.WaitForExit(60000); }
            Log("documento PDF impreso vía SumatraPDF (" + datos.Length + " bytes)");
            return;
        }

        // Peticiones HTTP (sondeos de navegador/PowerShell) NO se imprimen:
        // el servidor viejo las sacaba como texto crudo en la hoja.
        string inicio = Encoding.ASCII.GetString(datos, 0, Math.Min(16, datos.Length));
        if (inicio.StartsWith("GET ") || inicio.StartsWith("POST ") || inicio.StartsWith("HEAD ") ||
            inicio.StartsWith("PUT ") || inicio.StartsWith("OPTIONS "))
        {
            Log("documento descartado: es una petición HTTP, no un trabajo de impresión");
            return;
        }

        List<Bitmap> paginas = DecodificarEscpr(datos);
        if (paginas.Count == 0)
        {
            // Texto plano: imprimir como texto por el controlador, nunca crudo.
            string texto = Encoding.UTF8.GetString(datos);
            bool imprimible = true;
            foreach (char c in texto)
                if (c < 9 || (c > 13 && c < 32)) { imprimible = false; break; }
            if (!imprimible)
            {
                Log("documento descartado: formato no reconocido (" + datos.Length + " bytes)");
                return;
            }
            using (var doc = new PrintDocument())
            {
                doc.PrinterSettings.PrinterName = ImpresoraDocumentos;
                doc.DefaultPageSettings.PaperSize = new PaperSize("Letter", 850, 1100);
                doc.PrintPage += (s, e) =>
                {
                    using (var f = new Font("Consolas", 11))
                        e.Graphics.DrawString(texto, f, Brushes.Black,
                            new RectangleF(50, 50, 750, 1000));
                    e.HasMorePages = false;
                };
                doc.Print();
            }
            Log("documento de texto plano impreso por controlador Windows");
            return;
        }
        foreach (Bitmap pagina in paginas)
        {
            using (pagina) ImprimirBitmapCarta(pagina);
        }
        Log("documento ESC/P-R decodificado: " + paginas.Count + " página(s) impresas por controlador Windows");
    }

    static void ImprimirBitmapCarta(Bitmap bmp)
    {
        using (var doc = new PrintDocument())
        {
            doc.PrinterSettings.PrinterName = ImpresoraDocumentos;
            doc.DefaultPageSettings.PaperSize = new PaperSize("Letter", 850, 1100);
            doc.DefaultPageSettings.Landscape = false;
            doc.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
            doc.OriginAtMargins = false;
            doc.PrintPage += (s, e) =>
            {
                // Carta 8.5x11. La trama ya es el área imprimible (2976x3876,
                // margen 3 mm): se dibuja DENTRO del área imprimible real del
                // controlador, ajustada sin recorte y respetando aspecto.
                // Antes se estiraba a 850x1100 completos y el controlador
                // recortaba derecha/abajo.
                RectangleF area = e.PageSettings.PrintableArea; // centésimas de pulgada
                float escala = Math.Min(area.Width / bmp.Width, area.Height / bmp.Height);
                float w = bmp.Width * escala, h = bmp.Height * escala;
                float x = area.X + (area.Width - w) / 2f;
                float y = area.Y + (area.Height - h) / 2f;
                e.Graphics.DrawImage(bmp, new RectangleF(x, y, w, h));
                e.HasMorePages = false;
            };
            doc.Print();
        }
    }

    // Decodifica las líneas dsnd de ESC/P-R a bitmaps RGB a color.
    // Formato: ESC 'd' <len LE32 = 7+n> "dsnd" x(BE16) y(BE16) comp(1) n(BE16) datos
    // RLE sobre tripletas RGB: control >= 0x80 -> repite (0xFF-control+2) veces
    // la tripleta siguiente; control < 0x80 -> (control+1) tripletas literales.
    static List<Bitmap> DecodificarEscpr(byte[] d)
    {
        var paginas = new List<Bitmap>();
        const int Ancho = 2976, Alto = 3876; // área imprimible carta 360 dpi
        Bitmap actual = null;
        BitmapData bits = null;
        int stride = 0;
        Action abrir = () =>
        {
            actual = new Bitmap(Ancho, Alto, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(actual)) g.Clear(Color.White);
            bits = actual.LockBits(new Rectangle(0, 0, Ancho, Alto),
                ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            stride = bits.Stride;
        };
        Action cerrar = () =>
        {
            if (actual == null) return;
            actual.UnlockBits(bits); bits = null;
            paginas.Add(actual); actual = null;
        };

        for (int i = 0; i + 16 < d.Length; i++)
        {
            if (d[i] != 0x1B) continue;
            // fin de página: ESC p .... "endp"
            if (d[i + 1] == (byte)'p' && i + 10 < d.Length &&
                d[i + 6] == 'e' && d[i + 7] == 'n' && d[i + 8] == 'd' && d[i + 9] == 'p')
            {
                cerrar();
                continue;
            }
            if (d[i + 1] != (byte)'d') continue;
            if (!(d[i + 6] == 'd' && d[i + 7] == 's' && d[i + 8] == 'n' && d[i + 9] == 'd')) continue;
            int x = (d[i + 10] << 8) | d[i + 11];
            int y = (d[i + 12] << 8) | d[i + 13];
            int comp = d[i + 14];
            int n = (d[i + 15] << 8) | d[i + 16];
            int ini = i + 17;
            if (ini + n > d.Length) break;
            if (actual == null) abrir();
            if (y < Alto)
            {
                int px = x;
                if (comp == 1)
                {
                    int j = ini, fin = ini + n;
                    while (j < fin && px < Ancho)
                    {
                        int ctrl = d[j++];
                        if (ctrl >= 0x80)
                        {
                            int rep = 0xFF - ctrl + 2;
                            if (j + 2 >= fin) break;
                            byte r = d[j], g = d[j + 1], b = d[j + 2]; j += 3;
                            for (int k = 0; k < rep && px < Ancho; k++, px++)
                                PonerPixel(bits, stride, px, y, r, g, b);
                        }
                        else
                        {
                            int rep = ctrl + 1;
                            for (int k = 0; k < rep && px < Ancho && j + 2 < fin; k++, px++)
                            {
                                PonerPixel(bits, stride, px, y, d[j], d[j + 1], d[j + 2]);
                                j += 3;
                            }
                        }
                    }
                }
                else
                {
                    int j = ini, fin = ini + n;
                    while (j + 2 < fin && px < Ancho)
                    {
                        PonerPixel(bits, stride, px, y, d[j], d[j + 1], d[j + 2]);
                        j += 3; px++;
                    }
                }
            }
            i = ini + n - 1;
        }
        cerrar();
        return paginas;
    }

    static void PonerPixel(BitmapData bits, int stride, int x, int y, byte r, byte g, byte b)
    {
        IntPtr fila = bits.Scan0 + y * stride + x * 3;
        Marshal.WriteByte(fila, 0, b);
        Marshal.WriteByte(fila, 1, g);
        Marshal.WriteByte(fila, 2, r);
    }

    // ---------------- RAW spooler (etiquetas) ----------------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DOC_INFO_1 { public string pDocName; public string pOutputFile; public string pDataType; }
    [DllImport("winspool.Drv", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool OpenPrinter(string name, out IntPtr handle, IntPtr defaults);
    [DllImport("winspool.Drv", SetLastError = true)] static extern bool ClosePrinter(IntPtr handle);
    [DllImport("winspool.Drv", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool StartDocPrinter(IntPtr handle, int level, ref DOC_INFO_1 doc);
    [DllImport("winspool.Drv", SetLastError = true)] static extern bool EndDocPrinter(IntPtr handle);
    [DllImport("winspool.Drv", SetLastError = true)] static extern bool StartPagePrinter(IntPtr handle);
    [DllImport("winspool.Drv", SetLastError = true)] static extern bool EndPagePrinter(IntPtr handle);
    [DllImport("winspool.Drv", SetLastError = true)]
    static extern bool WritePrinter(IntPtr handle, byte[] buf, int count, out int written);

    static void RawPrint(string impresora, byte[] datos)
    {
        IntPtr h;
        if (!OpenPrinter(impresora, out h, IntPtr.Zero))
            throw new Exception("No se pudo abrir la impresora '" + impresora + "' (error " +
                Marshal.GetLastWin32Error() + ")");
        try
        {
            var doc = new DOC_INFO_1 { pDocName = "PuenteZebra", pDataType = "RAW" };
            if (!StartDocPrinter(h, 1, ref doc))
                throw new Exception("StartDocPrinter falló (error " + Marshal.GetLastWin32Error() + ")");
            try
            {
                StartPagePrinter(h);
                int written;
                if (!WritePrinter(h, datos, datos.Length, out written) || written != datos.Length)
                    throw new Exception("WritePrinter escribió " + written + " de " + datos.Length);
                EndPagePrinter(h);
            }
            finally { EndDocPrinter(h); }
        }
        finally { ClosePrinter(h); }
    }

    // ---------------- túnel QZ Tray ----------------
    static void TunelQz()
    {
        var listener = new TcpListener(IPAddress.Any, 9181);
        listener.Start();
        while (true)
        {
            TcpClient cliente = listener.AcceptTcpClient();
            new Thread(() =>
            {
                try
                {
                    using (var destino = new TcpClient())
                    {
                        destino.Connect("127.0.0.1", 8181);
                        NetworkStream a = cliente.GetStream(), b = destino.GetStream();
                        var t = new Thread(() => Copiar(b, a)); t.Start();
                        Copiar(a, b);
                        t.Join(2000);
                    }
                }
                catch (Exception ex) { Log("QZ Tray: " + ex.Message); }
                finally { try { cliente.Close(); } catch { } }
            }).Start();
        }
    }

    static void Copiar(NetworkStream de, NetworkStream a)
    {
        try
        {
            byte[] buf = new byte[16384]; int n;
            while ((n = de.Read(buf, 0, buf.Length)) > 0) { a.Write(buf, 0, n); a.Flush(); }
        }
        catch { }
    }
}
