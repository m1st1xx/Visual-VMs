using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using IOPath = System.IO.Path;

namespace VisualVMs;

public partial class MainWindow : Window
{
    enum Mode { Idle, PickSource, Cable, PickConnection, PickDelete }

    static readonly object InternetKey = new();
    static readonly string LastPath = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisualVMs", "last.txt");
    const string GuiWarning = "VMware Workstation открыт — закройте его, иначе имя сегмента может пропасть из VMware (сеть будет работать)";
    const string Working = "Выполняется…";
    const string VmxGuiWarning ="VMware Workstation открыт — закройте вкладку ВМ, иначе VMware может перезаписать изменения сети";

    static readonly Vmware VmwareHv = new();
    static readonly Vbox VboxHv = new();

    Scheme scheme = new();
    string? path;
    bool dirty, busy, polling;
    string? syncMsg; // status-bar error of the last Resync
    List<Edge> edges = new();
    Dictionary<string, string> segments = new();
    HashSet<string> running = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<VmNode, Ellipse> dots = new();
    Dictionary<string, List<(VmNode Vm, Nic Nic)>> dupes = new();
    // guest IPs by VM id, refreshed when the popup opens and the entry is older than 10 s
    readonly Dictionary<string, (DateTime At, Task<GuestNet> T)> ips = new();
    AppSettings settings;

    Mode mode;
    object? cableFrom, drag;
    Line? rubber;
    Point dragStart, menuPoint;
    Vector dragOffset;
    bool dragMoved;

    IHypervisor Hv => scheme.Platform == Platform.VirtualBox ? VboxHv : VmwareHv;

    public MainWindow()
    {
        InitializeComponent();
        settings = AppSettings.Load();
        LabelsItem.IsChecked = settings.AdapterLabels;
        Loaded += async (_, _) =>
        {
            // a broken last scheme must not crash every start: fall back to a new one
            try
            {
                var last = File.Exists(LastPath) ? File.ReadAllText(LastPath).Trim() : "";
                if (File.Exists(last)) await OpenScheme(last, startup: true);
                else
                {
                    scheme = DefaultScheme();
                    UpdateTitle();
                    await Resync();
                }
            }
            catch (Exception ex)
            {
                (scheme, path, dirty) = (DefaultScheme(), null, false);
                await Resync();
                Status.Text = "Не удалось открыть последнюю схему: " + ex.Message;
            }
            UpdateTitle();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += async (_, _) => await Poll();
            timer.Start();
            _ = Poll();
        };
    }

    /// <summary>VMware if installed, else VirtualBox if installed, else VMware.</summary>
    static Scheme DefaultScheme() => new() { Platform = !VmwareHv.Installed && VboxHv.Installed ? Platform.VirtualBox : Platform.Vmware };

    // ---- state / drawing ----

    void UpdateTitle() => Title = $"Visual VMs — {Hv.Title} — {(path == null ? "Новая схема" : IOPath.GetFileName(path))}{(dirty ? " *" : "")}";

    void MarkDirty() { dirty = true; UpdateTitle(); }

    /// <summary>Re-reads every VM and the segment names, rebuilds edges, redraws. The VMs' own settings are the only source of truth for links.</summary>
    async Task Resync()
    {
        var (s, hv) = (scheme, Hv);
        // VMware reads .vmx/preferences.ini itself, so without Workstation it still shows the cables
        string? warn = hv.Installed ? null : $"{hv.Title} не установлен", err = null;
        Dictionary<string, string> segs;
        if (!hv.Installed && s.Platform == Platform.VirtualBox)
        {
            err = warn;
            foreach (var vm in s.Vms)
            {
                if (vm.Name == "") vm.Name = IOPath.GetFileNameWithoutExtension(vm.Vmx) is { Length: > 0 } n ? n : vm.Uuid ?? "";
                vm.Nics = new();
            }
            segs = new();
        }
        else
        {
            var errs = await Task.WhenAll(s.Vms.Select(async vm =>
            {
                try { return await hv.Read(vm); }
                catch (Exception ex) { return $"{vm.Name}: {ex.Message}"; }
            }));
            err = errs.LastOrDefault(e => e != null);
            try { segs = await hv.Segments(s.Vms); }
            catch (Exception ex) { segs = new(); err = "Список сегментов: " + ex.Message; }
        }
        if (s != scheme) return; // another scheme was opened meanwhile
        segments = segs;
        var msg = err ?? warn;
        if (msg != null) Status.Text = msg;
        else if (Status.Text == syncMsg) Status.Text = ""; // a clean read clears only the message an earlier read left
        syncMsg = msg;
        int hubs = scheme.Hubs.Count;
        edges = Topology.Infer(scheme.Vms, scheme.Hubs, segments);
        // only after a clean read: a failed read leaves VMs without NICs and would empty every hub
        bool pruned = err == null && Topology.PruneAutoHubs(scheme.Vms, edges, scheme.Hubs);
        if (pruned || scheme.Hubs.Count != hubs) MarkDirty();
        Redraw();
    }

