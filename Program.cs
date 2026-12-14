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

internal sealed record Job(string destination, string capture_id, DriveFolder? folder = null, string driveId = "", string webLink = "", string? fileName = null);
internal sealed record HistoryItem(string Id, string FileName, string State, string Folder, string Link, string Destination);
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

    public static string? PngName(string input)
    {
        var name = input.Trim();
        if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) name = name[..^4].TrimEnd();
        if (name.Length is 0 or > 120 || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            System.Text.RegularExpressions.Regex.IsMatch(name.Split('.')[0].TrimEnd(),
                @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            return null;
        return name + ".png";
    }

    static string FileName(Job? job, string id)
    {
        if (job?.fileName is not string fileName) return id + ".png";
        if (PngName(fileName) != fileName) throw new IOException("Nombre de captura inválido.");
        return fileName;
    }

    public static void Capture(Bitmap image, Settings settings, string fileName)
    {
        if (settings.Folder == null) throw new IOException("Valida una carpeta de Drive.");
        Directory.CreateDirectory(Captures);
        var now = DateTimeOffset.UtcNow;
        var id = $"capture_{now:yyyyMMdd_HHmmss_fff}Z_{Guid.NewGuid():N}";
        var folder = Path.Combine(Captures, id);
        Directory.CreateDirectory(folder);
        var png = Path.Combine(folder, fileName);
        image.Save(png, ImageFormat.Png);
        WriteJson(Path.Combine(folder, "pending.json"), new Job(settings.Destination, id, settings.Folder, fileName: fileName));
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
                var png = Path.Combine(folder, FileName(job, job.capture_id));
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
                var copied = Path.Combine(folder, "copied.json");
                var pending = Path.Combine(folder, "pending.json");
                var job = File.Exists(copied) ? Read<Job>(copied) : File.Exists(pending) ? Read<Job>(pending) : null;
                var fileName = FileName(job, id);
                if (!File.Exists(Path.Combine(folder, fileName))) throw new IOException("PNG no disponible.");
                var state = !string.IsNullOrEmpty(job?.webLink) ? "Subido a Drive" :
                    File.Exists(pending) ? "Pendiente" : "Solo local / versión anterior";
                result.Add(new HistoryItem(id, fileName, state, folder, job?.webLink ?? "", job?.folder?.Name ?? ""));
            }
            catch { result.Add(new HistoryItem(id, "", "Incompleto (local)", folder, "", "")); }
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
    bool busy, syncing, registered, exiting, syncRequested;
    readonly Button openDrive, openLocal, openDestination;
    HistoryItem? SelectedItem => history.SelectedItems.Count == 0 ? null : history.SelectedItems[0].Tag as HistoryItem;

    public CaptureApp()
    {
        settings = Store.Load();
        Drive.Restore();
        activeFolder = settings.Folder?.AccountId == Drive.Session?.AccountId ? settings.Folder : null;
        Text = "A11y Capture · Capturas de pantalla";
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(243, 247, 249);
        ForeColor = Color.FromArgb(24, 47, 64);
        AutoScroll = true;
        MinimumSize = new Size(760, 560);
        Size = new Size(1040, 720);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = SystemIcons.Application;
        destination.Text = settings.Folder?.Link ?? settings.Destination;
        clipboard.Checked = settings.CopyClipboard;

        destination.PlaceholderText = "https://drive.google.com/drive/folders/…";
        destination.Margin = new Padding(4, 9, 12, 4);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20),
            ColumnCount = 1, RowCount = 7, MinimumSize = new Size(680, 560) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < layout.RowCount; i++)
            layout.RowStyles.Add(i == 5 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));

        var header = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(new Label { Text = "A11y Capture", Font = new Font(Font.FontFamily, 22, FontStyle.Bold), AutoSize = true }, 0, 0);
        shortcut.Anchor = AnchorStyles.Right;
        shortcut.BackColor = Color.FromArgb(214, 237, 234);
        shortcut.Padding = new Padding(10, 6, 10, 6);
        header.Controls.Add(shortcut, 1, 0);
        layout.Controls.Add(header, 0, 0);

        var drive = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, BackColor = Color.White,
            Padding = new Padding(12, 8, 12, 10), ColumnCount = 1 };
        drive.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        drive.Controls.Add(Heading("Google Drive"), 0, 0);
        layout.Controls.Add(drive, 0, 2);
        var authRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        authRow.Controls.Add(Button("Configurar OAuth", ImportCredentials));
        authRow.Controls.Add(Button("Iniciar sesión con Google", async () => await Login()));
        authRow.Controls.Add(Button("Desconectar", Logout));
        authRow.Controls.Add(accountLabel);
        accountLabel.Margin = new Padding(10, 10, 3, 3);
        drive.Controls.Add(authRow, 0, 1);

        var pathRow = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoSize = true };
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pathRow.Controls.Add(destination, 0, 0);
        pathRow.Controls.Add(Button("Validar y guardar", async () => await ValidateDestination()), 1, 0);
        drive.Controls.Add(pathRow, 0, 2);
        drive.Controls.Add(folderLabel, 0, 3);
        destination.TextChanged += (_, _) => { activeFolder = null; UpdateLabels(); };

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        actions.Controls.Add(Button("Capturar región", async () => await Take(false), true));
        actions.Controls.Add(Button("Pantalla completa", async () => await Take(true)));
        actions.Controls.Add(delay);
        actions.Controls.Add(clipboard);
        actions.BackColor = Color.White;
        actions.Padding = new Padding(12);
        delay.Margin = clipboard.Margin = new Padding(14, 10, 3, 3);
        layout.Controls.Add(actions, 0, 1);
        layout.Controls.Add(Heading("Historial de capturas"), 0, 3);

        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };

        toolbar.Controls.Add(Button("Reintentar pendientes", async () => await SyncNow()));
        openDestination = Button("Abrir carpeta en Drive", () => { if (activeFolder != null) OpenWeb(activeFolder.Link); });
        openDrive = Button("Ver PNG en Drive", () => { if (SelectedItem is { } item) OpenWeb(item.Link); });
        openLocal = Button("Abrir carpeta local", OpenSelected);
        toolbar.Controls.AddRange(new Control[] { openDestination, openDrive, openLocal });
        layout.Controls.Add(toolbar, 0, 4);

        history.HideSelection = false;
        history.BorderStyle = BorderStyle.None;
        history.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        history.ShowItemToolTips = true;
        history.Columns.Add("Estado", 180);
        history.Columns.Add("Carpeta", 200);
        history.Columns.Add("Archivo PNG", 510);
        history.Resize += (_, _) => history.Columns[2].Width = Math.Max(240,
            history.ClientSize.Width - history.Columns[0].Width - history.Columns[1].Width - SystemInformation.VerticalScrollBarWidth);
        history.DoubleClick += (_, _) => OpenSelected();
        history.SelectedIndexChanged += (_, _) => UpdateSelection();
        UpdateSelection();
        layout.Controls.Add(history, 0, 5);
        status.Height = 50;
        status.Padding = new Padding(10, 4, 10, 4);
        status.TextAlign = ContentAlignment.MiddleLeft;
        status.BackColor = Color.FromArgb(223, 235, 244);
        layout.Controls.Add(status, 0, 6);
        Controls.Add(layout);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Capturar región", null, async (_, _) => await Take(false));
        menu.Items.Add("Pantalla completa", null, async (_, _) => await Take(true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Mostrar A11y Capture", null, (_, _) => ShowWindow());
        menu.Items.Add("Salir", null, (_, _) => { exiting = true; Close(); });
        tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "A11y Capture · Ctrl+Alt+S", Visible = true, ContextMenuStrip = menu };
        tray.BalloonTipClicked += (_, _) => ShowWindow();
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
        status.Text = Drive.Session == null ? "Inicia sesión con Google para empezar." :
            activeFolder == null ? "Valida una carpeta de Drive." : "Listo para capturar. Después de guardar, la aplicación queda junto al reloj.";
        Shown += async (_, _) => { RefreshHistory(); retry.Start(); await SyncNow(); };
    }

    Label Heading(string text) => new() { Text = text, AutoSize = true,
        Font = new Font(Font.FontFamily, 12, FontStyle.Bold), Margin = new Padding(3, 6, 3, 4) };

    void UpdateSelection()
    {
        openLocal.Enabled = SelectedItem != null;
        openDrive.Enabled = SelectedItem is { Link.Length: > 0 };
    }

    static Button Button(string title, Action action, bool primary = false)
    {
        var b = new Button { Text = title, AutoSize = true, Padding = new Padding(7, 4, 7, 4), FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand };
        b.BackColor = Color.White;
        b.FlatAppearance.BorderColor = Color.FromArgb(169, 187, 201);
        b.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(0, 85, 82) : Color.FromArgb(230, 242, 245);
        if (primary) { b.FlatAppearance.BorderSize = 0; b.BackColor = Color.FromArgb(0, 105, 99); b.ForeColor = Color.White; }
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
        openDestination.Enabled = activeFolder != null;
        folderLabel.ForeColor = activeFolder == null ? Color.FromArgb(127, 75, 10) : Color.FromArgb(0, 102, 82);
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

    void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        RefreshHistory();
    }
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

    string? AskName()
    {
        using var dialog = new Form
        {
            Text = "Nombre de la captura", Font = Font, TopMost = true,
            StartPosition = FormStartPosition.CenterScreen, FormBorderStyle = FormBorderStyle.FixedDialog,
            ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(14)
        };
        var panel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown, WrapContents = false };
        var input = new TextBox { Width = 370, AccessibleName = "Nombre de la captura", PlaceholderText = "Nombre del archivo" };
        var hint = new Label { AutoSize = true, MaximumSize = new Size(370, 0) };
        var save = Button("Guardar", () => dialog.DialogResult = DialogResult.OK, true);
        var cancel = Button("Cancelar", () => dialog.DialogResult = DialogResult.Cancel);
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right };
        buttons.Controls.AddRange(new Control[] { save, cancel });
        panel.Controls.AddRange(new Control[] { input, hint, buttons });
        dialog.Controls.Add(panel);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        void ValidateName()
        {
            save.Enabled = Store.PngName(input.Text) != null;
            hint.Text = save.Enabled || input.Text.Length == 0 ? "Se añadirá la extensión .png." :
                "Usa un nombre válido de Windows de hasta 120 caracteres.";
        }
        input.TextChanged += (_, _) => ValidateName();
        ValidateName();
        dialog.Shown += (_, _) => { dialog.Activate(); input.Focus(); };
        return dialog.ShowDialog() == DialogResult.OK ? Store.PngName(input.Text) : null;
    }

    async Task Take(bool entire)
    {
        if (busy || exiting || authenticating) return;
        if (activeFolder == null || activeFolder.AccountId != Drive.Session?.AccountId)
        {
            status.Text = "Inicia sesión y valida primero una carpeta de Drive.";
            if (!Visible) tray.ShowBalloonTip(3500, "A11y Capture", status.Text, ToolTipIcon.Warning);
            return;
        }
        busy = true;
        var config = Snapshot();
        bool saved = false;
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
            var fileName = AskName();
            if (fileName == null || exiting) { status.Text = "Captura cancelada."; return; }
            Store.Capture(cropped, config, fileName);
            saved = true;
            bool clipboardFailed = false;
            status.Text = "Original guardado localmente. Subiendo a Google Drive…";
            if (config.CopyClipboard)
            {
                try { Clipboard.SetImage(cropped); }
                catch { clipboardFailed = true; status.Text = "Original guardado. No se pudo copiar al portapapeles."; }
            }
            if (Visible) RefreshHistory();
            tray.ShowBalloonTip(2500, "Captura guardada", clipboardFailed
                ? "No se pudo copiar al portapapeles. El PNG está guardado."
                : "PNG guardado localmente. Doble clic en el icono junto al reloj para ver el historial.",
                clipboardFailed ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            status.Text = "Error: " + ex.Message;
            if (!Visible && !exiting) tray.ShowBalloonTip(3500, "A11y Capture", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            busy = false;
            // Release the capture guard before waiting for Drive.
            if (saved && syncing) syncRequested = true;
        }
        if (saved && !syncing) await SyncNow();
    }

    async Task SyncNow()
    {
        if (syncing || exiting || authenticating || Drive.Session == null) return;
        syncing = true;
        try
        {
            int copied = 0;
            SyncResult result;
            do
            {
                syncRequested = false;
                result = await Store.Sync();
                copied += result.Copied;
            } while (syncRequested && !exiting);
            if (exiting || IsDisposed) return;
            if (result.Pending > 0)
                status.Text = $"Pendientes: {result.Pending}. Reintento automático. {result.Error}";
            else if (copied > 0)
                status.Text = $"Capturas verificadas en Google Drive: {copied}.";
            if (copied > 0 && Visible) RefreshHistory();
        }
        catch (Exception ex) { if (!exiting) status.Text = "Error de copia: " + ex.Message; }
        finally { syncing = false; }
    }

    void RefreshHistory()
    {
        var selected = SelectedItem?.Id;
        List<HistoryItem> items;
        try { items = Store.History().Take(200).ToList(); }
        catch (Exception ex) { status.Text = "No se pudo cargar el historial: " + ex.Message; return; }
        history.BeginUpdate();
        try
        {
            history.Items.Clear();
            foreach (var h in items)
            {
                var row = new ListViewItem(new[] { h.State, h.Destination, h.FileName })
                {
                    Tag = h, ToolTipText = h.FileName, UseItemStyleForSubItems = false,
                    ForeColor = h.Link.Length > 0 ? Color.FromArgb(0, 104, 82) : Color.FromArgb(137, 74, 0)
                };
                history.Items.Add(row);
                row.Selected = h.Id == selected;
            }
        }
        finally { history.EndUpdate(); UpdateSelection(); }
    }
}
