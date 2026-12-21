// Glass.cs - Apple-style "Liquid Glass" card for PodPC.
//
// The screen behind the card is captured (the card is excluded from capture), then in one pass
// on a worker thread: blurred, refracted at the rim like the bevel of a lens (with slight
// chromatic fringing), saturated, tinted light/dark to suit the backdrop, given a top sheen
// and a pixel-crisp specular rim. The UI thread only uploads the finished bitmap, so
// animations stay smooth. Static backdrops are detected and not re-processed.
// The card's visual tree is built once and updated in place.
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SD = System.Drawing;

class Tile
{
    // One battery tile: ring + glyph, percentage, and a label that says where the bud is.
    // A bud that has just moved (out of the case, into an ear...) lifts on a spring, gets a soft blue halo
    // pulse and a label naming the change ("Left · Out of case"); the other tiles step back while it does.
    public readonly StackPanel Root = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
    readonly Ellipse track = new Ellipse { StrokeThickness = 5 };
    readonly Path glow = new Path { StrokeThickness = 11, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    readonly Path ring = new Path { StrokeThickness = 5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    readonly Ellipse halo = new Ellipse { StrokeThickness = 2, Opacity = 0, IsHitTestVisible = false };
    readonly Ellipse focusDisc = new Ellipse { Opacity = 0, IsHitTestVisible = false };
    readonly Border ear;
    readonly UIElement glyph;
    readonly TextBlock pct = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI") };
    readonly TextBlock bolt = new TextBlock { Text = "\uE945", FontSize = 12, Margin = new Thickness(0, 3, 3, 0), FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") };
    readonly TextBlock label = new TextBlock { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 0), FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI") };
    readonly TranslateTransform lift = new TranslateTransform();
    readonly ScaleTransform haloScale = new ScaleTransform(1, 1, 33, 33);
    readonly string name;
    readonly bool isCase;
    string sig;
    int loc = -2;                    // -1 unknown, 0 out, 1 in ear, 2 in case
    string moveText; DateTime movedAt = DateTime.MinValue;
    public bool Focused { get { return (DateTime.Now - movedAt).TotalSeconds < 4; } }
    static readonly Color Green = Color.FromRgb(52, 199, 89), Red = Color.FromRgb(255, 69, 58), Blue = Color.FromRgb(10, 132, 255);

    // over-ear headphones (AirPods Max): "On head" / "Off head" / "In Smart Case" instead of ear and case words
    readonly bool overEar;

    public Tile(string name, UIElement glyph, bool isCase, bool overEar = false, double scale = 1)
    {
        this.name = name; this.glyph = glyph; this.isCase = isCase; this.overEar = overEar;
        var g = new Grid { Width = 66, Height = 66 };
        if (scale != 1) g.LayoutTransform = new ScaleTransform(scale, scale);
        halo.RenderTransform = haloScale;
        g.Children.Add(focusDisc); g.Children.Add(halo);
        g.Children.Add(track); g.Children.Add(glow); g.Children.Add(ring);
        var gh = new Grid(); gh.Children.Add(glyph); gh.RenderTransform = lift;
        g.Children.Add(gh);
        ear = new Border
        {
            Width = 15, Height = 15, CornerRadius = new CornerRadius(7.5), Background = new SolidColorBrush(Blue),
            BorderBrush = Brushes.White, BorderThickness = new Thickness(1.5), Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 1, 0),
            Child = new TextBlock { Text = "\uE767", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 7, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        g.Children.Add(ear);
        Root.Children.Add(g);
        var pr = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), Height = 21 };
        bolt.Foreground = new SolidColorBrush(Green);
        pr.Children.Add(bolt); pr.Children.Add(pct);
        Root.Children.Add(pr);
        Root.Children.Add(label);
    }

    string Where(int l)
    {
        if (overEar) return l == 1 ? "On head" : l == 0 ? "Off head" : l == 2 ? "In Smart Case" : "";
        return l == 1 ? "In ear" : l == 0 ? "Out" : l == 2 ? "In case" : "";
    }
    string Move(int from, int to)
    {
        if (overEar)
        {
            if (to == 1) return "On head";
            if (to == 2) return "In Smart Case";
            if (to == 0) return from == 2 ? "Out of Smart Case" : "Off head";
            return "";
        }
        if (to == 1) return "In ear";
        if (to == 2) return "In case";
        if (to == 0) return from == 2 ? "Out of case" : from == 1 ? "Out of ear" : "Out";
        return "";
    }

    // p: percent (-1 unknown); loc: where the bud is (ignored for the case); detail: extra word for the case ("Open")
    public void Set(int p, bool charging, int newLoc, string detail, bool stale, bool light, Brush fg, Brush fg2, Brush trackB, bool animate)
    {
        bool moved = !isCase && newLoc >= 0 && loc >= 0 && newLoc != loc;
        if (moved) { moveText = Move(loc, newLoc); movedAt = DateTime.Now; }
        bool focus = Focused;
        string s = p + "|" + charging + "|" + newLoc + "|" + detail + "|" + stale + "|" + light + "|" + focus;
        int prevLoc = loc;
        if (!isCase && newLoc != -2) loc = newLoc;
        if (s == sig && !moved) return;
        sig = s;
        track.Stroke = trackB;
        bool inCase = !isCase && loc == 2;
        if (p >= 0)
        {
            double f = Math.Max(0.002, Math.Min(0.998, p / 100.0)), rr = 30.5, c = 33, a = f * 2 * Math.PI;
            var fig = new PathFigure { StartPoint = new Point(c, c - rr) };
            fig.Segments.Add(new ArcSegment(new Point(c + rr * Math.Sin(a), c - rr * Math.Cos(a)), new Size(rr, rr), 0, f > 0.5, SweepDirection.Clockwise, true));
            var geo = new PathGeometry(); geo.Figures.Add(fig); geo.Freeze();
            var col = p <= 20 ? Red : Green;
            bool dim = stale || inCase;
            ring.Data = geo; glow.Data = geo;
            ring.Stroke = new SolidColorBrush(dim ? Color.FromArgb(0x80, col.R, col.G, col.B) : col);
            glow.Stroke = new SolidColorBrush(Color.FromArgb(dim ? (byte)0 : (byte)0x30, col.R, col.G, col.B));
            ring.Visibility = glow.Visibility = Visibility.Visible;
        }
        else ring.Visibility = glow.Visibility = Visibility.Collapsed;
        pct.Text = p >= 0 ? p + "%" : "";
        pct.Foreground = stale || inCase ? fg2 : fg;
        bolt.Visibility = charging && p >= 0 ? Visibility.Visible : Visibility.Collapsed;
        ear.Visibility = !isCase && loc == 1 ? Visibility.Visible : Visibility.Collapsed;

        // label: "Left · In ear" / "Left · Out of case" (just moved, in blue) / "Case · Open"
        string state = isCase ? detail : (focus && moveText != null ? moveText : Where(loc));
        label.Text = string.IsNullOrEmpty(state) ? name : string.IsNullOrEmpty(name) ? state : name + " \u00B7 " + state;
        label.Foreground = focus ? new SolidColorBrush(light ? Color.FromRgb(0, 113, 227) : Color.FromRgb(64, 156, 255)) : fg2;
        label.FontWeight = focus ? FontWeights.SemiBold : FontWeights.Normal;

        // glyph: lifted when out, resting when in the ear, sunk and faded when back in the case
        double y = isCase ? 0 : loc == 0 ? -4 : loc == 2 ? 3 : 0;
        double op = isCase ? 1 : loc == 2 ? 0.45 : 1;
        focusDisc.Fill = new SolidColorBrush(light ? Color.FromArgb(0x16, 10, 132, 255) : Color.FromArgb(0x26, 64, 156, 255));
        halo.Stroke = new SolidColorBrush(light ? Color.FromRgb(0, 113, 227) : Color.FromRgb(64, 156, 255));
        if (animate && moved)
        {
            var spring = new ElasticEase { Oscillations = 1, Springiness = 6, EasingMode = EasingMode.EaseOut };
            lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y + (prevLoc == 2 ? 6 : -3), y, TimeSpan.FromMilliseconds(620)) { EasingFunction = spring });
            glyph.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(op, TimeSpan.FromMilliseconds(260)));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            haloScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1.28, TimeSpan.FromMilliseconds(900)) { EasingFunction = ease });
            haloScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1.28, TimeSpan.FromMilliseconds(900)) { EasingFunction = ease });
            halo.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.75, 0, TimeSpan.FromMilliseconds(900)) { EasingFunction = ease });
        }
        else if (!animate)
        {
            lift.BeginAnimation(TranslateTransform.YProperty, null); lift.Y = y;
            glyph.BeginAnimation(UIElement.OpacityProperty, null); glyph.Opacity = op;
        }
        else
        {
            lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            glyph.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(op, TimeSpan.FromMilliseconds(260)));
        }
        double fd = focus ? 1 : 0;
        if (animate) focusDisc.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(fd, TimeSpan.FromMilliseconds(focus ? 200 : 500)));
        else { focusDisc.BeginAnimation(UIElement.OpacityProperty, null); focusDisc.Opacity = fd; }
    }

    // the other tiles step back while one bud has the spotlight
    public void SetDimmed(bool dim, bool animate)
    {
        double o = dim ? 0.5 : 1;
        if (animate) Root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(o, TimeSpan.FromMilliseconds(dim ? 220 : 450)));
        else { Root.BeginAnimation(UIElement.OpacityProperty, null); Root.Opacity = o; }
    }
}

