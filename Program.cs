using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace A11yCapture;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var mutex = new System.Threading.Mutex(true, "Local\\A11yCapture", out bool first);
        if (!first) { MessageBox.Show("A11y Capture ya está abierto. Busca su icono junto al reloj."); return; }
        Application.Run(new CaptureApp());
    }
}

internal sealed class Settings
{
    public string Destination { get; set; } = "";
    public DriveFolder? Folder { get; set; }
    public bool CopyClipboard { get; set; } = true;
}

internal sealed record Job(string destination, string capture_id, DriveFolder? folder = null, string driveId = "", string webLink = "");
internal sealed record HistoryItem(string Id, string State, string Folder, string Link, string Destination);
internal sealed record SyncResult(int Copied, int Pending, string Error);

internal static class Store
{
    public static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "A11yCapture");
    public static readonly string Captures = Path.Combine(Root, "captures");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static string SettingsPath => Path.Combine(Root, "settings.json");

    public static Settings Load()
    {
        Directory.CreateDirectory(Captures);
        try { return Read<Settings>(SettingsPath); }
        catch { return new Settings(); }
    }

    public static T Read<T>(string path) where T : class =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? throw new IOException("JSON vacío: " + path);

    static void WriteJson<T>(string path, T value)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static void Save(Settings settings) => WriteJson(SettingsPath, settings);

    public static string Capture(Bitmap image, Settings settings)
    {
        if (settings.Folder == null) throw new IOException("Valida una carpeta de Drive.");
        Directory.CreateDirectory(Captures);
        var now = DateTimeOffset.UtcNow;
        var id = $"capture_{now:yyyyMMdd_HHmmss_fff}Z_{Guid.NewGuid():N}";
        var folder = Path.Combine(Captures, id);
        Directory.CreateDirectory(folder);
        var png = Path.Combine(folder, id + ".png");
        image.Save(png, ImageFormat.Png);
        WriteJson(Path.Combine(folder, "pending.json"), new Job(settings.Destination, id, settings.Folder));
        return id;
    }

    public static async Task<SyncResult> Sync()
    {
        Directory.CreateDirectory(Captures);
        int copied = 0, pending = 0;
        string error = "";
        foreach (var folder in Directory.EnumerateDirectories(Captures))
        {
            var marker = Path.Combine(folder, "pending.json");
            if (!File.Exists(marker)) continue;
            try
            {
                var job = Read<Job>(marker);
                if (job.capture_id != Path.GetFileName(folder)) throw new IOException("Identificador inconsistente.");
                if (job.folder == null) throw new IOException("Captura de la versión anterior: original local, requiere gestión manual.");
                if (Drive.Session?.AccountId != job.folder.AccountId) throw new IOException("Hay capturas de otra cuenta o sin sesión.");
                if (job.driveId.Length == 0)
                {
                    job = job with { driveId = await Drive.GenerateId(job.folder) };
                    WriteJson(marker, job);
                }
                var png = Path.Combine(folder, job.capture_id + ".png");
                var result = await Drive.Upload(png, job.folder, job.driveId);
                WriteJson(Path.Combine(folder, "copied.json"), job with { webLink = result.Link });
                File.Delete(marker);
                copied++;
            }
            catch (Exception ex) { pending++; error = ex.Message; }
        }
        return new SyncResult(copied, pending, error);
    }

    public static List<HistoryItem> History()
    {
        Directory.CreateDirectory(Captures);
        var result = new List<HistoryItem>();
        foreach (var folder in Directory.EnumerateDirectories(Captures))
        {
            var id = Path.GetFileName(folder);
            try
            {
                if (!File.Exists(Path.Combine(folder, id + ".png"))) throw new IOException("PNG no disponible.");
                var copied = Path.Combine(folder, "copied.json");
                var pending = Path.Combine(folder, "pending.json");
                var job = File.Exists(copied) ? Read<Job>(copied) : File.Exists(pending) ? Read<Job>(pending) : null;
                var state = !string.IsNullOrEmpty(job?.webLink) ? "Subido a Drive" :
                    File.Exists(pending) ? "Pendiente" : "Solo local / versión anterior";
                result.Add(new HistoryItem(id, state, folder, job?.webLink ?? "", job?.folder?.Name ?? ""));
            }
            catch { result.Add(new HistoryItem(id, "Incompleto (local)", folder, "", "")); }
        }
        return result.OrderByDescending(x => Directory.GetCreationTimeUtc(x.Folder)).ToList();
    }
}