    Point Center(object node) => node switch
    {
        VmNode v => new(v.X, v.Y),
        HubNode h => new(h.X, h.Y),
        _ => new(scheme.Internet.X, scheme.Internet.Y),
    };

    void SetCenter(object node, Point p)
    {
        p = new(Math.Clamp(p.X, 45, Board.Width - 45), Math.Clamp(p.Y, 25, Board.Height - 60));
        if (node is VmNode v) (v.X, v.Y) = (p.X, p.Y);
        else if (node is HubNode h) (h.X, h.Y) = (p.X, p.Y);
        else scheme.Internet = new(p.X, p.Y);
    }

    static Brush Hex(string c) => (Brush)new BrushConverter().ConvertFromString(c)!;

    void Redraw()
    {
        Board.Children.Clear();
        dots.Clear();
        dupes = Topology.DuplicateMacs(scheme.Vms);
        var labels = new List<(Point From, Point To, string Text)>();
        var boxes = new List<Rect>();
        foreach (var e in edges)
        {
            var a = Center(e.Ends[0].Vm);
            var b = e.Kind switch { EdgeKind.Nat => Center(InternetKey), EdgeKind.Direct => Center(e.Ends[1].Vm), _ => Center(e.Hub!) };
            var color = e.Kind switch { EdgeKind.Direct => "#1565C0", EdgeKind.Hub => "#2E7D32", _ => "#EF6C00" };
            bool off = e.Ends.Any(x => x.Vm.Nics.FirstOrDefault(n => n.Index == x.Nic)?.Connected == false);
            var line = new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y, Stroke = Hex(color), StrokeThickness = 3, IsHitTestVisible = false };
            if (off) line.StrokeDashArray = new DoubleCollection { 4, 2 };
            Board.Children.Add(line);
            // wide transparent twin makes the cable easy to click
            Board.Children.Add(new Line
            {
                X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y, Stroke = Brushes.Transparent, StrokeThickness = 14, Tag = e, Cursor = Cursors.Hand,
                // names the adapters too: a label that finds no free spot is not drawn
                ToolTip = (e.Kind == EdgeKind.Nat ? "NAT" : e.Hub?.Name ?? Topology.SegmentName(e.PvnId!, segments)) + (off ? " (кабель отключён)" : "")
                          + "\n" + string.Join(" ↔ ", e.Ends.Select(x => $"{x.Vm.Name}: {Hv.NicName(x.Nic)}")),
            });
            if (settings.AdapterLabels)
            {
                labels.Add((a, b, Hv.NicName(e.Ends[0].Nic)));
                if (e.Kind == EdgeKind.Direct) labels.Add((b, a, Hv.NicName(e.Ends[1].Nic)));
            }
        }
        foreach (var h in scheme.Hubs)
            boxes.Add(Place(new StackPanel
            {
                Width = 90, Background = Brushes.Transparent, Tag = h,
                Children = { new Ellipse { Width = 36, Height = 36, Fill = Hex("#C8E6C9"), Stroke = Hex("#2E7D32"), StrokeThickness = 2 }, Label(h.Name) },
            }, h.X, h.Y, 18));
        boxes.Add(Place(Node("Cloud", "#F5F5F5", "Интернет", InternetKey), scheme.Internet.X, scheme.Internet.Y, 24));
        foreach (var vm in scheme.Vms)
        {
            var dot = new Ellipse { Width = 10, Height = 10, Stroke = Brushes.White, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            dots[vm] = dot;
            var (icon, fill) = vm.Purpose switch { Purpose.Router => ("Router", "#E3F2FD"), Purpose.Server => ("Server", "#E8F5E9"), _ => ("Client", "#FFF3E0") };
            var el = Node(icon, fill, vm.Name, vm, dot, DupBadge(vm));
            var tt = new ToolTip();
            el.ToolTip = tt;
            ToolTipService.SetInitialShowDelay(el, 300);
            ToolTipService.SetShowDuration(el, 60000);
            el.ToolTipOpening += (_, _) => ShowInfo(vm, tt);
            boxes.Add(Place(el, vm.X, vm.Y, 24));
        }
        // on top of the icons so they stay readable
        foreach (var (from, to, text) in labels)
        {
            var tb = new TextBlock { Text = text, FontSize = 10, Background = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), IsHitTestVisible = false };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (LabelSpot(from, to, tb.DesiredSize, boxes) is not { } r) continue;
            boxes.Add(r);
            Canvas.SetLeft(tb, r.X);
            Canvas.SetTop(tb, r.Y);
            Board.Children.Add(tb);
        }
        UpdateDots();
        if (rubber != null) Board.Children.Add(rubber);
    }

    /// <summary>Where an adapter label of <paramref name="size"/> goes on the cable from→to: centred on the cable, sliding out from
    /// <paramref name="from"/> in 2 px steps to the first spot that overlaps no obstacle (node boxes, placed labels); null if none before <paramref name="to"/>.</summary>
    public static Rect? LabelSpot(Point from, Point to, Size size, IReadOnlyList<Rect> obstacles)
    {
        var v = to - from;
        double d = v.Length;
        if (d < 1) return null;
        v /= d;
        for (double along = 0; along <= d; along += 2)
        {
            var r = new Rect(from + v * along - new Vector(size.Width / 2, size.Height / 2), size);
            if (!obstacles.Any(o => o.IntersectsWith(r))) return r;
        }
        return null;
    }

    /// <summary>Orange "!" when an adapter of this VM shares its MAC with another adapter on the canvas.</summary>
    Border? DupBadge(VmNode vm)
    {
        var hits = dupes.Where(d => d.Value.Any(x => x.Vm == vm)).ToList();
        if (hits.Count == 0) return null;
        return new Border
        {
            Width = 14, Height = 14, CornerRadius = new(7), Background = Brushes.DarkOrange,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = "!", Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center },
            ToolTip = string.Join("\n", hits.Select(d => $"MAC {Topology.FormatMac(d.Key)} совпадает: {string.Join(", ", d.Value.Select(x => $"{x.Vm.Name} ({Hv.NicName(x.Nic.Index)})"))}")),
        };
    }

    void ShowInfo(VmNode vm, ToolTip tt)
    {
        bool on = !vm.Missing && running.Contains(vm.Id);
        ips.TryGetValue(vm.Id, out var c);
        if (on && (c.T == null || DateTime.Now - c.At > TimeSpan.FromSeconds(10))) c = ips[vm.Id] = (DateTime.Now, Hv.GuestIps(vm));
        // also for a request started by an older tooltip (before a Redraw), so this one never sticks on "загрузка…"
        if (on && c.T is { IsCompleted: false } t)
            t.ContinueWith(_ => { if (tt.IsOpen) tt.Content = BuildInfo(vm, t); }, TaskScheduler.FromCurrentSynchronizationContext());
        tt.Content = BuildInfo(vm, on ? c.T : null);
    }

    string NicKind(Nic n) => n.Type switch
    {
        "pvn" => $"{Hv.SegmentWord} {Topology.SegmentName(n.Net ?? "", segments)}",
        "nat" => "NAT",
        "natnetwork" => $"Сеть NAT {n.Net}",
        "bridged" => "Сетевой мост",
        "hostonly" => "Только хост",
        "null" => "Не подключён",
        "custom" => "VMnet (custom)",
        _ => n.Type,
    };

    /// <summary>Popup over a VM: state and every adapter with its network, MAC, guest IP and cable state.</summary>
    StackPanel BuildInfo(VmNode vm, Task<GuestNet>? t)
    {
        bool on = !vm.Missing && running.Contains(vm.Id);
        var net = t is { IsCompletedSuccessfully: true } ? t.Result
            : t is { IsFaulted: true } ? new GuestNet(t.Exception!.GetBaseException().Message, null, new()) : null;
        bool loading = t is { IsCompleted: false };
        var head = $"{vm.Name} — {(vm.Inaccessible ? "недоступна" : vm.Missing ? "не найдена" : on ? "включена" : vm.Saved ? "сохранена" : "выключена")}";
        if (net?.SingleIp is { } single) head += $"\nIP гостя: {single} (VMware сообщает один адрес)";
        var p = new StackPanel { Children = { new TextBlock { Text = head, FontWeight = FontWeights.Bold } } };
        if (vm.Nics.Count == 0)
            p.Children.Add(new TextBlock { Text = vm.Inaccessible ? "ВМ недоступна (файлы ВМ перемещены или удалены)" : vm.Missing ? "ВМ не найдена" : "Нет сетевых адаптеров" });
        var why = on ? net?.Note ?? "адрес не сообщён" : vm.Saved ? "ВМ сохранена" : "ВМ выключена";
        foreach (var n in vm.Nics)
        {
            var mac = Topology.NormMac(n.Mac);
            var parts = new List<string> { Hv.NicName(n.Index), NicKind(n), mac != null ? "MAC " + Topology.FormatMac(mac) : "MAC назначится при первом включении" };
            if (mac != null && net != null && net.IpByMac.TryGetValue(mac, out var ip)) parts.Add("IP " + ip);
            else if (loading) parts.Add("IP: загрузка…");
            else if (net?.SingleIp == null) parts.Add($"IP: неизвестно ({why})");
            if (!n.Connected) parts.Add("кабель отключён");
            var tb = new TextBlock { Text = string.Join(" · ", parts) };
            if (mac != null && dupes.TryGetValue(mac, out var same))
            {
                tb.Text += $" (совпадает с {string.Join("; ", same.Where(x => x.Vm != vm || x.Nic != n).Select(x => $"{x.Vm.Name}, {Hv.NicName(x.Nic.Index)}"))})";
                tb.Foreground = Brushes.Red;
            }
            p.Children.Add(tb);
        }
        return p;
    }

    static TextBlock Label(string text) => new() { Text = text, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center };

    FrameworkElement Node(string icon, string fill, string name, object tag, params UIElement?[] extras)
    {
        var g = new Grid { Width = 48, Height = 48 };
        g.Children.Add(new System.Windows.Shapes.Path { Data = (Geometry)FindResource(icon), Stroke = Hex("#333"), StrokeThickness = 2, Fill = Hex(fill) });
        foreach (var x in extras.OfType<UIElement>()) g.Children.Add(x);
        return new StackPanel { Width = 90, Background = Brushes.Transparent, Tag = tag, Children = { g, Label(name) } };
    }

    /// <summary>Returns the node's box (icon + name) that adapter labels keep clear of.</summary>
    Rect Place(FrameworkElement el, double x, double y, double halfHeight)
    {
        Canvas.SetLeft(el, x - 45);
        Canvas.SetTop(el, y - halfHeight);
        Board.Children.Add(el);
        el.Measure(new Size(90, double.PositiveInfinity));
        return new Rect(x - 45, y - halfHeight, 90, el.DesiredSize.Height);
    }

    void UpdateDots()
    {
        foreach (var (vm, dot) in dots)
        {
            // starting a saved VM restores and discards its saved state
            if (running.Contains(vm.Id)) vm.Saved = false;
            dot.Fill = vm.Missing ? Brushes.Red : running.Contains(vm.Id) ? Brushes.LimeGreen : vm.Saved ? Hex("#FFB300") : Brushes.Gray;
        }
    }

    async Task Poll()
    {
        if (busy || polling) return;
        polling = true;
        var hv = Hv;
        HashSet<string> r;
        try { r = await hv.ListRunning(); }
        catch { r = new(StringComparer.OrdinalIgnoreCase); } // platform missing or failing: show everything as stopped
        finally { polling = false; }
        if (hv != Hv) return;
        running = r;
        UpdateDots();
    }

    async Task Busy(Func<Task> work)
    {
        if (busy) return;
        // every hypervisor command runs in here; reading the scheme does not
        if (!Hv.Installed) { Error($"{Hv.Title} не установлен — действие недоступно"); return; }
        busy = true;
        MainMenu.IsEnabled = Board.IsEnabled = false;
        Cursor = Cursors.Wait;
        Status.Text = Working;
        try { await work(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Visual VMs", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally
        {
            if (Status.Text == Working) Status.Text = "";
            busy = false;
            MainMenu.IsEnabled = Board.IsEnabled = true;
            Cursor = null;
        }
    }

    bool Confirm(string text) => MessageBox.Show(this, text, "Visual VMs", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    void Error(string text) => MessageBox.Show(this, text, "Visual VMs", MessageBoxButton.OK, MessageBoxImage.Warning);

    /// <summary>Small modal window built in code: text, optional body, a row of buttons and "Отмена".</summary>
    Window Dialog(string text, UIElement? body, params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 10, 0, 0) };
        foreach (var b in buttons) { b.MinWidth = 80; b.Margin = new(8, 0, 0, 0); row.Children.Add(b); }
        row.Children.Add(new Button { Content = "Отмена", IsCancel = true, Width = 80, Margin = new(8, 0, 0, 0) });
        var panel = new StackPanel { Margin = new(12), MinWidth = 300, Children = { new TextBlock { Text = text } } };
        if (body != null) panel.Children.Add(body);
        panel.Children.Add(row);
        return new Window
        {
            Title = "Visual VMs", Icon = Icon, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel,
        };
    }

    string? Prompt(string text)
    {
        var tb = new TextBox { Margin = new(0, 6, 0, 0), Width = 300 };
        var ok = new Button { Content = "OK", IsDefault = true };
        var w = Dialog(text, tb, ok);
        ok.Click += (_, _) => w.DialogResult = true;
        w.Loaded += (_, _) => tb.Focus();
        return w.ShowDialog() == true ? tb.Text.Trim() : null;
    }

    /// <summary>Index of the pressed button, or null on cancel.</summary>
    int? Choose(string text, string[] buttons)
    {
        int? result = null;
        var bs = buttons.Select((t, i) => new Button { Content = t, IsDefault = i == 0, Padding = new(10, 2, 10, 2) }).ToArray();
        var w = Dialog(text, null, bs);
        for (int i = 0; i < bs.Length; i++)
        {
            int k = i;
            bs[i].Click += (_, _) => { result = k; w.DialogResult = true; };
        }
        w.ShowDialog();
        return result;
    }

    // ---- interaction ----

    object? HitTag(object source)
    {
        for (var d = source as DependencyObject; d != null && d != Board; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is FrameworkElement { Tag: { } t }) return t;
        return null;
    }

    static bool IsDevice(object? t) => t is VmNode or HubNode || t == InternetKey;

    void SetMode(Mode m, string status = "")
    {
        mode = m;
        Status.Text = status;
        if (m == Mode.Idle && rubber != null) { Board.Children.Remove(rubber); rubber = null; cableFrom = null; }
    }

    void StartCable(object from)
    {
        cableFrom = from;
        var c = Center(from);
        rubber = new Line { X1 = c.X, Y1 = c.Y, X2 = c.X, Y2 = c.Y, Stroke = Brushes.DimGray, StrokeThickness = 2, StrokeDashArray = { 4, 3 }, IsHitTestVisible = false };
        Board.Children.Add(rubber);
        SetMode(Mode.Cable, "Выберите второе устройство (Esc — отмена)");
    }

    async void Board_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(Board);
        var t = HitTag(e.OriginalSource);
        switch (mode)
        {
            case Mode.Idle when e.ClickCount == 2 && t is VmNode vm:
                drag = null;
                Board.ReleaseMouseCapture();
                await OpenConsole(vm);
                break;
            case Mode.Idle when IsDevice(t):
                (drag, dragStart, dragMoved, dragOffset) = (t, p, false, p - Center(t!));
                Board.CaptureMouse();
                break;
            case Mode.PickSource when IsDevice(t):
                StartCable(t!);
                break;
            case Mode.Cable when IsDevice(t):
                await Connect(cableFrom!, t!);
                break;
            case Mode.PickConnection when t is Edge edge:
                SetMode(Mode.Idle);
                await RemoveEdge(edge);
                break;
            case Mode.PickConnection when t is HubNode hub:
                SetMode(Mode.Idle);
                await RemoveHub(hub);
                break;
        }
    }

    void Board_MouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Board);
        if (rubber != null) (rubber.X2, rubber.Y2) = (p.X, p.Y);
        if (drag == null || e.LeftButton != MouseButtonState.Pressed) return;
        if (!dragMoved && (p - dragStart).Length < 4) return;
        dragMoved = true;
        SetCenter(drag, p - dragOffset);
        Redraw();
    }

    void Board_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // opened on button-up so the release cannot click a menu item
        if (mode == Mode.PickDelete && HitTag(e.OriginalSource) is VmNode vm)
        {
            SetMode(Mode.Idle);
            new ContextMenu { ItemsSource = DeleteItems(vm), PlacementTarget = Board, IsOpen = true };
            return;
        }
        if (drag == null) return;
        Board.ReleaseMouseCapture();
        if (dragMoved) MarkDirty();
        else if (drag is HubNode h) StartCable(h); // a click on a hub starts a cable from it
        drag = null;
    }

    void Board_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (mode != Mode.Idle) { SetMode(Mode.Idle); return; }
        menuPoint = e.GetPosition(Board);
        var t = HitTag(e.OriginalSource);
        var items = t switch
        {
            VmNode vm => new[]
            {
                Item("Включить", () => Busy(async () => { await Hv.Start(vm); running.Add(vm.Id); UpdateDots(); })),
                Item("Выключить", () => Confirm($"Выключить {vm.Name}? Мягко, при неудаче — принудительно.") ? Busy(() => Hv.StopSoftThenHard(vm)) : Task.CompletedTask),
                Item("Открыть консоль", () => OpenConsole(vm)),
                Sub("Удалить", DeleteItems(vm)),
            },
            HubNode hub => new[] { Item("Удалить сегмент", () => RemoveHub(hub)) },
            Edge edge => new[] { Item("Удалить подключение", () => RemoveEdge(edge)) },
            null => CanvasMenu(),
            _ => Array.Empty<MenuItem>(),
        };
        if (items.Length > 0) new ContextMenu { ItemsSource = items, PlacementTarget = Board, IsOpen = true };
    }

    MenuItem[] CanvasMenu() => new[]
    {
        Item("Создать вм", CreateVm),
        Item("Добавить вм", AddVms),
        Item("Удалить вм", () => { SetMode(Mode.PickDelete, "Выберите ВМ (Esc — отмена)"); return Task.CompletedTask; }),
        Sub("Сеть вм", new[]
        {
            Item("Соединить напрямую", () => { SetMode(Mode.PickSource, "Выберите первое устройство (Esc — отмена)"); return Task.CompletedTask; }),
            Item("Соединить несколько", NewHub),
            Item("Удалить подключение", () => { SetMode(Mode.PickConnection, "Выберите подключение (Esc — отмена)"); return Task.CompletedTask; }),
        }),
    };

    static MenuItem Item(string header, Func<Task> click)
    {
        var m = new MenuItem { Header = header };
        m.Click += async (_, _) => await click();
        return m;
    }

    static MenuItem Sub(string header, MenuItem[] items) => new() { Header = header, ItemsSource = items };

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && mode != Mode.Idle) { SetMode(Mode.Idle); e.Handled = true; }
        else if (e.Key == Key.F5 && !busy) { _ = Resync(); e.Handled = true; }
    }

    // ---- actions ----

    async Task OpenConsole(VmNode vm)
    {
        bool on = running.Contains(vm.Id);
        // VirtualBox can only show a VM window by starting the VM
        if (scheme.Platform == Platform.VirtualBox && !on && !Confirm("ВМ выключена. Включить и открыть окно?")) return;
        await Busy(async () => { if (await Hv.OpenConsole(vm, on) is { } note) Status.Text = note; });
    }

    async Task CreateVm()
    {
        var (s, hv, at) = (scheme, Hv, menuPoint);
        if (!hv.Installed) { Error($"{hv.Title} не установлен — действие недоступно"); return; }
        string root;
        try { root = await hv.DefaultVmPath(); }
        catch (Exception ex) { Error($"Не удалось узнать папку ВМ {hv.Title}: " + ex.Message); return; }
        if (s != scheme) return;
        var d = new CreateVmWindow(s.Platform, root) { Owner = this };
        if (d.ShowDialog() != true) return;
        var r = d.Request!;
        await Busy(async () =>
        {
            var vm = await hv.CreateVm(r);
            vm.Purpose = r.Purpose;
            SetCenter(vm, at);
            s.Vms.Add(vm);
            MarkDirty();
            if (s.Platform == Platform.VirtualBox) Status.Text = "ВМ создана. Двойной щелчок — включить и открыть окно";
        });
        await Resync();
    }

    async Task AddVms()
    {
        var (s, hv, at) = (scheme, Hv, menuPoint);
        var have = s.Vms.Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<(string Name, string Id)> list;
        try { list = (await hv.ReadInventory()).Where(x => !have.Contains(x.Id)).DistinctBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToList(); }
        catch (Exception ex) { Error($"Не удалось прочитать список ВМ {hv.Title}: " + ex.Message); return; }
        if (s != scheme) return;
        if (list.Count == 0) { Error($"В {hv.Title} нет ВМ, которых ещё нет на схеме"); return; }
        var d = new AddVmsWindow(list) { Owner = this };
        if (d.ShowDialog() != true) return;
        int cols = (int)Math.Ceiling(Math.Sqrt(d.Result.Count));
        for (int i = 0; i < d.Result.Count; i++)
        {
            var vm = hv.NewNode(d.Result[i].Id);
            vm.Purpose = d.Result[i].Purpose;
            SetCenter(vm, new(at.X + i % cols * 140, at.Y + i / cols * 140));
            s.Vms.Add(vm);
        }
        MarkDirty();
        await Resync();
    }

    MenuItem[] DeleteItems(VmNode vm) => new[]
    {
        Item("Убрать со схемы", async () =>
        {
            if (!Confirm($"Убрать {vm.Name} со схемы? ВМ останется в {Hv.Title}.")) return;
            scheme.Vms.Remove(vm);
            MarkDirty();
            await Resync();
        }),
        Item("Удалить с диска", async () =>
        {
            var disks = scheme.Platform == Platform.VirtualBox ? " вместе с подключёнными дисками (даже общими с другими ВМ)" : "";
            if (!Confirm($"Удалить {vm.Name} с диска{disks} безвозвратно? Включённая ВМ будет выключена.")) return;
            await Busy(async () =>
            {
                var left = await Hv.DeleteVm(vm);
                scheme.Vms.Remove(vm);
                MarkDirty();
                if (left != null) Status.Text = $"Удалите «{vm.Name}» из библиотеки {Hv.Title} вручную ({left})";
            });
            await Resync();
        }),
    };

    /// <summary>Segment key by name; warns when the Workstation GUI may overwrite preferences.ini.</summary>
    string EnsureSegment(string name)
    {
        bool gui = Hv.GuiRunning;
        var id = Hv.EnsureSegment(name, out bool wrote);
        if (wrote && gui) Status.Text = GuiWarning;
        return id;
    }

    /// <summary>Returns false if the user cancelled.</summary>
    async Task<bool> Apply(List<(VmNode Vm, Action<INics> Edit)> edits)
    {
        bool gui = Hv.GuiRunning, ok;
        try { ok = await Hv.ApplyAsync(edits); }
        finally { await Resync(); }
        if (ok && gui) Status.Text = (Status.Text is "" or Working ? "" : Status.Text + ". ") + VmxGuiWarning;
        return ok;
    }

    async Task Connect(object a, object b)
    {
        if (a == b || (a is not VmNode && b is not VmNode)) { Status.Text = "Нельзя соединить — выберите другое устройство (Esc — отмена)"; return; }
        var vm = a as VmNode ?? (VmNode)b;
        var other = a is VmNode ? b : a;
        if (vm.Missing || other is VmNode { Missing: true }) { Status.Text = "Нельзя соединить: ВМ не найдена (Esc — отмена)"; return; }
        SetMode(Mode.Idle);
        if (other is VmNode vm2)
        {
            if (vm.Nics.Where(n => n.IsSegment).Any(n => vm2.Nics.Where(m => m.IsSegment).Any(m => string.Equals(m.Net, n.Net, StringComparison.OrdinalIgnoreCase)))) { Error("Уже соединены"); return; }
            string seg;
            try { seg = Topology.FreeSegmentName($"{vm.Name}-{vm2.Name}", await Hv.Segments(scheme.Vms)); }
            catch (Exception ex) { Error("Не удалось прочитать список сегментов: " + ex.Message); return; }
            if (scheme.Platform == Platform.VirtualBox && !Vbox.IsIntnetName(seg)) { Error($"Имя сегмента слишком длинное/недопустимо: {seg}"); return; }
            if (!Confirm($"Соединить {vm.Name} и {vm2.Name} (сегмент {seg})?")) return;
            await Busy(async () =>
            {
                var id = EnsureSegment(seg);
                await Apply(new() { (vm, k => k.AddNic("pvn", id)), (vm2, k => k.AddNic("pvn", id)) });
            });
        }
        else if (other is HubNode hub)
        {
            if (vm.Nics.Any(n => n.IsSegment && string.Equals(n.Net, hub.PvnId, StringComparison.OrdinalIgnoreCase))) Error("Уже подключена");
            else if (Confirm($"Подключить {vm.Name} к сегменту {hub.Name}?"))
                await Busy(() => Apply(new() { (vm, k => k.AddNic("pvn", hub.PvnId)) }));
        }
        else if (vm.Nics.Any(n => n.IsCloud)) Error("Уже подключена к Интернету");
        else if (Confirm($"Подключить {vm.Name} к Интернету (NAT)?"))
            await Busy(() => Apply(new() { (vm, k => k.AddNic("nat")) }));
    }

    async Task RemoveEdge(Edge edge)
    {
        var label = edge.Kind == EdgeKind.Nat ? "NAT" : edge.Hub?.Name ?? Topology.SegmentName(edge.PvnId!, segments);
        var names = string.Join(", ", edge.Ends.Select(x => x.Vm.Name).Distinct());
        if (!Confirm($"Удалить подключение {label} ({names})?")) return;
        await Busy(() => Apply(edge.Ends.Select(x => (x.Vm, (Action<INics>)(k =>
        {
            // the VM may have changed since the last refresh: never remove a different adapter
            var nic = k.Nics().FirstOrDefault(n => n.Index == x.Nic);
            bool same = nic != null && (edge.Kind == EdgeKind.Nat ? nic.IsCloud : nic.IsSegment && string.Equals(nic.Net, edge.PvnId, StringComparison.OrdinalIgnoreCase));
            if (!same) throw new InvalidOperationException($"Сеть ВМ {x.Vm.Name} изменилась — нажмите F5 и повторите");
            k.RemoveNic(x.Nic);
        }))).ToList()));
    }

    async Task RemoveHub(HubNode hub)
    {
        bool Uses(Nic n) => n.IsSegment && string.Equals(n.Net, hub.PvnId, StringComparison.OrdinalIgnoreCase);
        var vms = scheme.Vms.Where(v => v.Nics.Any(Uses)).ToList();
        if (!Confirm($"Удалить сегмент {hub.Name} и его адаптеры у {vms.Count} ВМ?")) return;
        await Busy(async () =>
        {
            if (vms.Count > 0 && !await Apply(vms.Select(v => (v, (Action<INics>)(k =>
                {
                    foreach (var n in k.Nics().Where(Uses)) k.RemoveNic(n.Index);
                }))).ToList())) return;
            scheme.Hubs.Remove(hub);
            MarkDirty();
        });
        await Resync();
    }

    async Task NewHub()
    {
        var name = Prompt("Имя сегмента");
        if (name == null) return;
        if (name.IndexOf('|') >= 0 || !Vbox.IsIntnetName(name)) { Error("Укажите имя сегмента до 100 символов, без символов \" и |, не начинающееся с -"); return; }
        if (scheme.Hubs.Any(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) { Error("Сегмент с таким именем уже есть на схеме"); return; }
        await Busy(async () =>
        {
            var id = EnsureSegment(name);
            if (scheme.Hubs.Any(h => h.PvnId.Equals(id, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("Этот сегмент уже есть на схеме");
            scheme.Hubs.Add(new HubNode { Name = name, PvnId = id, X = menuPoint.X, Y = menuPoint.Y });
            MarkDirty();
            await Resync();
        });
    }

    // ---- files ----

    async Task OpenScheme(string file, bool startup = false)
    {
        try { scheme = Scheme.Load(file); }
        catch (Exception ex)
        {
            (scheme, path, dirty) = (DefaultScheme(), null, false);
            // forget the broken file so the error is not repeated on every start
            if (startup)
                try { File.Delete(LastPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            UpdateTitle();
            await Resync();
            Error($"Не удалось открыть {file}: {ex.Message}");
            return;
        }
        path = file;
        dirty = false;
        RememberPath();
        // self-heal: the Workstation GUI may have dropped our segment names from preferences.ini
        var none = new Dictionary<string, string>();
        if (scheme.Platform == Platform.Vmware && !VmwareHv.GuiRunning)
            foreach (var h in scheme.Hubs.Where(h => h.Name != Topology.SegmentName(h.PvnId, none)))
                try { VmwareHv.EnsureSegment(h.Name, h.PvnId); }
                catch (Exception ex) { Status.Text = "preferences.ini: " + ex.Message; }
        UpdateTitle();
        await Resync();
    }

    void RememberPath()
    {
        Directory.CreateDirectory(IOPath.GetDirectoryName(LastPath)!);
        File.WriteAllText(LastPath, path);
    }

    bool Save()
    {
        if (path == null) return SaveAs();
        try { scheme.Save(path); }
        catch (Exception ex) { Error(ex.Message); return false; }
        dirty = false;
        UpdateTitle();
        return true;
    }

    bool SaveAs()
    {
        var d = new SaveFileDialog { Filter = "Схема Visual VMs (*.vvm)|*.vvm", DefaultExt = ".vvm" };
        if (d.ShowDialog(this) != true) return false;
        path = d.FileName;
        if (!Save()) return false;
        RememberPath();
        return true;
    }

    /// <summary>Returns false if the user cancelled.</summary>
    bool AskSave()
    {
        if (!dirty) return true;
        return MessageBox.Show(this, "Сохранить изменения?", "Visual VMs", MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => Save(),
            MessageBoxResult.No => true,
            _ => false,
        };
    }

    async void New_Click(object sender, RoutedEventArgs e)
    {
        if (!AskSave()) return;
        var installed = new IHypervisor[] { VmwareHv, VboxHv }.Where(h => h.Installed).ToList();
        // neither found: a VMware scheme still shows existing .vmx files; Resync puts "не установлен" in the status bar
        var pick = installed.Count <= 1 ? 0 : Choose("Платформа новой схемы (одна схема — одна платформа):", installed.Select(h => h.Title).ToArray());
        if (pick == null) return;
        SetMode(Mode.Idle);
        (scheme, path, dirty) = (new() { Platform = installed.Count > 0 && installed[pick.Value] == VboxHv ? Platform.VirtualBox : Platform.Vmware }, null, false);
        UpdateTitle();
        await Resync();
    }

    async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (!AskSave()) return;
        var d = new OpenFileDialog { Filter = "Схема Visual VMs (*.vvm)|*.vvm" };
        if (d.ShowDialog(this) != true) return;
        SetMode(Mode.Idle);
        await OpenScheme(d.FileName);
    }

    void Save_Click(object sender, RoutedEventArgs e) => Save();

    void SaveAs_Click(object sender, RoutedEventArgs e) => SaveAs();

    void Refresh_Click(object sender, RoutedEventArgs e) => _ = Resync();

    void Labels_Click(object sender, RoutedEventArgs e)
    {
        settings = settings with { AdapterLabels = LabelsItem.IsChecked };
        try { settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status.Text = "Не удалось сохранить настройки: " + ex.Message; }
        Redraw();
    }

    void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (busy || !AskSave()) e.Cancel = true;
    }
}