class Popup : Window
{
    public event Action PrimaryClicked, AutoClicked;
    public event Action<int> ModeClicked;          // 1 off, 2 noise cancellation, 3 transparency, 4 adaptive

    // noise control (only with the AAP service)
    readonly Border modesBg = new Border();
    readonly Border[] modeBtn = new Border[4];
    readonly TextBlock[] modeTxt = new TextBlock[4];
    bool modesOn; int modeShown = -1;

    const double GW = 388;   // card width (DIP)
    const double M = 36;     // transparent margin for the shadow
    const double R = 30;     // corner radius

    readonly DispatcherTimer hideTimer = new DispatcherTimer(), glassTimer = new DispatcherTimer();
    readonly Grid outer = new Grid(), card = new Grid();
    readonly Border shadowLayer = new Border(), glassLayer = new Border(), host = new Border();
    readonly ScaleTransform zoom = new ScaleTransform(1, 1);

    // content (built once, updated in place)
    readonly TextBlock title = new TextBlock { FontSize = 17, FontWeight = FontWeights.SemiBold };
    readonly TextBlock status = new TextBlock { FontSize = 13 };
    readonly Ellipse dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(1, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock hint = new TextBlock { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 9, 0, 0) };
    readonly Border chip = new Border(), btn = new Border();
    readonly TextBlock chipText = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock btnText = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly Tile left, right, caseT;
    // AirPods Max: one large tile in place of left / right / case
    Tile maxT; Grid batteryRow; bool overEar, noAdaptive;
    public string PreviewTitle = "AirPods Pro";