internal sealed class RegionPicker : Form
{
    readonly Bitmap screenshot;
    readonly Bitmap shaded;
    Point start, current;
    bool dragging;
    public Rectangle Selection { get; private set; }

    public RegionPicker(Bitmap screenshot, Rectangle bounds)
    {
        this.screenshot = screenshot;
        shaded = new Bitmap(screenshot);
        using (var g = Graphics.FromImage(shaded))
        using (var brush = new SolidBrush(Color.FromArgb(145, 0, 0, 0)))
            g.FillRectangle(brush, 0, 0, shaded.Width, shaded.Height);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        Cursor = Cursors.Cross;
        KeyPreview = true;
        Shown += (_, _) => { Bounds = bounds; Activate(); Focus(); };
    }

    Point Clamp(Point p) => new(Math.Clamp(p.X, 0, screenshot.Width), Math.Clamp(p.Y, 0, screenshot.Height));
    Rectangle Selected() => Rectangle.FromLTRB(Math.Min(start.X, current.X), Math.Min(start.Y, current.Y),
        Math.Max(start.X, current.X), Math.Max(start.Y, current.Y));

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImageUnscaled(shaded, 0, 0);
        if (dragging)
        {
            var r = Selected();
            if (r.Width > 0 && r.Height > 0)
            {
                e.Graphics.DrawImage(screenshot, r, r, GraphicsUnit.Pixel);
                using var pen = new Pen(Color.FromArgb(0, 190, 255), 2);
                e.Graphics.DrawRectangle(pen, r.X, r.Y, Math.Max(0, r.Width - 1), Math.Max(0, r.Height - 1));
                var size = $"{r.Width} × {r.Height} px";
                TextRenderer.DrawText(e.Graphics, size, Font,
                    new Point(r.X + 5, Math.Max(0, r.Y - 24)), Color.White, Color.FromArgb(22, 32, 46));
            }
        }
        else
        {
            const string hint = "Arrastra para seleccionar una región   •   Esc para cancelar";
            var measured = TextRenderer.MeasureText(hint, Font);
            TextRenderer.DrawText(e.Graphics, hint, Font,
                new Point(Math.Max(10, (ClientSize.Width - measured.Width) / 2), 24),
                Color.White, Color.FromArgb(22, 32, 46));
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        start = current = Clamp(e.Location);
        dragging = true;
        Capture = true;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!dragging) return;
        current = Clamp(e.Location);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!dragging || e.Button != MouseButtons.Left) return;
        current = Clamp(e.Location);
        Selection = Selected();
        dragging = false;
        Capture = false;
        if (Selection.Width < 2 || Selection.Height < 2) { Invalidate(); return; }
        DialogResult = DialogResult.OK;
        Close();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) shaded.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class CaptureApp : Form
{
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    const int HotkeyId = 501;
    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_NOREPEAT = 0x4000;
    readonly Settings settings;
    readonly TextBox destination = new() { Dock = DockStyle.Fill, AccessibleName = "Enlace de carpeta de Google Drive" };
    readonly Label accountLabel = new() { AutoSize = true, Text = "Sin sesión" };
    readonly Label folderLabel = new() { AutoSize = true, Text = "Sin carpeta validada" };
    DriveFolder? activeFolder;
    bool authenticating;
    readonly CheckBox clipboard = new() { Text = "Copiar captura al portapapeles", AutoSize = true };
    readonly CheckBox delay = new() { Text = "Esperar 3 segundos", AutoSize = true };
    readonly Label status = new() { AutoSize = false, Dock = DockStyle.Fill, Text = "Selecciona una carpeta de Drive.", ForeColor = Color.FromArgb(28, 68, 105) };
    readonly Label shortcut = new() { AutoSize = true, Text = "Atajo: Ctrl + Alt + S" };
    readonly ListView history = new() { View = View.Details, FullRowSelect = true, MultiSelect = false, Dock = DockStyle.Fill, AccessibleName = "Historial de capturas" };
    readonly NotifyIcon tray;
    readonly System.Windows.Forms.Timer retry = new() { Interval = 20000 };
    bool busy, syncing, registered, exiting;

    public CaptureApp()
    {
        settings = Store.Load();
        Drive.Restore();
        activeFolder = settings.Folder?.AccountId == Drive.Session?.AccountId ? settings.Folder : null;
        Text = "A11y Capture · Evidence collector";
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(243, 246, 251);
        MinimumSize = new Size(760, 490);
        Size = new Size(960, 600);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = SystemIcons.Application;
        destination.Text = settings.Folder?.Link ?? "";
        clipboard.Checked = settings.CopyClipboard;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22), ColumnCount = 2, RowCount = 9 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 148));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 9; i++)
            layout.RowStyles.Add(i == 7 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));

        var title = new Label { Text = "A11y Capture", Font = new Font("Segoe UI", 23, FontStyle.Bold), AutoSize = true, ForeColor = Color.FromArgb(19, 40, 67) };
        Span(layout, title, 0);
        Span(layout, new Label { Text = "Captura una región. Conserva el original. Envía la evidencia a Drive.", AutoSize = true, Margin = new Padding(3, 0, 3, 12) }, 1);

        var authRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        authRow.Controls.Add(Button("Configurar OAuth", ImportCredentials));
        authRow.Controls.Add(Button("Iniciar sesión con Google", async () => await Login()));
        authRow.Controls.Add(Button("Desconectar", Logout));
        authRow.Controls.Add(accountLabel);
        Span(layout, authRow, 2);

        var pathRow = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoSize = true };
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pathRow.Controls.Add(destination, 0, 0);
        pathRow.Controls.Add(Button("Validar y guardar", async () => await ValidateDestination()), 1, 0);
        Field(layout, "Enlace Drive", pathRow, 3);
        Span(layout, folderLabel, 4);
        destination.TextChanged += (_, _) => { activeFolder = null; UpdateLabels(); };

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        actions.Controls.Add(Button("Capturar región", async () => await Take(false), true));
        actions.Controls.Add(Button("Pantalla completa", async () => await Take(true)));
        actions.Controls.Add(delay);
        actions.Controls.Add(clipboard);
        Span(layout, actions, 5);

        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        toolbar.Controls.Add(shortcut);
        toolbar.Controls.Add(Button("Reintentar pendientes", async () => await SyncNow()));
        toolbar.Controls.Add(Button("Abrir destino", () => { if (activeFolder != null) OpenWeb(activeFolder.Link); }));
        toolbar.Controls.Add(Button("Ver en Drive", () => { if (history.SelectedItems.Count > 0 && history.SelectedItems[0].Tag is HistoryItem h && h.Link.Length > 0) OpenWeb(h.Link); }));
        toolbar.Controls.Add(Button("Ver original local", OpenSelected));
        Span(layout, toolbar, 6);

        history.Columns.Add("Estado", 170);
        history.Columns.Add("Carpeta", 190);
        history.Columns.Add("Archivo PNG", 510);
        history.DoubleClick += (_, _) => OpenSelected();
        Span(layout, history, 7);
        status.Height = 50;
        Span(layout, status, 8);
        Controls.Add(layout);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Capturar región", null, async (_, _) => await Take(false));
        menu.Items.Add("Mostrar A11y Capture", null, (_, _) => ShowWindow());
        menu.Items.Add("Salir", null, (_, _) => { exiting = true; Close(); });
        tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "A11y Capture · Ctrl+Alt+S", Visible = true, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => ShowWindow();
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized && !busy) Hide(); };
        FormClosing += (_, _) =>
        {
            exiting = true;
            retry.Stop();
            try { Store.Save(Snapshot()); } catch { }
            tray.Visible = false;
        };
        FormClosed += (_, _) => { tray.Dispose(); retry.Dispose(); menu.Dispose(); };
        retry.Tick += async (_, _) => await SyncNow();
        UpdateLabels();
        Shown += async (_, _) => { RefreshHistory(); retry.Start(); await SyncNow(); };
    }

    static void Span(TableLayoutPanel layout, Control control, int row)
    {
        layout.Controls.Add(control, 0, row);
        layout.SetColumnSpan(control, 2);
    }

    static void Field(TableLayoutPanel layout, string label, Control control, int row)
    {
        layout.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 7) }, 0, row);
        layout.Controls.Add(control, 1, row);
    }

    static Button Button(string title, Action action, bool primary = false)
    {
        var b = new Button { Text = title, AutoSize = true, Padding = new Padding(7, 4, 7, 4), FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand };
        if (primary) { b.BackColor = Color.FromArgb(24, 88, 171); b.ForeColor = Color.White; }
        b.Click += (_, _) => action();
        return b;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        registered = RegisterHotKey(Handle, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.S);
        shortcut.Text = registered ? "Atajo: Ctrl + Alt + S" : "Atajo ocupado: usa el botón";
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (registered) UnregisterHotKey(Handle, HotkeyId);
        registered = false;
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
            BeginInvoke(new Action(async () => await Take(false)));
        base.WndProc(ref m);
    }

    Settings Snapshot() => new()
    {
        Destination = destination.Text, Folder = activeFolder, CopyClipboard = clipboard.Checked
    };

    void UpdateLabels()
    {
        accountLabel.Text = Drive.Session == null ? "Sin sesión" : Drive.Session.Email;
        folderLabel.Text = activeFolder == null ? "Sin carpeta validada" : "Destino activo: " + activeFolder.Name;
    }

    void ImportCredentials()
    {
        if (authenticating || syncing || busy) return;
        using var dialog = new OpenFileDialog { Filter = "Credenciales OAuth (*.json)|*.json", Title = "Selecciona credentials.json de Google Cloud" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try { Drive.ImportConfig(dialog.FileName); status.Text = "Credenciales configuradas. Inicia sesión con Google."; }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    async Task Login()
    {
        if (authenticating || syncing || busy) return;
        if (Drive.Session != null) { status.Text = "Desconecta la cuenta actual para cambiar de usuario."; return; }
        if (!Drive.HasConfig) { ImportCredentials(); if (!Drive.HasConfig) return; }
        authenticating = true;
        try
        {
            status.Text = "Completa el inicio de sesión en tu navegador.";
            await Drive.Login();
            activeFolder = null;
            status.Text = "Sesión iniciada. Valida el enlace de la carpeta.";
        }
        catch (Exception ex) { status.Text = "No se completó la conexión: " + ex.Message; }
        finally { authenticating = false; UpdateLabels(); }
        await SyncNow();
    }

    void Logout()
    {
        if (authenticating || syncing || busy) { status.Text = "Hay una operación en curso."; return; }
        try
        {
            Drive.Logout(); activeFolder = null; Store.Save(Snapshot()); UpdateLabels();
            status.Text = "Sesión local desconectada. Las capturas pendientes siguen guardadas.";
        }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    async Task ValidateDestination()
    {
        if (authenticating || busy) return;
        authenticating = true;
        var link = destination.Text.Trim();
        activeFolder = null;
        UpdateLabels();
        try
        {
            var validated = await Drive.Validate(link);
            if (destination.Text.Trim() != link) throw new IOException("El enlace cambió durante la validación. Valídalo de nuevo.");
            activeFolder = validated;
            Store.Save(Snapshot());
            status.Text = "Carpeta validada: " + validated.Name;
        }
        catch (Exception ex) { status.Text = "No se validó el destino: " + ex.Message; }
        finally { authenticating = false; UpdateLabels(); }
    }

    void OpenWeb(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    void ShowWindow() { Show(); WindowState = FormWindowState.Normal; Activate(); }
    void OpenFolder(string folder)
    {
        if (!Directory.Exists(folder)) { MessageBox.Show("La carpeta no está disponible."); return; }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true }); }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    void OpenSelected()
    {
        if (history.SelectedItems.Count > 0 && history.SelectedItems[0].Tag is HistoryItem item)
            OpenFolder(item.Folder);
    }

    async Task Take(bool entire)
    {
        if (busy || exiting || authenticating) return;
        if (activeFolder == null || activeFolder.AccountId != Drive.Session?.AccountId)
        {
            ShowWindow();
            MessageBox.Show(this, "Inicia sesión y valida primero una carpeta de Drive.");
            return;
        }
        busy = true;
        var config = Snapshot();
        bool wasVisible = Visible && WindowState != FormWindowState.Minimized;
        try
        {
            Store.Save(config);
            Hide();
            await Task.Delay(delay.Checked ? 3200 : 250);
            if (exiting) return;
            var bounds = SystemInformation.VirtualScreen;
            using var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(full))
                graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);

            var region = new Rectangle(0, 0, full.Width, full.Height);
            if (!entire)
            {
                using var picker = new RegionPicker(full, bounds);
                if (picker.ShowDialog() != DialogResult.OK) { status.Text = "Captura cancelada."; return; }
                region = picker.Selection;
            }

            using var cropped = full.Clone(region, PixelFormat.Format24bppRgb);
            var id = Store.Capture(cropped, config);
            status.Text = "Original guardado localmente. Subiendo a Google Drive…";
            if (config.CopyClipboard)
            {
                try { Clipboard.SetImage(cropped); }
                catch { status.Text = "Original guardado. No se pudo copiar al portapapeles."; }
            }
            RefreshHistory();
            if (!wasVisible) tray.ShowBalloonTip(2500, "Captura guardada", id, ToolTipIcon.Info);
            await SyncNow();
        }
        catch (Exception ex)
        {
            status.Text = "Error: " + ex.Message;
            if (!wasVisible) tray.ShowBalloonTip(3500, "A11y Capture", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            busy = false;
            if (wasVisible && !exiting) ShowWindow();
        }
    }

    async Task SyncNow()
    {
        if (syncing || exiting || authenticating || Drive.Session == null) return;
        syncing = true;
        try
        {
            var result = await Store.Sync();
            if (exiting || IsDisposed) return;
            if (result.Pending > 0)
                status.Text = $"{result.Pending} pendiente(s). Se reintenta automáticamente. {result.Error}";
            else if (result.Copied > 0)
                status.Text = $"{result.Copied} subida(s) y verificadas en Google Drive.";
            else if (!busy && activeFolder == null)
                status.Text = "Valida una carpeta de Google Drive para comenzar.";
            RefreshHistory();
        }
        catch (Exception ex) { if (!exiting) status.Text = "Error de copia: " + ex.Message; }
        finally { syncing = false; }
    }

    void RefreshHistory()
    {
        history.BeginUpdate();
        try
        {
            history.Items.Clear();
            foreach (var h in Store.History().Take(200))
                history.Items.Add(new ListViewItem(new[] { h.State, h.Destination, h.Id + ".png" }) { Tag = h });
        }
        finally { history.EndUpdate(); }
    }
}
