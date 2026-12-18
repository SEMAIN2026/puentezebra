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
using System.Windows.Forms;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Security.Cryptography;

// PuenteZebra SERVIDOR v2.3.0 (tray + cliente web QZ en 9180)
// 9100 etiquetas ZPL -> spooler RAW a la Zebra.
// 9101 documentos ESC/P-R -> se DECODIFICA la trama a imagen y se imprime
//      por el controlador de Windows de la Epson. (Antes se mandaba el
//      ESC/P-R crudo por el spooler RAW al puerto EpsonNet y la impresora
//      no hacía nada; y con PCL salían símbolos.)
//      Si llega un PDF, se imprime con SumatraPDF si está disponible.
// 9181 túnel QZ Tray seguro -> 127.0.0.1:8181. 9182 túnel QZ inseguro -> 8182.
// 9180 página cliente web (sin exe): usa qz-tray.js contra 9182 en la LAN.
class PuenteZebraServidor
{
    const string Version = "2.3.0";
    const string ImpresoraEtiquetas = "ZDesigner ZD220-203dpi ZPL";
    const string ImpresoraDocumentos = "L3250 Series(Red)";
    static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PuenteZebra");
    static readonly object LogLock = new object();
    static readonly object PrintLock = new object();
    internal static event Action<string> NuevoLog;
    internal static string RutaLog { get { return Path.Combine(LogDir, "log-SERVIDOR.txt"); } }
    internal static string NombreEtiquetas { get { return ImpresoraEtiquetas; } }
    internal static string NombreDocumentos { get { return ImpresoraDocumentos; } }
    internal static string VersionActual { get { return Version; } }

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
        try { Console.WriteLine(msg); } catch { }
        try { var h = NuevoLog; if (h != null) h(DateTime.Now.ToString("HH:mm:ss") + "  " + msg); } catch { }
    }

    static Mutex instanciaUnica;

    [STAThread]
    static void Main(string[] args)
    {
        bool creada;
        instanciaUnica = new Mutex(true, "Local\\PuenteZebraServidor", out creada);
        if (!creada) return; // ya hay un servidor corriendo (con su tray)
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Log("---- sesión iniciada " + DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss") + " ----");
        Log("PuenteZebra v" + Version + " (SERVIDOR) iniciado");
        new Thread(() => Escuchar(9100, "etiqueta")) { IsBackground = true }.Start();
        new Thread(() => Escuchar(9101, "documento")) { IsBackground = true }.Start();
        new Thread(() => TunelQz(9181, 8181)) { IsBackground = true }.Start();
        new Thread(() => TunelQz(9182, 8182)) { IsBackground = true }.Start();
        new Thread(ServidorWeb) { IsBackground = true }.Start();
        Log("Escuchando 9100 etiquetas, 9101 documentos, 9180 cliente web, 9181/9182 QZ Tray — listo para la red");
        // Sin ventana al arrancar: solo icono en la bandeja del sistema.
        Application.Run(new TrayPuenteZebra());
    }

    static void Escuchar(int puerto, string tipo)
    {
        var listener = new TcpListener(IPAddress.Any, puerto);
        listener.Start();
        while (true)
        {
            TcpClient cliente = listener.AcceptTcpClient();
            new Thread(() => Atender(cliente, puerto, tipo)) { IsBackground = true }.Start();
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
    static void TunelQz(int puertoEscucha, int puertoQz)
    {
        var listener = new TcpListener(IPAddress.Any, puertoEscucha);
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
                        destino.Connect("127.0.0.1", puertoQz);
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


    // ---------------- cliente web QZ (9180) ----------------
    // Página para otra PC sin ejecutar exe sin firma: el navegador carga
    // qz-tray.js y habla con QZ Tray de ESTA PC por el túnel 9182->8182
    // (ws inseguro en LAN; el wss 8181 usa certificado solo para localhost).
    // Mensajes firmados SHA512 con certificado autofirmado SEMAIN; la clave
    // privada vive en C:\PuenteZebra\qz-private.pem y nunca se sirve.
    internal static readonly string CertificadoQz = @"-----BEGIN CERTIFICATE-----
MIIDhTCCAm2gAwIBAgIUSmmI9Lkba7E7vXqrQMy9ZZmcsjcwDQYJKoZIhvcNAQEL
BQAwUjELMAkGA1UEBhMCTVgxDzANBgNVBAoMBlNFTUFJTjEUMBIGA1UECwwLUHVl
bnRlWmVicmExHDAaBgNVBAMME1B1ZW50ZVplYnJhIENsaWVudGUwHhcNMjYxMjE4
MTczNjQzWhcNMzYxMjE1MTczNjQzWjBSMQswCQYDVQQGEwJNWDEPMA0GA1UECgwG
U0VNQUlOMRQwEgYDVQQLDAtQdWVudGVaZWJyYTEcMBoGA1UEAwwTUHVlbnRlWmVi
cmEgQ2xpZW50ZTCCASIwDQYJKoZIhvcNAQEBBQADggEPADCCAQoCggEBAI+FHwn9
NPzbM4ZD+7COAweAFW85wxMJW+n8ISt7RzUTa/x6XL7QvjTLIeaXgxGEyWuo+15h
ZKVvRlcXc7sXt+JKWYJlwAtoJI9aoB3GwYnlZa3FRzNRZaD5vr0v1suEOx3OvB8W
8r0y7FDbGczFvTu5CygELpsTeFywN9dDxu7cngGxbkE8tVvfVpUNsAbR36poBCmL
WKqaF5yyA6DKvSrURhKoHzNZDREd0ghE3RkDp+ew9Ie8ExV+ndhDOeLHFLvSfEJW
FJ470L481zCBMC/qBucqI8t44Ymv41DZKPZbAGxKjNvw7chRs1kW4+ZvzdUY/o+c
9TaBUGDgy1t4/5sCAwEAAaNTMFEwHQYDVR0OBBYEFEgx8Ez41sNllozAQ/BQrrUV
xXtJMB8GA1UdIwQYMBaAFEgx8Ez41sNllozAQ/BQrrUVxXtJMA8GA1UdEwEB/wQF
MAMBAf8wDQYJKoZIhvcNAQELBQADggEBAGPwR/FHlcR4lbfo3Gd/QNhwQ2lVcTZs
OASJAl4/N6DSEijKrjtoFNTVO/ZUUci2oCP3mEQB4BzpPRL5V7UkVUVL0rqOS14B
n6gw03cmmXojtQ5EoRyE1KTx3+jrLMVagMbZJcStmU4kfI5k764tl5hblgwUXgWP
Ym5DzOGasYcWjXv3uORW0deUusi7JdITj3/hwqrSX2Ea3tKdjw5oalL2Ma+9M77X
7SzEPzaRJyH3ywXj79eMphNUp/wH4dLEKS3DETvu15mny5SQGdoQJla6V93oThJg
dRsocqKMgl0/30XNd7e1oHZ9Ru8bj9gfEWeRevBxiZgIpfJku1yUHj8=
-----END CERTIFICATE-----";

    static void ServidorWeb()
    {
        var listener = new TcpListener(IPAddress.Any, 9180);
        listener.Start();
        while (true)
        {
            TcpClient cliente = listener.AcceptTcpClient();
            new Thread(() => AtenderWeb(cliente)) { IsBackground = true }.Start();
        }
    }

    static void AtenderWeb(TcpClient cliente)
    {
        string origen = ((IPEndPoint)cliente.Client.RemoteEndPoint).Address.ToString();
        try
        {
            cliente.ReceiveTimeout = 15000;
            NetworkStream ns = cliente.GetStream();
            var cab = new MemoryStream();
            byte[] buf = new byte[8192];
            int finCab = -1; int total = 0;
            while (finCab < 0 && total < 65536)
            {
                int n = ns.Read(buf, 0, buf.Length);
                if (n <= 0) return;
                cab.Write(buf, 0, n); total += n;
                string t = Encoding.ASCII.GetString(cab.ToArray());
                finCab = t.IndexOf("\r\n\r\n");
            }
            string todo = Encoding.ASCII.GetString(cab.ToArray());
            string[] lineas = todo.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] req = lineas[0].Split(' ');
            string metodo = req.Length > 0 ? req[0] : "GET";
            string ruta = req.Length > 1 ? req[1] : "/";
            int largo = 0;
            foreach (string l in lineas)
                if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(l.Substring(15).Trim(), out largo);
            byte[] cuerpo = new byte[0];
            if (largo > 0)
            {
                int ya = cab.ToArray().Length - (finCab + 4);
                var ms = new MemoryStream();
                if (ya > 0) ms.Write(cab.ToArray(), finCab + 4, ya);
                while (ms.Length < largo)
                {
                    int n = ns.Read(buf, 0, Math.Min(buf.Length, largo - (int)ms.Length));
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                }
                cuerpo = ms.ToArray();
            }
            string path = ruta.Split('?')[0];
            if (path == "/" || path == "/index.html")
            {
                Log("cliente web abierto desde " + origen);
                Responder(ns, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(PaginaCliente));
            }
            else if (path == "/qz-tray.js")
            {
                string js = @"C:\Program Files\QZ Tray\demo\js\qz-tray.js";
                if (File.Exists(js)) Responder(ns, "200 OK", "application/javascript", File.ReadAllBytes(js));
                else Responder(ns, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("qz-tray.js no encontrado en la PC servidor"));
            }
            else if (path == "/certificado.pem")
            {
                Responder(ns, "200 OK", "text/plain", Encoding.ASCII.GetBytes(CertificadoQz));
            }
            else if (path == "/firmar")
            {
                string q = ruta.Contains("?") ? ruta.Substring(ruta.IndexOf('?') + 1) : "";
                string datos = "";
                foreach (string par in q.Split('&'))
                    if (par.StartsWith("request=")) datos = Uri.UnescapeDataString(par.Substring(8).Replace("+", "%20"));
                Responder(ns, "200 OK", "text/plain", Encoding.ASCII.GetBytes(FirmarQz(datos)));
            }
            else if (path == "/imprimir-zpl" && metodo == "POST")
            {
                if (cuerpo.Length == 0) { Responder(ns, "400 Bad Request", "text/plain", Encoding.UTF8.GetBytes("Sin ZPL")); return; }
                lock (PrintLock) RawPrint(ImpresoraEtiquetas, cuerpo);
                Log("etiqueta web directa (sin QZ) de " + origen + ": " + cuerpo.Length + " bytes");
                Responder(ns, "200 OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("OK etiqueta enviada a " + ImpresoraEtiquetas));
            }
            else Responder(ns, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("No encontrado"));
        }
        catch (Exception ex) { Log("cliente web ERROR " + origen + ": " + ex.Message); try { Responder(cliente.GetStream(), "500 Internal Server Error", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message)); } catch { } }
        finally { try { cliente.Close(); } catch { } }
    }

    static void Responder(NetworkStream ns, string estado, string tipo, byte[] datos)
    {
        string h = "HTTP/1.1 " + estado + "\r\nContent-Type: " + tipo +
            "\r\nContent-Length: " + datos.Length + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        byte[] hb = Encoding.ASCII.GetBytes(h);
        ns.Write(hb, 0, hb.Length); ns.Write(datos, 0, datos.Length); ns.Flush();
    }

    static string FirmarQz(string datos)
    {
        string rutaClave = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "qz-private.pem");
        string pem = File.ReadAllText(rutaClave);
        string b64 = pem.Replace("-----BEGIN PRIVATE KEY-----", "").Replace("-----END PRIVATE KEY-----", "")
                        .Replace("-----BEGIN RSA PRIVATE KEY-----", "").Replace("-----END RSA PRIVATE KEY-----", "")
                        .Replace("\r", "").Replace("\n", "").Trim();
        byte[] der = Convert.FromBase64String(b64);
        using (var rsa = new RSACryptoServiceProvider())
        {
            rsa.ImportParameters(LeerClaveRsa(der));
            byte[] firma = rsa.SignData(Encoding.UTF8.GetBytes(datos), CryptoConfig.MapNameToOID("SHA512"));
            return Convert.ToBase64String(firma);
        }
    }

    // Lee PKCS#8 o PKCS#1 DER -> RSAParameters (sin dependencias externas).
    static RSAParameters LeerClaveRsa(byte[] der)
    {
        int pos = 0;
        Func<byte[], int, int[]> leerTlv = null;
        leerTlv = (d, p) =>
        {
            int tag = d[p++]; int len = d[p++];
            if ((len & 0x80) != 0) { int nb = len & 0x7F; len = 0; for (int i = 0; i < nb; i++) len = (len << 8) | d[p++]; }
            return new[] { tag, p, len, p + len };
        };
        var seq = leerTlv(der, pos); pos = seq[1];
        var primero = leerTlv(der, pos);
        int iniPkcs1;
        if (primero[0] == 0x02 && leerTlv(der, primero[3])[0] == 0x30)
        { // PKCS#8: version, algId seq, octet string con PKCS#1
            var alg = leerTlv(der, primero[3]);
            var oct = leerTlv(der, alg[3]);
            iniPkcs1 = oct[1];
        }
        else iniPkcs1 = 0;
        var s1 = leerTlv(der, iniPkcs1); int p2 = s1[1];
        var enteros = new List<byte[]>();
        for (int i = 0; i < 9; i++)
        {
            var t = leerTlv(der, p2); p2 = t[3];
            byte[] v = new byte[t[2]]; Array.Copy(der, t[1], v, 0, t[2]);
            int ini = 0; while (ini < v.Length - 1 && v[ini] == 0) ini++;
            byte[] limpio = new byte[v.Length - ini]; Array.Copy(v, ini, limpio, 0, limpio.Length);
            enteros.Add(limpio);
        }
        return new RSAParameters
        {
            Modulus = enteros[1], Exponent = enteros[2], D = enteros[3],
            P = enteros[4], Q = enteros[5], DP = enteros[6], DQ = enteros[7], InverseQ = enteros[8]
        };
    }

    static readonly string PaginaCliente = @"<!DOCTYPE html><html lang='es'><head><meta charset='utf-8'>
<meta name='viewport' content='width=device-width,initial-scale=1'>
<title>PuenteZebra — Cliente etiquetas QZ Tray</title>
<style>body{font-family:Segoe UI,Arial,sans-serif;margin:24px;max-width:860px}h1{font-size:22px}
button{padding:10px 16px;margin:4px 4px 4px 0;font-size:15px;cursor:pointer}
select,textarea{width:100%;font-size:15px;margin:6px 0}textarea{height:190px;font-family:Consolas,monospace}
#estado{background:#eef4fb;border:1px solid #b9d2ee;padding:10px;white-space:pre-wrap}
.ok{color:#137333}.err{color:#b3261e}label{font-weight:600}</style></head><body>
<h1>PuenteZebra — etiquetas por QZ Tray</h1>
<p>Esta página no instala nada. Se conecta al QZ Tray de la computadora servidor
(<span id='host'></span>) y manda la etiqueta a su impresora Zebra.</p>
<div id='estado'>Sin conectar.</div>
<p><button id='btnConectar'>1. Conectar con QZ Tray</button>
<button id='btnImpresoras'>2. Buscar impresoras</button></p>
<label>Impresora</label><select id='impresora'></select>
<label>ZPL de la etiqueta (pega aquí o sube archivo .zpl/.txt)</label>
<textarea id='zpl'>^XA
^FO40,40^A0N,40,40^FDPRUEBA PUENTEZEBRA QZ^FS
^FO40,100^A0N,30,30^FDCliente web sin instalar^FS
^XZ</textarea>
<p><input type='file' id='archivo' accept='.zpl,.txt,.prn'>
Copias <input type='number' id='copias' value='1' min='1' max='99' style='width:60px'></p>
<p><button id='btnImprimir'><b>3. Imprimir etiqueta por QZ Tray</b></button>
<button id='btnDirecto'>Imprimir directo sin QZ (respaldo)</button></p>
<p>Si QZ Tray pide permiso en la computadora servidor, acepta y marca
<b>«Remember this decision» / recordar esta decisión</b>.</p>
<script src='/qz-tray.js'></script>
<script>
var host=location.hostname; document.getElementById('host').textContent=host;
var est=document.getElementById('estado');
function log(m,cls){est.textContent=m;est.className=cls||'';}
qz.security.setSignatureAlgorithm('SHA512');
qz.security.setCertificatePromise(function(resolve,reject){
  fetch('/certificado.pem',{cache:'no-store'}).then(function(r){return r.text();}).then(resolve).catch(reject);});
qz.security.setSignaturePromise(function(toSign){return function(resolve,reject){
  fetch('/firmar?request='+encodeURIComponent(toSign),{cache:'no-store'})
  .then(function(r){return r.text();}).then(resolve).catch(reject);};});
function conectar(){
  if(qz.websocket.isActive()){log('Ya conectado a QZ Tray.','ok');return Promise.resolve();}
  log('Conectando a QZ Tray en '+host+':9182 ...');
  return qz.websocket.connect({host:[host],usingSecure:false,port:{insecure:[9182],secure:[9181]},retries:2,delay:1})
   .then(function(){log('Conectado a QZ Tray del servidor. Ahora busca impresoras.','ok');})
   .catch(function(e){log('No se pudo conectar a QZ Tray: '+e+'\nRevisa que la PC servidor esté encendida y PuenteZebra/QZ Tray corriendo. Puedes usar el botón de respaldo directo.','err');throw e;});}
function buscar(){
  return conectar().then(function(){return qz.printers.find();}).then(function(lista){
    var sel=document.getElementById('impresora'); sel.innerHTML='';
    lista.forEach(function(nombre){var o=document.createElement('option');o.value=nombre;o.textContent=nombre;sel.appendChild(o);});
    for(var i=0;i<sel.options.length;i++){if(sel.options[i].value.indexOf('ZDesigner')>=0){sel.selectedIndex=i;break;}}
    log('Impresoras encontradas: '+lista.length+'. Elegida: '+sel.value,'ok');
  }).catch(function(e){log('Error buscando impresoras: '+e,'err');});}
document.getElementById('btnConectar').onclick=function(){conectar();};
document.getElementById('btnImpresoras').onclick=function(){buscar();};
document.getElementById('archivo').onchange=function(ev){
  var f=ev.target.files[0]; if(!f)return;
  f.text().then(function(t){document.getElementById('zpl').value=t;log('Archivo cargado: '+f.name);});};
document.getElementById('btnImprimir').onclick=function(){
  var impresora=document.getElementById('impresora').value;
  var zpl=document.getElementById('zpl').value;
  var copias=parseInt(document.getElementById('copias').value||'1',10);
  if(!impresora){buscar().then(function(){log('Elige impresora y vuelve a imprimir.');});return;}
  conectar().then(function(){
    var config=qz.configs.create(impresora,{copies:copias});
    return qz.print(config,[{type:'raw',format:'plain',data:zpl}]);
  }).then(function(){log('Etiqueta enviada por QZ Tray a '+impresora+'. Revisa la Zebra.','ok');})
  .catch(function(e){log('Error imprimiendo por QZ: '+e,'err');});};
document.getElementById('btnDirecto').onclick=function(){
  fetch('/imprimir-zpl',{method:'POST',body:document.getElementById('zpl').value})
  .then(function(r){return r.text();}).then(function(t){log(t,'ok');})
  .catch(function(e){log('Error directo: '+e,'err');});};
buscar();
</script></body></html>";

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

// ---------------- bandeja del sistema (tray) + panel ----------------
class TrayPuenteZebra : ApplicationContext
{
    readonly NotifyIcon icono;
    Form panel;
    TextBox txtLog;
    Label lblEstado;
    bool saliendo;

    public TrayPuenteZebra()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir panel", null, (s, e) => AbrirPanel());
        menu.Items.Add("Estado de puertos e impresoras", null, (s, e) =>
        {
            AbrirPanel();
            icono.ShowBalloonTip(4000, "PuenteZebra", ResumenEstado(), ToolTipIcon.Info);
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Reiniciar servidor", null, (s, e) => Reiniciar());
        menu.Items.Add("Salir", null, (s, e) => Salir());

        icono = new NotifyIcon
        {
            Icon = CrearIcono(),
            Text = "PuenteZebra v" + PuenteZebraServidor.VersionActual + " — etiquetas 9100 · documentos 9101",
            Visible = true,
            ContextMenuStrip = menu
        };
        icono.DoubleClick += (s, e) => AbrirPanel();
        PuenteZebraServidor.NuevoLog += linea =>
        {
            try
            {
                if (panel != null && panel.IsHandleCreated && !panel.IsDisposed)
                    panel.BeginInvoke(new Action(() =>
                    {
                        if (txtLog != null && !txtLog.IsDisposed)
                        {
                            txtLog.AppendText(linea + "\r\n");
                            if (txtLog.TextLength > 60000)
                                txtLog.Text = txtLog.Text.Substring(txtLog.TextLength - 40000);
                            txtLog.SelectionStart = txtLog.TextLength;
                            txtLog.ScrollToCaret();
                        }
                    }));
            }
            catch { }
        };
        icono.ShowBalloonTip(3000, "PuenteZebra activo",
            "Etiquetas, documentos y cliente web (9180) listos. Doble clic en el icono para abrir el panel.",
            ToolTipIcon.Info);
    }

    static Icon CrearIcono()
    {
        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            using (var brocha = new SolidBrush(Color.FromArgb(21, 101, 192)))
                g.FillEllipse(brocha, 1, 1, 30, 30);
            using (var f = new Font("Arial", 11, FontStyle.Bold))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("PZ", f, Brushes.White, new RectangleF(0, 0, 32, 32), sf);
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    static bool PuertoEscuchando(int puerto)
    {
        try
        {
            foreach (var ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                if (ep.Port == puerto) return true;
        }
        catch { }
        return false;
    }

    static bool ImpresoraInstalada(string nombre)
    {
        try
        {
            foreach (string p in PrinterSettings.InstalledPrinters)
                if (string.Equals(p, nombre, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { }
        return false;
    }

    static string IpsLocales()
    {
        var ips = new List<string>();
        try
        {
            foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()))
                if (ip.AddressFamily == AddressFamily.InterNetwork) ips.Add(ip.ToString());
        }
        catch { }
        return ips.Count > 0 ? string.Join(", ", ips.ToArray()) : "(sin IP)";
    }

    string ResumenEstado()
    {
        return "9100 etiquetas: " + (PuertoEscuchando(9100) ? "escuchando" : "NO escucha") +
               " · 9101 documentos: " + (PuertoEscuchando(9101) ? "escuchando" : "NO escucha") +
               " · 9180 web: " + (PuertoEscuchando(9180) ? "escuchando" : "NO escucha") + " · 9181/9182 QZ: " + (PuertoEscuchando(9181) && PuertoEscuchando(9182) ? "escuchando" : "NO escucha");
    }

    void ActualizarEstado()
    {
        if (lblEstado == null) return;
        lblEstado.Text =
            "PuenteZebra SERVIDOR v" + PuenteZebraServidor.VersionActual + "\r\n" +
            "IP de esta PC: " + IpsLocales() + "\r\n" +
            "Puerto 9100 (etiquetas):  " + (PuertoEscuchando(9100) ? "escuchando ✓" : "NO escucha ✗") + "\r\n" +
            "Puerto 9101 (documentos): " + (PuertoEscuchando(9101) ? "escuchando ✓" : "NO escucha ✗") + "\r\n" +
            "Puerto 9180 (cliente web): " + (PuertoEscuchando(9180) ? "escuchando ✓" : "NO escucha ✗") + "\r\n" +
            "Puertos 9181/9182 (QZ):   " + (PuertoEscuchando(9181) && PuertoEscuchando(9182) ? "escuchando ✓" : "NO escucha ✗") + "\r\n" +
            "Etiquetas:  " + PuenteZebraServidor.NombreEtiquetas +
                (ImpresoraInstalada(PuenteZebraServidor.NombreEtiquetas) ? "  ✓" : "  (no encontrada ✗)") + "\r\n" +
            "Documentos: " + PuenteZebraServidor.NombreDocumentos +
                (ImpresoraInstalada(PuenteZebraServidor.NombreDocumentos) ? "  ✓" : "  (no encontrada ✗)");
    }

    void AbrirPanel()
    {
        if (panel == null || panel.IsDisposed)
        {
            panel = new Form
            {
                Text = "PuenteZebra — panel del servidor",
                Width = 760,
                Height = 560,
                StartPosition = FormStartPosition.CenterScreen,
                Icon = CrearIcono()
            };
            lblEstado = new Label { Left = 14, Top = 12, Width = 720, Height = 130, Font = new Font("Consolas", 10) };
            txtLog = new TextBox
            {
                Left = 14, Top = 150, Width = 720, Height = 300,
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom
            };
            var btnActualizar = new Button { Text = "Actualizar estado", Left = 14, Top = 462, Width = 160, Height = 34 };
            btnActualizar.Click += (s, e) => { ActualizarEstado(); CargarLog(); };
            var btnReiniciar = new Button { Text = "Reiniciar servidor", Left = 186, Top = 462, Width = 160, Height = 34 };
            btnReiniciar.Click += (s, e) => Reiniciar();
            var btnCerrar = new Button { Text = "Cerrar panel", Left = 358, Top = 462, Width = 140, Height = 34 };
            btnCerrar.Click += (s, e) => panel.Hide();
            var nota = new Label
            {
                Left = 14, Top = 502, Width = 720,
                Text = "Cerrar el panel NO apaga el servidor: sigue en la bandeja. Para apagarlo: clic derecho en el icono → Salir."
            };
            panel.Controls.Add(lblEstado);
            panel.Controls.Add(txtLog);
            panel.Controls.Add(btnActualizar);
            panel.Controls.Add(btnReiniciar);
            panel.Controls.Add(btnCerrar);
            panel.Controls.Add(nota);
            panel.FormClosing += (s, e) =>
            {
                if (!saliendo) { e.Cancel = true; panel.Hide(); }
            };
            var timer = new System.Windows.Forms.Timer { Interval = 5000 };
            timer.Tick += (s, e) => { if (panel.Visible) ActualizarEstado(); };
            timer.Start();
        }
        ActualizarEstado();
        CargarLog();
        panel.Show();
        if (panel.WindowState == FormWindowState.Minimized) panel.WindowState = FormWindowState.Normal;
        panel.Activate();
        panel.BringToFront();
    }

    void CargarLog()
    {
        try
        {
            string ruta = PuenteZebraServidor.RutaLog;
            if (!File.Exists(ruta)) { txtLog.Text = "(sin registro todavía)"; return; }
            string[] lineas;
            using (var fs = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                lineas = sr.ReadToEnd().Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            int desde = Math.Max(0, lineas.Length - 200);
            txtLog.Text = string.Join("\r\n", lineas, desde, lineas.Length - desde);
            txtLog.SelectionStart = txtLog.TextLength;
            txtLog.ScrollToCaret();
        }
        catch (Exception ex) { txtLog.Text = "No se pudo leer el registro: " + ex.Message; }
    }

    void Reiniciar()
    {
        try
        {
            string exe = Application.ExecutablePath;
            // Espera a que este proceso salga (libera puertos y mutex) y relanza minimizado a tray.
            Process.Start(new ProcessStartInfo("cmd.exe",
                "/c timeout /t 2 /nobreak >nul & start \"\" \"" + exe + "\" -minimizado")
            { CreateNoWindow = true, UseShellExecute = false });
        }
        catch { }
        Salir();
    }

    void Salir()
    {
        saliendo = true;
        try { icono.Visible = false; icono.Dispose(); } catch { }
        Application.Exit();
        Environment.Exit(0);
    }
}