    WriteableBitmap wb; int wbW, wbH;
    byte[] lastRaw; int lastRawW, lastRawH; long lastHash; bool lastLight;
    int shW, shH;
    volatile bool glassBusy;
    bool userOpened, light, excluded, hiding;
    double dpi = 1;
    bool onPc, auto;

    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);

    static readonly Color Green = Color.FromRgb(52, 199, 89), Blue = Color.FromRgb(0, 122, 255);

    public Popup()
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; Topmost = true; ShowInTaskbar = false; ShowActivated = false;
        Width = GW + 2 * M; SizeToContent = SizeToContent.Height;
        UseLayoutRounding = true; SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);

        outer.RenderTransform = zoom; outer.RenderTransformOrigin = new Point(0.5, 0.85);
        shadowLayer.IsHitTestVisible = false;
        outer.Children.Add(shadowLayer);
        card.Margin = new Thickness(M);
        glassLayer.CornerRadius = new CornerRadius(R); glassLayer.IsHitTestVisible = false;
        glassLayer.Background = new SolidColorBrush(Color.FromArgb(0xD8, 40, 40, 46));   // until the first frame
        card.Children.Add(glassLayer);
        host.Padding = new Thickness(22, 18, 22, 20);
        card.Children.Add(host);
        outer.Children.Add(card);
        Content = outer;

        // header
        var stack = new StackPanel();
        var head = new DockPanel();
        chip.Height = 26; chip.CornerRadius = new CornerRadius(13); chip.Padding = new Thickness(12, 0, 12, 0);
        chip.Cursor = Cursors.Hand; chip.VerticalAlignment = VerticalAlignment.Top; chip.Child = chipText; chip.BorderThickness = new Thickness(1);
        chip.MouseLeftButtonUp += delegate { if (AutoClicked != null) AutoClicked(); };
        Press(chip);
        DockPanel.SetDock(chip, Dock.Right); head.Children.Add(chip);
        var titles = new StackPanel();
        titles.Children.Add(title);
        var st = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
        st.Children.Add(dot); st.Children.Add(status);
        titles.Children.Add(st);
        head.Children.Add(titles);
        stack.Children.Add(head);
        // batteries
        left = new Tile("Left", Bud(true), false); right = new Tile("Right", Bud(false), false); caseT = new Tile("Case", CaseGlyph(), true);
        var row = new Grid { Margin = new Thickness(0, 18, 0, 16) };
        for (int i = 0; i < 3; i++) row.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(left.Root, 0); Grid.SetColumn(right.Root, 1); Grid.SetColumn(caseT.Root, 2);
        row.Children.Add(left.Root); row.Children.Add(right.Root); row.Children.Add(caseT.Root);
        stack.Children.Add(row);
        batteryRow = row;
        // noise control, like Control Centre's segmented picker
        var mg = new Grid();
        string[] labels = { "Off", "Noise Cancel", "Transparency", "Adaptive" };
        for (int i = 0; i < 4; i++)
        {
            mg.ColumnDefinitions.Add(new ColumnDefinition());
            int mode = i + 1;
            var t = new TextBlock { Text = labels[i], FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var b = new Border { Height = 26, CornerRadius = new CornerRadius(13), Cursor = Cursors.Hand, Child = t, Background = Brushes.Transparent };
            b.MouseLeftButtonUp += delegate { if (ModeClicked != null) ModeClicked(mode); };
            Grid.SetColumn(b, i); mg.Children.Add(b);
            modeBtn[i] = b; modeTxt[i] = t;
        }
        modesBg.Child = mg; modesBg.CornerRadius = new CornerRadius(16); modesBg.Padding = new Thickness(3);
        modesBg.Margin = new Thickness(0, 0, 0, 14); modesBg.Visibility = Visibility.Collapsed;
        stack.Children.Add(modesBg);
        // button
        btn.Height = 40; btn.CornerRadius = new CornerRadius(20); btn.Cursor = Cursors.Hand; btn.BorderThickness = new Thickness(1);
        BuildIndicator();
        var bc = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        bc.Children.Add(ind); bc.Children.Add(btnText);
        btn.Child = bc;
        btn.MouseLeftButtonUp += delegate { if (PrimaryClicked != null) PrimaryClicked(); };
        Press(btn);
        stack.Children.Add(btn);
        stack.Children.Add(hint);
        host.Child = stack;

        SourceInitialized += delegate
        {
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x80);            // tool window: no Alt+Tab
            excluded = SetWindowDisplayAffinity(h, 0x11);                    // WDA_EXCLUDEFROMCAPTURE
            var hs = HwndSource.FromHwnd(h);
            if (hs != null && hs.CompositionTarget != null) dpi = hs.CompositionTarget.TransformToDevice.M11;
        };
        hideTimer.Tick += delegate { if (!IsMouseOver) FadeOut(); };
        MouseEnter += delegate { hideTimer.Stop(); };
        MouseLeave += delegate { if (IsVisible && !hiding) { hideTimer.Stop(); hideTimer.Start(); } };
        Deactivated += delegate { if (userOpened) FadeOut(); };
        glassTimer.Interval = TimeSpan.FromMilliseconds(200);
        glassTimer.Tick += delegate { if (excluded && IsVisible && !hiding) KickGlass(false); };
        ApplyTheme();
    }

    static void Press(Border b)
    {
        b.RenderTransformOrigin = new Point(0.5, 0.5);
        b.MouseEnter += delegate { b.Opacity = 0.9; };
        b.MouseLeave += delegate { b.Opacity = 1; b.RenderTransform = null; };
        b.MouseLeftButtonDown += delegate { b.RenderTransform = new ScaleTransform(0.97, 0.97); };
        b.MouseLeftButtonUp += delegate { b.RenderTransform = null; };
    }

    // ------------------------------------------------------------------ show / hide
    public void ShowNear(bool byUser) { ShowNear(byUser, 6); }

    public void ShowNear(bool byUser, double seconds)
    {
        if (!byUser && !IsVisible && FullScreenBusy()) return;
        if (byUser) userOpened = true;
        bool wasHidden = !IsVisible || hiding || Opacity < 0.05;
        hiding = false;
        if (!IsVisible) { Opacity = 0; Show(); }
        UpdateLayout();
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - 12 - GW - M;
        Top = wa.Bottom - 12 - (ActualHeight - M);
        EnsureShadow();
        KickGlass(wb == null);                    // very first frame is done synchronously
        if (byUser) Activate();
        if (wasHidden)
        {
            userOpened = byUser;
            BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
            var spring = new ElasticEase { Oscillations = 1, Springiness = 7, EasingMode = EasingMode.EaseOut };
            zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(520)) { EasingFunction = spring });
            zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(520)) { EasingFunction = spring });
        }
        glassTimer.Start();
        hideTimer.Stop(); hideTimer.Interval = TimeSpan.FromSeconds(seconds); hideTimer.Start();
    }

    public void HideIn(double seconds)
    {
        if (!IsVisible || hiding) return;
        hideTimer.Stop(); hideTimer.Interval = TimeSpan.FromSeconds(seconds); hideTimer.Start();
    }

    // Full-screen game, video or presentation in front: don't pop up on our own (Windows' own
    // "busy" state, the same one that holds back notifications).
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    public static bool FullScreenBusy()
    {
        int st; if (SHQueryUserNotificationState(out st) != 0) return false;
        return st == 2 || st == 3 || st == 4;     // QUNS_BUSY, QUNS_RUNNING_D3D_FULL_SCREEN, QUNS_PRESENTATION_MODE
    }

    public void FadeOut()
    {
        hideTimer.Stop();
        if (!IsVisible || hiding) return;
        hiding = true;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        a.Completed += delegate { if (hiding) { Hide(); glassTimer.Stop(); hiding = false; userOpened = false; } };
        BeginAnimation(OpacityProperty, a);
    }

    // ------------------------------------------------------------------ content updates
    Brush Fg { get { return new SolidColorBrush(light ? Color.FromRgb(29, 29, 31) : Colors.White); } }
    Brush Fg2 { get { return new SolidColorBrush(light ? Color.FromArgb(0xA0, 30, 30, 34) : Color.FromArgb(0xB0, 255, 255, 255)); } }
    Brush Track { get { return new SolidColorBrush(light ? Color.FromArgb(0x1E, 0, 0, 0) : Color.FromArgb(0x30, 255, 255, 255)); } }

    PodState lastS; int lastCase = -1, lastL = -1, lastR = -1; Color lastDot;
    DispatcherTimer focusTimer; bool previewing;

    // debug: render the card over a sample backdrop to a PNG (no screen capture, no animation)
    public void SavePreview(string path, PodState s, string statusText, ImageSource backdrop)
    {
        previewing = true;
        Render(PreviewTitle, statusText, Green, s, s != null ? s.Case : -1, false, true, "Ctrl + Alt + A to switch");
        double W = GW + 2 * M;
        outer.Measure(new Size(W, double.PositiveInfinity));
        double H = outer.DesiredSize.Height;
        outer.Arrange(new Rect(0, 0, W, H)); outer.UpdateLayout();
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(backdrop, new Rect(0, 0, W, H));
            // stand-in for the live glass: the backdrop blurred is approximated by a frosted tint
            dc.DrawRoundedRectangle(new SolidColorBrush(light ? Color.FromArgb(0xC8, 246, 246, 250) : Color.FromArgb(0xB8, 38, 38, 44)),
                new Pen(new SolidColorBrush(Color.FromArgb(0x50, 255, 255, 255)), 1), new Rect(M, M, GW, H - 2 * M), R, R);
        }
        int sc = 2;
        var bg = new RenderTargetBitmap((int)(W * sc), (int)(H * sc), 96 * sc, 96 * sc, PixelFormats.Pbgra32);
        bg.Render(dv);
        glassLayer.Background = Brushes.Transparent; shadowLayer.Background = null;
        bg.Render(outer);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bg));
        using (var f = System.IO.File.Create(path)) enc.Save(f);
    }
    public void SetLightForPreview(bool l) { light = l; ApplyTheme(); }

    // Switches the card to over-ear headphones: one big tile with the headphones drawn in their colour.
    public void SetOverEar(bool on, string colour, bool adaptive)
    {
        overEar = on; noAdaptive = on && !adaptive;
        if (on && maxT == null)
        {
            maxT = new Tile("", MaxGlyph(colour), false, true, 1.55);
            Grid.SetColumnSpan(maxT.Root, 3);
            batteryRow.Children.Add(maxT.Root);
        }
        left.Root.Visibility = right.Root.Visibility = caseT.Root.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (maxT != null) maxT.Root.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        UpdateValues(); UpdateModes();
    }

    public static void Previews(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        // a soft wallpaper-like backdrop
        var wall = new DrawingVisual();
        using (var dc = wall.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(38, 52, 92), Color.FromRgb(120, 64, 110), 35), null, new Rect(0, 0, 460, 520));
            dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb(0xA0, 255, 160, 90), Color.FromArgb(0, 255, 160, 90)), null, new Point(380, 120), 220, 220);
            dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb(0x90, 80, 170, 255), Color.FromArgb(0, 80, 170, 255)), null, new Point(60, 420), 260, 260);
        }
        var wb = new RenderTargetBitmap(460, 520, 96, 96, PixelFormats.Pbgra32); wb.Render(wall); wb.Freeze();
        Func<int, bool, int, bool, int, bool, bool, PodState> st = (l, lEar, r, rEar, c, both, lid) => new PodState
        {
            L = l, R = r, Case = c, LEar = lEar, REar = rEar, BothInCase = both, LidOpen = lid,
            LChg = both, RChg = both, CaseChg = false, At = DateTime.Now
        };
        foreach (bool lt in new[] { false, true })
        {
            string sfx = lt ? "-light" : "-dark";
            var p = new Popup(); p.SetLightForPreview(lt);
            p.SavePreview(System.IO.Path.Combine(dir, "1-case-open" + sfx + ".png"), st(80, false, 80, false, 50, true, true), "Case open", wb);
            p.SavePreview(System.IO.Path.Combine(dir, "2-left-out" + sfx + ".png"), st(80, false, -1, false, -1, false, true), "Left out of case", wb);
            p.SavePreview(System.IO.Path.Combine(dir, "3-left-in-ear" + sfx + ".png"), st(80, true, -1, false, -1, false, true), "Left in ear", wb);
            var q = new Popup(); q.SetLightForPreview(lt);
            var s4 = st(78, true, 80, false, 50, false, true); s4.RChg = true;
            q.SavePreview(System.IO.Path.Combine(dir, "4-left-only-settled" + sfx + ".png"), s4, "Left in ear \u00B7 Right in case", wb);
            var r = new Popup(); r.SetLightForPreview(lt);
            r.SavePreview(System.IO.Path.Combine(dir, "5-both-in-ear" + sfx + ".png"), st(78, true, 77, true, 50, false, false), "Connected to this PC", wb);
            // AirPods Max 2 (PRODUCT)RED: awake out of the Smart Case, then on the head, then charging
            foreach (string col in new[] { "red", "midnight" })
            {
                App.OverEar = true;
                var mx = new Popup(); mx.SetLightForPreview(lt); mx.SetOverEar(true, col, true); mx.PreviewTitle = "AirPods Max";
                Func<int, bool, bool, bool, PodState> ms = (b, head, sc, chg) => new PodState { L = b, R = b, LEar = head, REar = head, BothInCase = sc, LChg = chg, RChg = chg, Case = -1, At = DateTime.Now };
                mx.SavePreview(System.IO.Path.Combine(dir, "6-max-" + col + "-off-head" + sfx + ".png"), ms(90, false, false, false), "Nearby, not being worn", wb);
                mx.SavePreview(System.IO.Path.Combine(dir, "7-max-" + col + "-on-head" + sfx + ".png"), ms(90, true, false, false), "Connected to this PC", wb);
                mx.SavePreview(System.IO.Path.Combine(dir, "8-max-" + col + "-charging" + sfx + ".png"), ms(15, false, false, true), "Charging", wb);
                App.OverEar = false;
            }
        }
    }

    // ---- connect progress: spinning ring -> white disc with a green tick drawn in (Apple style)
    readonly Grid ind = new Grid { Width = 20, Height = 20, Margin = new Thickness(0, 0, 9, 0), Visibility = Visibility.Collapsed };
    Ellipse ringTrack, ringArc, okDisc; Path okTick;
    readonly RotateTransform spin = new RotateTransform(0, 10, 10);
    readonly ScaleTransform okScale = new ScaleTransform(0, 0, 10, 10);
    int phase;                                   // 0 normal, 1 connecting, 2 ready
    public int Phase { get { return phase; } }

    void BuildIndicator()
    {
        ringTrack = new Ellipse { Stroke = new SolidColorBrush(Color.FromArgb(0x55, 255, 255, 255)), StrokeThickness = 2.4 };
        // arc = 28% of the circumference, round caps, spun continuously
        ringArc = new Ellipse { Stroke = Brushes.White, StrokeThickness = 2.4, StrokeDashCap = PenLineCap.Round,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeDashArray = new DoubleCollection { 6.4, 30 }, RenderTransform = spin };
        okDisc = new Ellipse { Fill = Brushes.White, RenderTransform = okScale };
        okTick = new Path
        {
            Data = Geometry.Parse("M5.6,10.4 L8.7,13.4 L14.5,7.2"), Stroke = new SolidColorBrush(Green), StrokeThickness = 2.3,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            StrokeDashArray = new DoubleCollection { 6.2, 6.2 }, StrokeDashOffset = 6.2
        };
        ind.Children.Add(ringTrack); ind.Children.Add(ringArc); ind.Children.Add(okDisc); ind.Children.Add(okTick);
    }

    public void SetPhase(int p)
    {
        if (p == phase) return;
        phase = p;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (p == 1)
        {
            ind.Visibility = Visibility.Visible;
            ringTrack.Opacity = 1; ringArc.Opacity = 1; okDisc.Opacity = 1; okScale.ScaleX = okScale.ScaleY = 0;
            okTick.BeginAnimation(Shape.StrokeDashOffsetProperty, null); okTick.StrokeDashOffset = 6.2;
            spin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850)) { RepeatBehavior = RepeatBehavior.Forever });
            ind.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        }
        else if (p == 2)
        {
            ind.Visibility = Visibility.Visible;
            ringArc.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)));
            ringTrack.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)));
            var pop = new DoubleAnimation(0.4, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = new BackEase { Amplitude = 0.45, EasingMode = EasingMode.EaseOut } };
            okScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            okScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            okTick.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(6.2, 0, TimeSpan.FromMilliseconds(300)) { BeginTime = TimeSpan.FromMilliseconds(160), EasingFunction = ease });
        }
        else
        {
            spin.BeginAnimation(RotateTransform.AngleProperty, null);
            ind.Visibility = Visibility.Collapsed;
        }
        UpdateValues();
        if (IsVisible) btnText.BeginAnimation(OpacityProperty, new DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(220)));
        btn.Cursor = p == 1 ? Cursors.Arrow : Cursors.Hand;
    }
    public string PrimaryLabel;

    public void Render(string titleText, string statusText, Color dotColor, PodState s, int lastCaseVal, bool isOnPc, bool isAuto, string hintText)
    {
        title.Text = titleText;
        if (status.Text != statusText)
        {
            status.Text = statusText;
            if (IsVisible) status.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(220)));
        }
        lastDot = dotColor; dot.Fill = new SolidColorBrush(dotColor);
        hint.Text = hintText;
        lastS = s; lastCase = lastCaseVal; onPc = isOnPc; auto = isAuto;
        UpdateValues();
    }

    void UpdateValues()
    {
        var s = lastS;
        Brush fg = Fg, fg2 = Fg2, tr = Track;
        title.Foreground = fg; status.Foreground = fg2; hint.Foreground = fg2; hint.Opacity = 0.8;
        int caseVal = s != null && s.Case >= 0 ? s.Case : lastCase;
        // A bud in the case isn't the one broadcasting, so its battery is often missing from the advert:
        // show the last level we knew, faded, rather than a dash.
        if (s != null && s.L >= 0) lastL = s.L;
        if (s != null && s.R >= 0) lastR = s.R;
        int lv = s != null && s.L >= 0 ? s.L : lastL, rv = s != null && s.R >= 0 ? s.R : lastR;
        int ll = s == null ? -1 : App.Loc(s, true), rl = s == null ? -1 : App.Loc(s, false);
        bool anim = IsVisible && !previewing;
        bool lf = false, rf = false;
        if (overEar)
        {
            int bv = Math.Max(lv, rv);
            maxT.Set(bv, s != null && (s.LChg || s.RChg), ll, null, s == null || (s.L < 0 && s.R < 0), light, fg, fg2, tr, anim);
            lf = maxT.Focused;      // keeps the card refreshing until the "On head" highlight fades
        }
        else
        {
        left.Set(lv, s != null && s.LChg, ll, null, s == null || s.L < 0, light, fg, fg2, tr, anim);
        right.Set(rv, s != null && s.RChg, rl, null, s == null || s.R < 0, light, fg, fg2, tr, anim);
        caseT.Set(caseVal, s != null && s.CaseChg, -2, s != null && s.LidOpen && (ll == 2 || rl == 2 || s.BothInCase) ? "Open" : null,
            s == null || (s.Case < 0 && caseVal >= 0), light, fg, fg2, tr, anim);
        lf = left.Focused; rf = right.Focused;
        left.SetDimmed((rf && !lf), anim); right.SetDimmed((lf && !rf), anim); caseT.SetDimmed(lf || rf, anim);
        }
        if ((lf || rf) && focusTimer == null)
        {
            focusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.1) };
            focusTimer.Tick += delegate { focusTimer.Stop(); focusTimer = null; UpdateValues(); };
            focusTimer.Start();
        }
        // auto chip: tinted glass when on
        chipText.Text = auto ? "Auto" : "Manual";
        chipText.Foreground = auto ? Brushes.White : fg;
        chip.Background = auto ? GlassTint(Green, 0xC8) : Neutral();
        chip.BorderBrush = Rim();
        chip.ToolTip = auto ? "Auto-switch is on: click to turn off" : "Auto-switch is off: click to turn on";
        // primary button: blue tinted glass to take, clear glass to give back
        if (phase == 1) { btnText.Text = "Connecting\u2026"; btnText.Foreground = Brushes.White; btn.Background = GlassTint(Blue, 0xE0); }
        else if (phase == 2) { btnText.Text = "Ready \u00B7 press play"; btnText.Foreground = Brushes.White; btn.Background = GlassTint(Green, 0xD8); }
        else
        {
            btnText.Text = PrimaryLabel ?? (onPc ? "Send back to iPhone" : "Use on this PC");
            btnText.Foreground = onPc ? fg : Brushes.White;
            btn.Background = onPc ? Neutral() : GlassTint(Blue, 0xE0);
        }
        btn.BorderBrush = Rim();
    }

    Brush Neutral()
    {
        return new LinearGradientBrush(
            light ? Color.FromArgb(0x8C, 255, 255, 255) : Color.FromArgb(0x30, 255, 255, 255),
            light ? Color.FromArgb(0x60, 255, 255, 255) : Color.FromArgb(0x1A, 255, 255, 255), 90);
    }
    static Brush GlassTint(Color c, byte a)
    {
        return new LinearGradientBrush(new GradientStopCollection {
            new GradientStop(Color.FromArgb(a, (byte)Math.Min(255, c.R + 40), (byte)Math.Min(255, c.G + 40), (byte)Math.Min(255, c.B + 25)), 0),
            new GradientStop(Color.FromArgb((byte)(a - 0x18), c.R, c.G, c.B), 0.55),
            new GradientStop(Color.FromArgb((byte)(a - 0x10), (byte)(c.R * 0.85), (byte)(c.G * 0.85), (byte)(c.B * 0.9)), 1) }, 90);
    }
    static Brush Rim()
    {
        return new LinearGradientBrush(new GradientStopCollection {
            new GradientStop(Color.FromArgb(0xD0, 255, 255, 255), 0),
            new GradientStop(Color.FromArgb(0x14, 255, 255, 255), 0.4),
            new GradientStop(Color.FromArgb(0x14, 255, 255, 255), 0.7),
            new GradientStop(Color.FromArgb(0x70, 255, 255, 255), 1) }, new Point(0, 0), new Point(1, 1));
    }

    void ApplyTheme() { UpdateValues(); UpdateModes(); }

    public void SetModes(bool show, int mode)
    {
        if (show == modesOn && mode == modeShown) return;
        modesOn = show; modeShown = mode;
        UpdateModes();
    }
    void UpdateModes()
    {
        modesBg.Visibility = modesOn ? Visibility.Visible : Visibility.Collapsed;
        modesBg.Background = new SolidColorBrush(light ? Color.FromArgb(0x16, 0, 0, 0) : Color.FromArgb(0x1C, 255, 255, 255));
        modeBtn[3].Visibility = noAdaptive ? Visibility.Collapsed : Visibility.Visible;
        ((Grid)modeBtn[0].Parent).ColumnDefinitions[3].Width = noAdaptive ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        for (int i = 0; i < 4; i++)
        {
            bool on = modeShown == i + 1;
            modeBtn[i].Background = on ? new SolidColorBrush(light ? Colors.White : Color.FromArgb(0x40, 255, 255, 255)) : (Brush)Brushes.Transparent;
            modeTxt[i].Foreground = on ? Fg : Fg2;
            modeTxt[i].FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    // ------------------------------------------------------------------ glass pipeline
    void KickGlass(bool sync)
    {
        if (glassBusy) return;
        if (!excluded && IsVisible && Opacity > 0.01 && wb != null) return;   // can't see behind ourselves
        int x = (int)Math.Round(Left * dpi), y = (int)Math.Round(Top * dpi);
        int w = (int)Math.Ceiling(ActualWidth * dpi), h = (int)Math.Ceiling(ActualHeight * dpi);
        int gw = (int)Math.Round(card.ActualWidth * dpi), gh = (int)Math.Round(card.ActualHeight * dpi);
        int g0 = (int)Math.Round(M * dpi);
        if (w <= 0 || h <= 0 || gw <= 0 || gh <= 0) return;
        double d = dpi; bool lt = light;
        glassBusy = true;
        Action work = () =>
        {
            byte[] outp = null; double lum = -1; byte[] raw = null;
            try
            {
                raw = Capture(x + g0, y + g0, gw, gh);           // just the card
                long hash = Hash(raw, gw, gh);
                bool same = hash == lastHash && lt == lastLight && wbW == gw && wbH == gh;
                if (!same)
                {
                    outp = new byte[gw * gh * 4];
                    Process(raw, gw, gh, 0, 0, gw, gh, R * d, d, lt, outp, out lum);
                    lastHash = hash; lastLight = lt;
                }
            }
            catch { }
            Action apply = () =>
            {
                glassBusy = false;
                if (outp == null) return;
                if (wb == null || wbW != gw || wbH != gh)
                {
                    wb = new WriteableBitmap(gw, gh, 96 * d, 96 * d, PixelFormats.Pbgra32, null);
                    wbW = gw; wbH = gh;
                    glassLayer.Background = new ImageBrush(wb) { Stretch = Stretch.Fill };
                }
                wb.WritePixels(new Int32Rect(0, 0, gw, gh), outp, gw * 4, 0);
                bool nl = light ? lum > 0.48 : lum > 0.62;           // adaptive tint with hysteresis
                if (lum >= 0 && nl != light) { light = nl; ApplyTheme(); lastHash = 0; }
            };
            if (sync) apply(); else Dispatcher.BeginInvoke(apply);
        };
        if (sync) work(); else Task.Run(work);
    }

    static byte[] Capture(int x, int y, int w, int h)
    {
        var raw = new byte[w * h * 4];
        using (var bmp = new SD.Bitmap(w, h, SD.Imaging.PixelFormat.Format32bppArgb))
        {
            using (var g = SD.Graphics.FromImage(bmp)) g.CopyFromScreen(x, y, 0, 0, new SD.Size(w, h));
            var bd = bmp.LockBits(new SD.Rectangle(0, 0, w, h), SD.Imaging.ImageLockMode.ReadOnly, SD.Imaging.PixelFormat.Format32bppArgb);
            for (int row = 0; row < h; row++) Marshal.Copy(bd.Scan0 + row * bd.Stride, raw, row * w * 4, w * 4);
            bmp.UnlockBits(bd);
        }
        return raw;
    }

    static long Hash(byte[] raw, int gw, int gh)
    {
        long hsh = gw * 31 + gh;
        for (int i = 0; i < raw.Length; i += 53) hsh = hsh * 1000003 ^ raw[i];
        return hsh;
    }

    static void Process(byte[] src, int w, int h, int gx, int gy, int gw, int gh, double rad, double dpi, bool light, byte[] dst, out double lum)
    {
        const int S = 4;                                    // blur at 1/4 size: soft but not mushy
        int sw = gw / S + 2, sh = gh / S + 2;
        var r = new float[sw * sh]; var g = new float[sw * sh]; var b = new float[sw * sh];
        double lsum = 0;
        for (int sy = 0; sy < sh; sy++)
            for (int sx = 0; sx < sw; sx++)
            {
                float ar = 0, ag = 0, ab = 0;
                for (int yy = 0; yy < S; yy++)
                {
                    int py = Math.Min(h - 1, Math.Max(0, gy + sy * S + yy));
                    for (int xx = 0; xx < S; xx++)
                    {
                        int px = Math.Min(w - 1, Math.Max(0, gx + sx * S + xx));
                        int o = (py * w + px) * 4;
                        ab += src[o]; ag += src[o + 1]; ar += src[o + 2];
                    }
                }
                int i = sy * sw + sx; const float n = S * S; r[i] = ar / n; g[i] = ag / n; b[i] = ab / n;
                lsum += 0.2126 * r[i] + 0.7152 * g[i] + 0.0722 * b[i];
            }
        lum = lsum / (sw * sh) / 255.0;
        for (int pass = 0; pass < 3; pass++) { Blur(r, sw, sh, 2); Blur(g, sw, sh, 2); Blur(b, sw, sh, 2); }

        double band = 24 * dpi, cx = gw / 2.0, cy = gh / 2.0, hx = gw / 2.0 - rad, hy = gh / 2.0 - rad;
        double rimW = 1.0 * dpi;
        double tintA = light ? 0.40 : 0.30, tintC = light ? 250 : 18;
        for (int y = 0; y < gh; y++)
        {
            double sheen = y < gh * 0.5 ? 1 - y / (gh * 0.5) : 0; sheen = sheen * sheen * (light ? 16 : 22);
            for (int x = 0; x < gw; x++)
            {
                int o = (y * gw + x) * 4;
                double px = x + 0.5 - cx, py = y + 0.5 - cy;
                double qx = Math.Abs(px) - hx, qy = Math.Abs(py) - hy;
                double ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
                double dOut = Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - rad;
                double alpha = Math.Min(1, Math.Max(0, 0.5 - dOut));
                if (alpha <= 0) { dst[o] = dst[o + 1] = dst[o + 2] = dst[o + 3] = 0; continue; }
                double dIn = -dOut;
                double nx, ny;
                if (qx > 0 && qy > 0) { double l = Math.Sqrt(ox * ox + oy * oy); nx = ox / l * Math.Sign(px); ny = oy / l * Math.Sign(py); }
                else if (qx > qy) { nx = Math.Sign(px); ny = 0; }
                else { nx = 0; ny = Math.Sign(py); }

                // lens bevel: a circular profile so the bend is strong right at the rim only
                double t = Math.Max(0, 1 - dIn / band);
                double off = band * (1 - Math.Sqrt(Math.Max(0, 1 - t * t))) * 1.35;
                double fr = 1 + 0.16 * t;                          // chromatic fringe grows toward the rim
                double cr = Sample(r, sw, sh, (x - nx * off * fr) / S, (y - ny * off * fr) / S);
                double cg = Sample(g, sw, sh, (x - nx * off) / S, (y - ny * off) / S);
                double cb = Sample(b, sw, sh, (x - nx * off / fr) / S, (y - ny * off / fr) / S);

                // vibrancy, then tint
                double L = 0.299 * cr + 0.587 * cg + 0.114 * cb;
                const double sat = 1.55;
                cr = L + (cr - L) * sat; cg = L + (cg - L) * sat; cb = L + (cb - L) * sat;
                cr = cr * (1 - tintA) + tintC * tintA; cg = cg * (1 - tintA) + tintC * tintA; cb = cb * (1 - tintA) + tintC * tintA;
                cr += sheen; cg += sheen; cb += sheen;

                // soft inner glow along the bevel
                double glow = 0.16 * t * t * t;
                // crisp specular rim: a 1px line, bright where it faces the light (top-left),
                // with a glint on the opposite corner and a dimmer line elsewhere
                double facing = -(nx * 0.6 + ny * 0.8);
                double k = Math.Max(0, 1 - Math.Abs(dIn - rimW * 0.5) / (rimW * 0.5 + 0.55));
                double spec = k * (0.30 + 0.70 * Math.Pow(Math.Max(0, facing), 1.6) + 0.50 * Math.Pow(Math.Max(0, -facing), 3));
                // faint second highlight just inside the rim (thickness of the glass)
                double k2 = Math.Max(0, 1 - Math.Abs(dIn - 3.2 * dpi) / (0.9 * dpi));
                spec += k2 * 0.12 * Math.Max(0, facing);
                double lift = Math.Min(1, glow + spec);
                cr += (255 - cr) * lift; cg += (255 - cg) * lift; cb += (255 - cb) * lift;

                dst[o] = (byte)(Clamp(cb) * alpha); dst[o + 1] = (byte)(Clamp(cg) * alpha);
                dst[o + 2] = (byte)(Clamp(cr) * alpha); dst[o + 3] = (byte)(255 * alpha);
            }
        }
    }

    static double Clamp(double v) { return v < 0 ? 0 : v > 255 ? 255 : v; }

    static double Sample(float[] c, int w, int h, double x, double y)
    {
        x = Math.Max(0, Math.Min(w - 1.001, x - 0.5)); y = Math.Max(0, Math.Min(h - 1.001, y - 0.5));
        int x0 = (int)x, y0 = (int)y; double fx = x - x0, fy = y - y0;
        int i = y0 * w + x0;
        double top = c[i] + (c[i + 1] - c[i]) * fx, bot = c[i + w] + (c[i + w + 1] - c[i + w]) * fx;
        return top + (bot - top) * fy;
    }

    static void Blur(float[] c, int w, int h, int rad)
    {
        var tmp = new float[c.Length]; float inv = 1f / (2 * rad + 1);
        for (int y = 0; y < h; y++)
        {
            float acc = 0;
            for (int k = -rad; k <= rad; k++) acc += c[y * w + Math.Min(w - 1, Math.Max(0, k))];
            for (int x = 0; x < w; x++)
            {
                tmp[y * w + x] = acc * inv;
                acc += c[y * w + Math.Min(w - 1, x + rad + 1)] - c[y * w + Math.Max(0, x - rad)];
            }
        }
        for (int x = 0; x < w; x++)
        {
            float acc = 0;
            for (int k = -rad; k <= rad; k++) acc += tmp[Math.Min(h - 1, Math.Max(0, k)) * w + x];
            for (int y = 0; y < h; y++)
            {
                c[y * w + x] = acc * inv;
                acc += tmp[Math.Min(h - 1, y + rad + 1) * w + x] - tmp[Math.Max(0, y - rad) * w + x];
            }
        }
    }

    // Soft shadow as a cached bitmap (a DropShadowEffect re-renders every frame of every animation)
    void EnsureShadow()
    {
        int W = (int)Math.Round(ActualWidth * dpi), H = (int)Math.Round(ActualHeight * dpi);
        if (W <= 0 || H <= 0 || (W == shW && H == shH)) return;
        shW = W; shH = H;
        double m = M * dpi, rad = R * dpi, gw = card.ActualWidth * dpi, gh = card.ActualHeight * dpi;
        var wide = new float[W * H]; var tight = new float[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                // card rectangle, pushed down a little for the wide shadow
                wide[y * W + x] = Cover(x, y - 12 * dpi, m, gw, gh, rad);
                tight[y * W + x] = Cover(x, y - 2 * dpi, m, gw, gh, rad);
            }
        int rw = (int)(9 * dpi), rt = (int)(2.5 * dpi);
        for (int p = 0; p < 3; p++) { Blur(wide, W, H, rw); Blur(tight, W, H, rt); }
        var px = new byte[W * H * 4];
        for (int i = 0; i < W * H; i++)
        {
            double a = Math.Min(1, wide[i] * 0.34 + tight[i] * 0.16);
            px[i * 4 + 3] = (byte)(255 * a);          // black, premultiplied
        }
        var bmp = BitmapSource.Create(W, H, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32, null, px, W * 4);
        bmp.Freeze();
        shadowLayer.Background = new ImageBrush(bmp) { Stretch = Stretch.Fill };
    }

    static float Cover(double x, double y, double m, double gw, double gh, double rad)
    {
        double px = x + 0.5 - (m + gw / 2), py = y + 0.5 - (m + gh / 2);
        double qx = Math.Abs(px) - (gw / 2 - rad), qy = Math.Abs(py) - (gh / 2 - rad);
        double ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
        double d = Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - rad;
        return (float)Math.Min(1, Math.Max(0, 0.5 - d));
    }

    // ------------------------------------------------------------------ debug: save what's on screen
    public void SaveSnapshot(string path)
    {
        KickGlass(true);
        int W = (int)Math.Ceiling(ActualWidth * dpi), H = (int)Math.Ceiling(ActualHeight * dpi);
        lastRaw = Capture((int)Math.Round(Left * dpi), (int)Math.Round(Top * dpi), W, H);
        var rtb = new RenderTargetBitmap(W, H, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        rtb.Render(outer);
        var bg = BitmapSource.Create(W, H, 96 * dpi, 96 * dpi, PixelFormats.Bgra32, null, lastRaw, W * 4);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(bg, new Rect(0, 0, W / dpi, H / dpi));
            dc.DrawImage(rtb, new Rect(0, 0, W / dpi, H / dpi));
        }
        var outB = new RenderTargetBitmap(W, H, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        outB.Render(dv);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(outB));
        using (var f = System.IO.File.Create(path)) enc.Save(f);
    }

    // ------------------------------------------------------------------ glyphs (built once)
    static UIElement Bud(bool left)
    {
        var body = new LinearGradientBrush(Color.FromRgb(255, 255, 255), Color.FromRgb(212, 212, 218), new Point(0.2, 0), new Point(0.8, 1));
        var edge = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0));
        var c = new Canvas { Width = 22, Height = 30, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var shadow = new Ellipse { Width = 14, Height = 4, Fill = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)) }; Canvas.SetLeft(shadow, 4); Canvas.SetTop(shadow, 27);
        var tip = new Ellipse { Width = 8, Height = 9, Fill = new SolidColorBrush(Color.FromRgb(168, 168, 176)) }; Canvas.SetLeft(tip, left ? 0 : 14); Canvas.SetTop(tip, 4);
        var head = new Ellipse { Width = 16, Height = 15, Fill = body, Stroke = edge, StrokeThickness = 0.6 }; Canvas.SetLeft(head, left ? 2 : 4); Canvas.SetTop(head, 1);
        var mesh = new Ellipse { Width = 4, Height = 4, Fill = new SolidColorBrush(Color.FromRgb(58, 58, 64)) }; Canvas.SetLeft(mesh, left ? 11 : 7); Canvas.SetTop(mesh, 4);
        var stem = new Rectangle { Width = 5.5, Height = 16, RadiusX = 2.75, RadiusY = 2.75, Fill = body, Stroke = edge, StrokeThickness = 0.6 }; Canvas.SetLeft(stem, left ? 12 : 4.5); Canvas.SetTop(stem, 12);
        c.Children.Add(shadow); c.Children.Add(tip); c.Children.Add(head); c.Children.Add(stem); c.Children.Add(mesh);
        return c;
    }

    // AirPods Max, front view: mesh canopy over a steel band, two ear cups with cushions, Digital Crown on the right.
    // (PRODUCT)RED edition: silver cups, red Digital Crown and red cushion linings.
    public static UIElement MaxGlyph(string colour)
    {
        Color cup, cushion, canopy, crown;
        switch ((colour ?? "").ToLowerInvariant().Replace(" ", "").Replace("(", "").Replace(")", "").Replace("product", ""))
        {
            case "red":       cup = Color.FromRgb(226, 227, 229); cushion = Color.FromRgb(200, 16, 46);  canopy = Color.FromRgb(214, 214, 218); crown = Color.FromRgb(210, 18, 46); break;
            case "midnight":  cup = Color.FromRgb(58, 62, 72);    cushion = Color.FromRgb(44, 47, 56);   canopy = Color.FromRgb(70, 74, 84);    crown = Color.FromRgb(58, 62, 72); break;
            case "starlight": cup = Color.FromRgb(236, 228, 214); cushion = Color.FromRgb(228, 220, 204); canopy = Color.FromRgb(230, 224, 212); crown = Color.FromRgb(236, 228, 214); break;
            case "blue":      cup = Color.FromRgb(146, 170, 204); cushion = Color.FromRgb(160, 182, 212); canopy = Color.FromRgb(170, 188, 212); crown = Color.FromRgb(146, 170, 204); break;
            case "purple":    cup = Color.FromRgb(186, 170, 216); cushion = Color.FromRgb(198, 186, 224); canopy = Color.FromRgb(204, 194, 226); crown = Color.FromRgb(186, 170, 216); break;
            case "orange":    cup = Color.FromRgb(236, 166, 120); cushion = Color.FromRgb(240, 186, 150); canopy = Color.FromRgb(238, 196, 168); crown = Color.FromRgb(236, 166, 120); break;
            case "spacegray": case "spacegrey": cup = Color.FromRgb(92, 94, 99); cushion = Color.FromRgb(60, 62, 66); canopy = Color.FromRgb(72, 74, 78); crown = Color.FromRgb(92, 94, 99); break;
            case "skyblue":   cup = Color.FromRgb(196, 218, 232); cushion = Color.FromRgb(206, 224, 236); canopy = Color.FromRgb(200, 218, 230); crown = Color.FromRgb(196, 218, 232); break;
            case "green":     cup = Color.FromRgb(200, 216, 188); cushion = Color.FromRgb(210, 224, 200); canopy = Color.FromRgb(204, 218, 194); crown = Color.FromRgb(200, 216, 188); break;
            case "pink":      cup = Color.FromRgb(242, 200, 194); cushion = Color.FromRgb(246, 214, 208); canopy = Color.FromRgb(244, 208, 202); crown = Color.FromRgb(242, 200, 194); break;
            default:          cup = Color.FromRgb(226, 227, 229); cushion = Color.FromRgb(206, 206, 210); canopy = Color.FromRgb(214, 214, 218); crown = Color.FromRgb(226, 227, 229); break;
        }
        Func<Color, double, Color> shade = (c, f) => Color.FromRgb((byte)Math.Max(0, Math.Min(255, c.R * f)), (byte)Math.Max(0, Math.Min(255, c.G * f)), (byte)Math.Max(0, Math.Min(255, c.B * f)));
        var edge = new SolidColorBrush(Color.FromArgb(0x38, 0, 0, 0));
        var c0 = new Canvas { Width = 36, Height = 32, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        // steel headband frame (thin) and the knit mesh canopy hanging below it
        c0.Children.Add(new Path { Data = Geometry.Parse("M5.5,15 C5.5,4.5 30.5,4.5 30.5,15"), Stroke = new SolidColorBrush(Color.FromRgb(176, 178, 184)), StrokeThickness = 1.3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        c0.Children.Add(new Path { Data = Geometry.Parse("M8.5,14 C9,7.5 27,7.5 27.5,14"), Stroke = new SolidColorBrush(canopy), StrokeThickness = 3.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        // telescoping arms
        foreach (double x in new[] { 5.0, 29.8 })
        { var arm = new Rectangle { Width = 1.4, Height = 5, Fill = new SolidColorBrush(Color.FromRgb(186, 188, 194)) }; Canvas.SetLeft(arm, x); Canvas.SetTop(arm, 13); c0.Children.Add(arm); }
        // ear cups: a soft vertical gradient for the anodised aluminium, cushion lining on the inner side
        foreach (bool leftCup in new[] { true, false })
        {
            double x = leftCup ? 1 : 25;
            var shadow = new Ellipse { Width = 9, Height = 2.6, Fill = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)) }; Canvas.SetLeft(shadow, x + 0.5); Canvas.SetTop(shadow, 30); c0.Children.Add(shadow);
            var cushionR = new Rectangle { Width = 4, Height = 14, RadiusX = 2, RadiusY = 2, Fill = new SolidColorBrush(cushion), Stroke = edge, StrokeThickness = 0.5 };
            Canvas.SetLeft(cushionR, leftCup ? x + 7.5 : x - 1.5); Canvas.SetTop(cushionR, 16.5); c0.Children.Add(cushionR);
            var body = new Rectangle { Width = 10, Height = 15.5, RadiusX = 3.6, RadiusY = 3.6, Stroke = edge, StrokeThickness = 0.6,
                Fill = new LinearGradientBrush(shade(cup, 1.06), shade(cup, 0.88), new Point(0.3, 0), new Point(0.7, 1)) };
            Canvas.SetLeft(body, x); Canvas.SetTop(body, 15.5); c0.Children.Add(body);
        }
        // Digital Crown on top of the right cup, and the noise-control button beside it
        var crownR = new Rectangle { Width = 3.6, Height = 2.6, RadiusX = 0.8, RadiusY = 0.8, Fill = new SolidColorBrush(crown), Stroke = edge, StrokeThickness = 0.4 };
        Canvas.SetLeft(crownR, 29.6); Canvas.SetTop(crownR, 13.3); c0.Children.Add(crownR);
        var nc = new Rectangle { Width = 3, Height = 1.4, RadiusX = 0.7, RadiusY = 0.7, Fill = new SolidColorBrush(shade(cup, 0.8)) };
        Canvas.SetLeft(nc, 25.8); Canvas.SetTop(nc, 14.4); c0.Children.Add(nc);
        return c0;
    }

    static UIElement CaseGlyph()
    {
        var body = new LinearGradientBrush(Color.FromRgb(255, 255, 255), Color.FromRgb(208, 208, 214), 90);
        var g = new Grid { Width = 32, Height = 25, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(new Border { CornerRadius = new CornerRadius(9), Background = body, BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)), BorderThickness = new Thickness(0.6) });
        g.Children.Add(new Rectangle { Height = 0.8, Fill = new SolidColorBrush(Color.FromArgb(0x90, 110, 110, 118)), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(1, 8, 1, 0) });
        g.Children.Add(new Ellipse { Width = 3, Height = 3, Fill = new SolidColorBrush(Green), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 5) });
        return g;
    }
}
