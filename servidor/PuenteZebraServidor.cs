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

// PuenteZebra SERVIDOR v2.2.0 (con icono en bandeja/panel)
// 9100 etiquetas ZPL -> spooler RAW a la Zebra.
// 9101 documentos ESC/P-R -> se DECODIFICA la trama a imagen y se imprime
//      por el controlador de Windows de la Epson. (Antes se mandaba el
//      ESC/P-R crudo por el spooler RAW al puerto EpsonNet y la impresora
//      no hacía nada; y con PCL salían símbolos.)
//      Si llega un PDF, se imprime con SumatraPDF si está disponible.
// 9181 túnel QZ Tray -> 127.0.0.1:8181.
class PuenteZebraServidor
{
    const string Version = "2.2.0";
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
        new Thread(TunelQz) { IsBackground = true }.Start();
        Log("Escuchando en los puertos 9100 (etiquetas), 9101 (documentos) y 9181 (QZ Tray) — listo para la red");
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
            "Etiquetas (9100) y documentos (9101) listos. Doble clic en el icono para abrir el panel.",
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
               " · 9181 QZ: " + (PuertoEscuchando(9181) ? "escuchando" : "NO escucha");
    }

    void ActualizarEstado()
    {
        if (lblEstado == null) return;
        lblEstado.Text =
            "PuenteZebra SERVIDOR v" + PuenteZebraServidor.VersionActual + "\r\n" +
            "IP de esta PC: " + IpsLocales() + "\r\n" +
            "Puerto 9100 (etiquetas):  " + (PuertoEscuchando(9100) ? "escuchando ✓" : "NO escucha ✗") + "\r\n" +
            "Puerto 9101 (documentos): " + (PuertoEscuchando(9101) ? "escuchando ✓" : "NO escucha ✗") + "\r\n" +
            "Puerto 9181 (QZ Tray):    " + (PuertoEscuchando(9181) ? "escuchando ✓" : "NO escucha ✗") + "\r\n" +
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
