// The Look window: Lightroom-style sliders for a take, previewed live by a background Blender (grade_take.py --serve),
// so the preview is exactly what the final render will be. Compiled with Teleprompter.cs (C# 5, .NET Framework).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Prompter
{
    // ------------------------------------------------------------------ one Lightroom control
    public class LookControl
    {
        public string Group, Name, Unit; public double Def, Min, Max, Step;
        public LookControl(string g, string n, double d, double lo, double hi, double step, string unit)
        { Group = g; Name = n; Def = d; Min = lo; Max = hi; Step = step; Unit = unit; }

        // Same names, ranges and defaults as CONTROLS in grade_take.py (Blender reads the values by name).
        public static readonly LookControl[] All = {
            new LookControl("White balance", "Temperature", 6500, 2000, 12000, 50, "K"),
            new LookControl("White balance", "Tint", 0, -100, 100, 1, ""),
            new LookControl("Tone", "Exposure", 0, -3, 3, 0.05, "EV"),
            new LookControl("Tone", "Contrast", 0, -100, 100, 1, ""),
            new LookControl("Tone", "Highlights", 0, -100, 100, 1, ""),
            new LookControl("Tone", "Shadows", 0, -100, 100, 1, ""),
            new LookControl("Tone", "Whites", 0, -100, 100, 1, ""),
            new LookControl("Tone", "Blacks", 0, -100, 100, 1, ""),
            new LookControl("Presence", "Clarity", 0, -100, 100, 1, ""),
            new LookControl("Presence", "Vibrance", 0, -100, 100, 1, ""),
            new LookControl("Presence", "Saturation", 0, -100, 100, 1, ""),
            new LookControl("Split toning", "Shadow Hue", 195, 0, 360, 1, "°"),
            new LookControl("Split toning", "Shadow Saturation", 0, 0, 100, 1, ""),
            new LookControl("Split toning", "Highlight Hue", 35, 0, 360, 1, "°"),
            new LookControl("Split toning", "Highlight Saturation", 0, 0, 100, 1, ""),
            new LookControl("Split toning", "Balance", 0, -100, 100, 1, ""),
            new LookControl("Detail", "Sharpening", 0, 0, 150, 1, ""),
            new LookControl("Detail", "Sharpen Radius", 1, 0.5, 3, 0.1, "px"),
            new LookControl("Detail", "Noise Reduction", 0, 0, 100, 1, ""),
            new LookControl("Effects", "Vignette", 0, -100, 100, 1, ""),
            new LookControl("Effects", "Vignette Feather", 50, 0, 100, 1, ""),
            new LookControl("Aperture (background blur)", "Background Blur", 0, 0, 100, 1, ""),
            new LookControl("Aperture (background blur)", "Focus Depth", 80, 0, 100, 1, ""),
            new LookControl("Aperture (background blur)", "Focus Falloff", 40, 1, 100, 1, ""),
        };
    }

    // ------------------------------------------------------------------ Blender in the background, rendering previews
    public class LookServer
    {
        Process proc;
        readonly object gate = new object();
        string pending; bool busy;
        public event Action<string> Line;       // READY ..., OK <file>, ERR ..., exited (on a worker thread)
        public bool Running { get { return proc != null && !proc.HasExited; } }

        public string Source;                  // what the server has open: a take path, or "camera"
        public void Start(string blender, string script, string sourceArgs, string look, string source)
        {
            Stop();
            Source = source;
            var psi = new ProcessStartInfo(blender, "-b --factory-startup -P \"" + script + "\" -- " + sourceArgs +
                " --look \"" + look + "\" --serve");
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            var p = Process.Start(psi);
            try { p.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
            proc = p; busy = true; pending = null;     // busy until READY
            new Thread(() =>
            {
                string l;
                try
                {
                    while ((l = p.StandardOutput.ReadLine()) != null)
                    {
                        if (!(l.StartsWith("READY") || l.StartsWith("OK ") || l.StartsWith("ERR "))) continue;
                        string next = null;
                        lock (gate) { busy = false; if (pending != null && proc == p) { next = pending; pending = null; busy = true; } }
                        if (next != null) Write(p, next);
                        var h = Line; if (h != null) h(l);
                    }
                }
                catch { }
                var h2 = Line; if (h2 != null && proc == p) h2("exited");
            }) { IsBackground = true }.Start();
            new Thread(() => { try { while (p.StandardError.ReadLine() != null) { } } catch { } }) { IsBackground = true }.Start();
        }

        static void Write(Process p, string json)
        {
            try { p.StandardInput.WriteLine(json); p.StandardInput.Flush(); } catch { }
        }

        // Only the newest request matters: while Blender is busy, a newer request replaces the waiting one.
        public void Request(string json)
        {
            var p = proc; if (p == null) return;
            bool send;
            lock (gate) { if (busy) { pending = json; send = false; } else { busy = true; send = true; } }
            if (send) Write(p, json);
        }

        public void Stop()
        {
            var p = proc; proc = null;
            if (p == null) return;
            try { p.StandardInput.WriteLine("{\"quit\": true}"); p.StandardInput.Flush(); } catch { }
            new Thread(() => { try { if (!p.WaitForExit(3000)) p.Kill(); } catch { } }) { IsBackground = true }.Start();
        }
    }

    // ------------------------------------------------------------------ the window
    public class LookWindow : Window
    {
        readonly string appDir, takesDir, blender, python, hfHome;
        string lookFile;                      // looks\<name>.json; looks\_active.txt names the one Edit Take uses
        ComboBox lookBox;
        string LooksDir { get { return System.IO.Path.Combine(appDir, "looks"); } }
        string LookName { get { return System.IO.Path.GetFileNameWithoutExtension(lookFile); } }

        // the look new edits use: looks\_active.txt, else evening, else the first look there is
        public static string ActiveLook(string appDir)
        {
            string dir = System.IO.Path.Combine(appDir, "looks"), name = "evening";
            try { string a = File.ReadAllText(System.IO.Path.Combine(dir, "_active.txt")).Trim(); if (a.Length > 0) name = a; } catch { }
            string f = System.IO.Path.Combine(dir, name + ".json");
            if (File.Exists(f)) return f;
            var any = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").OrderBy(x => x).FirstOrDefault() : null;
            return any ?? f;
        }
        readonly Action<string, Action<string>> snapshot;   // (jpg path, reply "ok..." or "err ...") from the strip's camera
        public event Action<bool> LiveChanged;              // the strip skips the light box flash for Live snapshots
        bool camMode, snapping; string camJpg, camDepth; int snapN;
        // depth for the camera's background blur: one helper that stays open, so depth comes with every picture
        Process depthProc; bool depthReady, depthBusy; string depthJpg, depthPng; int depthN;
        CheckBox liveBox; Button snapBtn; DispatcherTimer liveTimer;
        readonly LookServer server = new LookServer();
        readonly Dictionary<string, Slider> sliders = new Dictionary<string, Slider>();
        readonly Dictionary<string, TextBox> boxes = new Dictionary<string, TextBox>();
        Image preview; TextBlock status, timeText, depthNote; Slider timeSlider; ComboBox takeBox;
        ToggleButton beforeBtn; Button depthBtn, videoBtn, saveBtn;
        string take; int frames; double fps = 30; bool ready, hasDepth, dirty, loading;
        int outN;
        Process job;                       // depth or video render running
        static readonly Brush Bg = new SolidColorBrush(Color.FromRgb(0x1e, 0x1e, 0x1e));
        static readonly Brush Panel = new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x26));
        static readonly Brush Fg = new SolidColorBrush(Color.FromRgb(0xe6, 0xe6, 0xe6));
        static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x9a, 0x9a, 0x9a));
        static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0xff, 0x80, 0x66));

        public LookWindow(string appDir, string takesDir, string blender, string python, string hfHome, Action<string, Action<string>> snapshot)
        {
            this.appDir = appDir; this.takesDir = takesDir; this.blender = blender; this.python = python; this.hfHome = hfHome;
            this.snapshot = snapshot;
            lookFile = ActiveLook(appDir);
            Title = "Look: grade a take like Lightroom";
            Width = 1500; Height = 900; Background = Bg; Foreground = Fg;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Content = Build();
            LoadLook();
            FillLooks();
            FillTakes();
            Closed += (s, e) => { server.Stop(); if (liveTimer != null) liveTimer.Stop(); StopDepthServer(); };
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) Close(); };
        }

        // ---------------------------------------------------------- layout
        UIElement Build()
        {
            var root = new Grid { Margin = new Thickness(10) };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(380) });

            // left: picture, then take / time / before
            var left = new DockPanel { Margin = new Thickness(0, 0, 10, 0) };
            var bar = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            snapBtn = new Button { Content = "Snapshot", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 8, 0),
                ToolTip = "Look through the camera again, with the screen lit exactly as during a take (light box)" };
            snapBtn.Click += (s, e) => Snap(true);
            Grid.SetColumn(snapBtn, 4); bar.Children.Add(snapBtn);
            liveBox = new CheckBox { Content = "Live", Foreground = Fg, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
                ToolTip = "A new snapshot every 2 seconds while you move lamps (without the light box, so the screen does not flash). Snapshot shows the light box." };
            liveBox.Checked += (s, e) => { var h = LiveChanged; if (h != null) h(true); liveTimer.Start(); };
            liveBox.Unchecked += (s, e) => { var h = LiveChanged; if (h != null) h(false); liveTimer.Stop(); };
            Grid.SetColumn(liveBox, 5); bar.Children.Add(liveBox);
            liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            liveTimer.Tick += (s, e) => { if (camMode && !snapping) Snap(false); };
            takeBox = new ComboBox { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            takeBox.SelectionChanged += (s, e) =>
            {
                var it = takeBox.SelectedItem as ComboBoxItem; if (it == null || !(it.Tag is string)) return;
                if ((string)it.Tag == "camera") OpenCamera(); else OpenTake((string)it.Tag);
            };
            Grid.SetColumn(takeBox, 0); bar.Children.Add(takeBox);
            timeSlider = new Slider { Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center, IsEnabled = false };
            timeSlider.ValueChanged += (s, e) => { timeText.Text = Clock(timeSlider.Value); Render(); };
            Grid.SetColumn(timeSlider, 1); bar.Children.Add(timeSlider);
            timeText = new TextBlock { Text = "0:00", Foreground = Dim, Width = 48, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(timeText, 2); bar.Children.Add(timeText);
            beforeBtn = new ToggleButton { Content = "Before", Padding = new Thickness(14, 4, 14, 4), ToolTip = "Show the take without the look (\\ key)" };
            beforeBtn.Checked += (s, e) => Render(); beforeBtn.Unchecked += (s, e) => Render();
            Grid.SetColumn(beforeBtn, 3); bar.Children.Add(beforeBtn);
            DockPanel.SetDock(bar, Dock.Bottom); left.Children.Add(bar);
            status = new TextBlock { Foreground = Dim, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
            DockPanel.SetDock(status, Dock.Bottom); left.Children.Add(status);
            var frame = new Border { Background = Brushes.Black };
            preview = new Image { Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(preview, BitmapScalingMode.HighQuality);
            frame.Child = preview;
            left.Children.Add(frame);
            Grid.SetColumn(left, 0); root.Children.Add(left);
            PreviewKeyDown += (s, e) => { if (e.Key == Key.OemBackslash || e.Key == Key.Oem5) { beforeBtn.IsChecked = !beforeBtn.IsChecked; e.Handled = true; } };

            // right: the develop panel
            var right = new DockPanel { Background = Panel };
            var buttons = new StackPanel { Margin = new Thickness(10) };
            DockPanel.SetDock(buttons, Dock.Bottom);
            var lookRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            lookRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            lookRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            lookRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var lookLabel = new TextBlock { Text = "Look", Foreground = Fg, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            lookBox = new ComboBox { VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "The look you pick here is the one Edit Take uses (one per place: evening, office, ...)" };
            lookBox.SelectionChanged += (s, e) =>
            {
                var it = lookBox.SelectedItem as string; if (it == null || it == LookName) return;
                if (dirty && MessageBox.Show(this, "Discard the unsaved changes to '" + LookName + "'?", "Look", MessageBoxButton.OKCancel) != MessageBoxResult.OK)
                { lookBox.SelectedItem = LookName; return; }
                lookFile = System.IO.Path.Combine(LooksDir, it + ".json");
                SetActive(); LoadLook(); Render();
                SetStatus("Look '" + it + "'. Edit Take uses it from now on.");
            };
            var newBtn = new Button { Content = "New...", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0),
                ToolTip = "Save the sliders as a new named look (for another place or light)" };
            newBtn.Click += (s, e) => NewLook();
            Grid.SetColumn(lookLabel, 0); Grid.SetColumn(lookBox, 1); Grid.SetColumn(newBtn, 2);
            lookRow.Children.Add(lookLabel); lookRow.Children.Add(lookBox); lookRow.Children.Add(newBtn);
            buttons.Children.Add(lookRow);
            var row1 = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 6) };
            var reset = Btn("Reset all", "Every slider back to zero (no look)");
            reset.Click += (s, e) => { loading = true; foreach (var c in LookControl.All) sliders[c.Name].Value = c.Def; loading = false; Changed(); };
            var reload = Btn("Undo changes", "Back to the saved look");
            reload.Click += (s, e) => { LoadLook(); Render(); };
            row1.Children.Add(reset); row1.Children.Add(reload);
            buttons.Children.Add(row1);
            saveBtn = Btn("Save look", "Saves the sliders into the look picked above; Edit Take uses it");
            saveBtn.Click += (s, e) => SaveLook();
            buttons.Children.Add(saveBtn);
            depthNote = new TextBlock { Foreground = Dim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 4), FontSize = 12 };
            buttons.Children.Add(depthNote);
            depthBtn = Btn("Find depth (for background blur)", "Depth Anything on the GPU: about 2 minutes per minute of take");
            depthBtn.Click += (s, e) => RunDepth();
            buttons.Children.Add(depthBtn);
            videoBtn = Btn("Make graded video", "Renders <take>_graded.mp4 in the edit folder with this look");
            videoBtn.Click += (s, e) => RunVideo();
            buttons.Children.Add(videoBtn);
            right.Children.Add(buttons);

            // the easy way in: one button that sets brightness and colour, before any slider
            autoBtn = new Button { Content = AutoText(), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(12, 12, 12, 0),
                Background = Accent, Foreground = Brushes.Black, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
                ToolTip = "Balances the brightness and colour of this picture, then sets every slider to the starting look picked below. Background blur and focus stay. \"Undo changes\" takes it back." };
            autoBtn.Click += (s, e) => StartAuto();
            DockPanel.SetDock(autoBtn, Dock.Top); right.Children.Add(autoBtn);
            var startRow = new Grid { Margin = new Thickness(12, 6, 12, 0) };
            startRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            startRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var startLabel = new TextBlock { Text = "Starting look:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            startBox = new ComboBox { ToolTip = "The look Auto starts from. It follows the style picked in the Light check; pick another here to try it." };
            foreach (var st in LightStyle.All) startBox.Items.Add(new ComboBoxItem { Content = st.Name, Tag = st.Id, ToolTip = st.About });
            startBox.SelectedIndex = Math.Max(0, Array.FindIndex(LightStyle.All, st => st.Id == startStyle));
            startBox.SelectionChanged += (s, e) =>
            {
                var it = startBox.SelectedItem as ComboBoxItem; if (it == null) return;
                startStyle = (string)it.Tag; if (autoStep == 0) autoBtn.Content = AutoText();
            };
            Grid.SetColumn(startLabel, 0); Grid.SetColumn(startBox, 1);
            startRow.Children.Add(startLabel); startRow.Children.Add(startBox);
            DockPanel.SetDock(startRow, Dock.Top); right.Children.Add(startRow);
            var autoHint = new TextBlock { Text = "Auto gives the starting look; then nudge any slider. Double-click a slider to reset it.", Foreground = Dim, FontSize = 12,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 6, 12, 0) };
            DockPanel.SetDock(autoHint, Dock.Top); right.Children.Add(autoHint);

            var list = new StackPanel { Margin = new Thickness(12, 6, 12, 6) };
            string group = null;
            foreach (var c in LookControl.All)
            {
                if (c.Group != group)
                {
                    group = c.Group;
                    list.Children.Add(new TextBlock { Text = group, FontWeight = FontWeights.SemiBold, Foreground = Accent, Margin = new Thickness(0, 12, 0, 4) });
                }
                list.Children.Add(Row(c));
            }
            var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            right.Children.Add(scroll);
            Grid.SetColumn(right, 1); root.Children.Add(right);
            return root;
        }

        Button Btn(string text, string tip)
        {
            return new Button { Content = text, ToolTip = tip, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 3, 0, 3) };
        }

        UIElement Row(LookControl c)
        {
            var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
            var name = new TextBlock { Text = c.Name, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Double-click to reset" };
            var s = new Slider { Minimum = c.Min, Maximum = c.Max, Value = c.Def, SmallChange = c.Step, LargeChange = c.Step * 10,
                IsSnapToTickEnabled = true, TickFrequency = c.Step, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Double-click to reset" };
            var box = new TextBox { Text = Fmt(c, c.Def), Margin = new Thickness(6, 0, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Right,
                Background = Bg, Foreground = Fg, BorderBrush = Dim };
            s.ValueChanged += (o, e) => { box.Text = Fmt(c, s.Value); if (!loading) Changed(); };
            MouseButtonEventHandler resetIt = (o, e) => { if (e.ClickCount == 2) { s.Value = c.Def; e.Handled = true; } };
            name.MouseLeftButtonDown += resetIt; s.PreviewMouseLeftButtonDown += resetIt;
            box.KeyDown += (o, e) =>
            {
                if (e.Key != Key.Enter) return;
                double v; if (double.TryParse(box.Text.Replace(c.Unit, "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) s.Value = Math.Max(c.Min, Math.Min(c.Max, v));
                else box.Text = Fmt(c, s.Value);
            };
            box.LostFocus += (o, e) => { box.Text = Fmt(c, s.Value); };
            sliders[c.Name] = s; boxes[c.Name] = box;
            Grid.SetColumn(name, 0); Grid.SetColumn(s, 1); Grid.SetColumn(box, 2);
            g.Children.Add(name); g.Children.Add(s); g.Children.Add(box);
            return g;
        }

        static string Fmt(LookControl c, double v)
        {
            string f = c.Step < 1 ? v.ToString("0.00", CultureInfo.InvariantCulture) : Math.Round(v).ToString("0", CultureInfo.InvariantCulture);
            if (c.Step >= 1 && c.Min < 0 && v > 0.5 && c.Name != "Temperature") f = "+" + f;
            return f;
        }

        static string Clock(double s) { return ((int)s / 60) + ":" + ((int)s % 60).ToString("00"); }

        void Changed()
        {
            if (!dirty) { dirty = true; saveBtn.Content = "Save look *"; }
            Render();
        }

        // ---------------------------------------------------------- look file
        void LoadLook()
        {
            loading = true;
            var vals = new Dictionary<string, object>();
            try { if (File.Exists(lookFile)) vals = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(lookFile)); }
            catch (Exception ex) { SetStatus("Could not read the look file: " + ex.Message); }
            foreach (var c in LookControl.All)
            {
                object v; double d = c.Def;
                if (vals.TryGetValue(c.Name, out v)) try { d = Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { }
                sliders[c.Name].Value = d;
            }
            loading = false;
            dirty = false; if (saveBtn != null) saveBtn.Content = "Save look";
        }

        string LookJson()
        {
            var sb = new StringBuilder("{");
            bool first = true;
            foreach (var c in LookControl.All)
            {
                if (!first) sb.Append(", "); first = false;
                sb.Append("\"" + c.Name + "\": " + Math.Round(sliders[c.Name].Value, 3).ToString(CultureInfo.InvariantCulture));
            }
            return sb.Append("}").ToString();
        }

        void SaveLook()
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(lookFile));
                if (File.Exists(lookFile))
                {   // keep the previous look, like the script backups
                    string bdir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(lookFile), "_backups");
                    Directory.CreateDirectory(bdir);
                    File.Copy(lookFile, System.IO.Path.Combine(bdir, LookName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".json"));
                }
                var lines = LookControl.All.Select(c => " \"" + c.Name + "\": " + Math.Round(sliders[c.Name].Value, 3).ToString(CultureInfo.InvariantCulture));
                File.WriteAllText(lookFile, "{\n" + string.Join(",\n", lines) + "\n}\n", new UTF8Encoding(false));
                dirty = false; saveBtn.Content = "Save look";
                SetActive();
                SetStatus("Look '" + LookName + "' saved. Edit Take uses it.");
            }
            catch (Exception ex) { SetStatus("Could not save: " + ex.Message); }
        }

        void FillLooks()
        {
            loading = true;
            lookBox.Items.Clear();
            if (Directory.Exists(LooksDir))
                foreach (var f in Directory.GetFiles(LooksDir, "*.json").OrderBy(x => x))
                    lookBox.Items.Add(System.IO.Path.GetFileNameWithoutExtension(f));
            if (!lookBox.Items.Contains(LookName)) lookBox.Items.Add(LookName);
            lookBox.SelectedItem = LookName;
            loading = false;
        }

        void SetActive()
        {
            try { Directory.CreateDirectory(LooksDir); File.WriteAllText(System.IO.Path.Combine(LooksDir, "_active.txt"), LookName + Environment.NewLine); } catch { }
        }

        void NewLook()
        {
            var w = new Window { Title = "New look", Width = 340, SizeToContent = SizeToContent.Height, Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, Background = Panel };
            var sp = new StackPanel { Margin = new Thickness(12) };
            sp.Children.Add(new TextBlock { Text = "Name (a place or light, e.g. office, kitchen, daylight):", Foreground = Fg, TextWrapping = TextWrapping.Wrap });
            var tb = new TextBox { Margin = new Thickness(0, 6, 0, 10), Background = Bg, Foreground = Fg };
            sp.Children.Add(tb);
            var ok = new Button { Content = "Save", IsDefault = true, Padding = new Thickness(14, 4, 14, 4), HorizontalAlignment = HorizontalAlignment.Right };
            ok.Click += (s, e) => { w.DialogResult = true; };
            sp.Children.Add(ok); w.Content = sp;
            w.Loaded += (s, e) => tb.Focus();
            if (w.ShowDialog() != true) return;
            string name = new string(tb.Text.Trim().Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_').ToArray()).Trim('_');
            if (name.Length == 0 || name.StartsWith("_")) { SetStatus("Give the look a name."); return; }
            string f = System.IO.Path.Combine(LooksDir, name + ".json");
            if (File.Exists(f) && MessageBox.Show(this, "Replace the look '" + name + "'? (the old one goes to looks\\_backups)", "Look", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            lookFile = f;
            SaveLook();
            FillLooks();
        }

        // ---------------------------------------------------------- takes
        void FillTakes()
        {
            takeBox.Items.Clear();
            if (snapshot != null) takeBox.Items.Add(new ComboBoxItem { Content = "Camera now (where you are)", Tag = "camera" });
            var files = new List<FileInfo>();
            try { if (Directory.Exists(takesDir)) files = new DirectoryInfo(takesDir).GetFiles("*.mp4").OrderByDescending(f => f.LastWriteTime).ToList(); } catch { }
            foreach (var f in files)
                takeBox.Items.Add(new ComboBoxItem { Content = f.Name + "   " + f.LastWriteTime.ToString("MMM d HH:mm"), Tag = f.FullName });
            var browse = new ComboBoxItem { Content = "Other take...", Tag = null };
            browse.PreviewMouseLeftButtonUp += (s, e) => Dispatcher.BeginInvoke(new Action(BrowseTake));
            takeBox.Items.Add(browse);
            if (snapshot != null || files.Count > 0) takeBox.SelectedIndex = 0;
            else SetStatus("No takes in " + takesDir + ". Pick one with \"Other take...\".");
        }

        void BrowseTake()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Video (*.mp4)|*.mp4", InitialDirectory = Directory.Exists(takesDir) ? takesDir : "" };
            if (dlg.ShowDialog(this) != true) return;
            var it = new ComboBoxItem { Content = System.IO.Path.GetFileName(dlg.FileName), Tag = dlg.FileName };
            takeBox.Items.Insert(0, it); takeBox.SelectedItem = it;
        }

        void OpenTake(string path)
        {
            if (path == take && server.Running && server.Source == path) return;
            camMode = false; liveBox.IsChecked = false; ShowCamControls(); StopDepthServer();
            take = path; ready = false; timeSlider.IsEnabled = false;
            SetStatus("Starting Blender for " + System.IO.Path.GetFileName(path) + " (about 15 s the first time)...");
            if (!File.Exists(blender)) { SetStatus("Blender not found: " + blender); return; }
            server.Line -= OnLine; server.Line += OnLine;
            // the server reads the saved look at start; the sliders' current values go with every request anyway
            server.Start(blender, System.IO.Path.Combine(appDir, "grade_take.py"), "--take \"" + path + "\"", lookFile, path);
            UpdateDepthNote();
        }

        void OnLine(string l)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (l.StartsWith("READY"))
                {
                    var p = l.Split(' ');
                    frames = int.Parse(p[1]); fps = double.Parse(p[2], CultureInfo.InvariantCulture); hasDepth = p.Length > 3 && p[3] == "depth";
                    ready = true;
                    if (camMode) { timeSlider.IsEnabled = false; Render(); }
                    else
                    {
                        timeSlider.Maximum = Math.Max(1, frames / fps - 0.1);
                        timeSlider.IsEnabled = true;
                        if (timeSlider.Value == 0) timeSlider.Value = Math.Min(30, timeSlider.Maximum / 2); else Render();
                    }
                    UpdateDepthNote();
                    SetStatus("Rendering...");
                }
                else if (l.StartsWith("OK "))
                {
                    ShowImage(l.Substring(3).Trim());
                    if (autoStep > 0 && l.Substring(3).Trim() == autoWait) { AutoStep(); return; }
                    if (camMode)
                        SetStatus("Camera, " + DateTime.Now.ToString("HH:mm:ss") + (beforeBtn.IsChecked == true ? "  (before)" : "") +
                            (camDepth == null ? (depthProc != null ? "   Getting depth ready for the background blur..." : "") : ""));
                    else
                        SetStatus(System.IO.Path.GetFileName(take) + " at " + Clock(timeSlider.Value) + (beforeBtn.IsChecked == true ? "  (before)" : "") +
                            (hasDepth ? "" : "   Background blur needs depth: click \"Find depth\"."));
                }
                else if (l.StartsWith("ERR ")) SetStatus("Blender: " + l.Substring(4));
                else if (l == "exited" && take != null) { ready = false; SetStatus("Blender stopped. Pick the take again to restart it."); }
            }));
        }

        // ---------------------------------------------------------- Auto: measure the graded picture, correct, repeat
        Button autoBtn; int autoStep; string autoWait;
        ComboBox startBox; string startStyle = "cinematic"; string autoMsg = "";
        const int AutoFinal = 99;                      // the last render, with the starting look on

        // The starting look for each lighting style of the Light check. "Exposure" is added to the balanced exposure,
        // "Warm" moves the balanced temperature (mireds, + = warmer); every other slider is set outright, and one
        // that is not named goes to its default. Background blur and focus are never touched: with blur on, a depth map
        // that lags the camera softens the face, and that made the starting look read as hazy.
        static Dictionary<string, double> Recipe(params object[] kv)
        {
            var d = new Dictionary<string, double> { { "Sharpening", 40 }, { "Noise Reduction", 25 } };
            for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = Convert.ToDouble(kv[i + 1], CultureInfo.InvariantCulture);
            return d;
        }
        static readonly Dictionary<string, Dictionary<string, double>> StartLooks = new Dictionary<string, Dictionary<string, double>>
        {
            { "cinematic", Recipe("Warm", 11, "Exposure", 0.15, "Contrast", 65, "Highlights", -30, "Shadows", -15, "Whites", 15, "Blacks", -45,
                "Clarity", 20, "Vibrance", 40, "Shadow Hue", 205, "Shadow Saturation", 30, "Highlight Hue", 38, "Highlight Saturation", 25, "Balance", 10,
                "Vignette", -55, "Vignette Feather", 55) },
            { "natural", Recipe("Contrast", 15, "Highlights", -15, "Shadows", 10, "Blacks", -10, "Clarity", 8, "Vibrance", 15, "Vignette", -15) },
            { "dramatic", Recipe("Warm", 7, "Exposure", -0.1, "Contrast", 100, "Highlights", -30, "Shadows", -55, "Whites", 12, "Blacks", -70,
                "Clarity", 30, "Vibrance", 30, "Shadow Hue", 210, "Shadow Saturation", 30, "Highlight Saturation", 25,
                "Vignette", -85, "Vignette Feather", 40) },
            { "beauty", Recipe("Warm", 11, "Exposure", 0.4, "Contrast", 8, "Highlights", -30, "Shadows", 35, "Whites", 15, "Clarity", -20, "Vibrance", 25,
                "Highlight Hue", 35, "Highlight Saturation", 18, "Sharpening", 20, "Noise Reduction", 45, "Vignette", -15) },
            { "even", Recipe("Contrast", 8, "Highlights", -10, "Shadows", 10, "Blacks", -5, "Clarity", 5, "Vibrance", 10) },
        };
        static readonly string[] AutoKeeps = { "Background Blur", "Focus Depth", "Focus Falloff" };

        string AutoText() { return "Auto: balance, then the " + LightStyle.Get(startStyle).Name + " look"; }

        // The app tells the window which lighting style the Light check is on.
        public void SetStartStyle(string id)
        {
            startStyle = LightStyle.Get(id).Id;
            if (startBox != null) startBox.SelectedIndex = Math.Max(0, Array.FindIndex(LightStyle.All, st => st.Id == startStyle));
            if (autoBtn != null && autoStep == 0) autoBtn.Content = AutoText();
        }

        void StartAuto()
        {
            if (!ready) { SetStatus("Pick a take or the camera first."); return; }
            if (autoStep > 0) return;
            if (beforeBtn.IsChecked == true) beforeBtn.IsChecked = false;
            // Brightness and colour are measured on the plain picture: with a look's contrast, vignette and tints on,
            // the measurement is of the look, and correcting that is what used to wreck the picture.
            loading = true;
            foreach (var c in LookControl.All) if (!AutoKeeps.Contains(c.Name)) sliders[c.Name].Value = c.Def;
            loading = false;
            if (!dirty) { dirty = true; saveBtn.Content = "Save look *"; }
            autoStep = 1; autoLog = ""; autoBtn.IsEnabled = false; startBox.IsEnabled = false; autoBtn.Content = "Looking at the picture...";
            autoWait = RenderNow();
        }

        void EndAuto(string msg)
        {
            autoStep = 0; autoBtn.IsEnabled = true; startBox.IsEnabled = true; autoBtn.Content = AutoText();
            SetStatus(msg);
        }

        // The picture is balanced: put the starting look on top of it and show it.
        void ApplyStart()
        {
            var look = StartLooks.ContainsKey(startStyle) ? StartLooks[startStyle] : StartLooks["cinematic"];
            double E = sliders["Exposure"].Value, T = sliders["Temperature"].Value;
            loading = true;
            foreach (var c in LookControl.All)
            {
                double v;
                if (c.Name == "Exposure") v = E + (look.ContainsKey("Exposure") ? look["Exposure"] : 0);
                else if (c.Name == "Temperature") v = 1e6 / Math.Max(100, 1e6 / T - (look.ContainsKey("Warm") ? look["Warm"] : 0));
                else if (c.Name == "Tint") continue;
                else if (AutoKeeps.Contains(c.Name)) continue;
                else v = look.ContainsKey(c.Name) ? look[c.Name] : c.Def;
                sliders[c.Name].Value = Math.Max(c.Min, Math.Min(c.Max, v));
            }
            loading = false;
            autoMsg = "Auto balanced the picture and set the " + LightStyle.Get(startStyle).Name + " look. Adjust any slider from here.  \"Before\" compares; \"Undo changes\" takes it back; \"Save look\" keeps it.";
            autoStep = AutoFinal; autoBtn.Content = "Setting the look...";
            autoWait = RenderNow();
        }

        static double Lin(double v) { return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }

        // One round: how bright are the bright parts, and how warm / green are the mid tones of the middle of the picture?
        void AutoStep()
        {
            if (autoStep == AutoFinal) { EndAuto(autoMsg); return; }
            var src = preview.Source as BitmapSource;
            if (src == null) { EndAuto("Auto could not read the picture."); return; }
            var bmp = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = bmp.PixelWidth, h = bmp.PixelHeight, stride = w * 4; var px = new byte[stride * h]; bmp.CopyPixels(px, stride, 0);
            var hist = new int[256]; int n = 0; double sr = 0, sg = 0, sb = 0; int nm = 0;
            int x0 = w / 5, x1 = w - w / 5, y0 = h / 8, y1 = h - h / 8, step = Math.Max(1, w / 320);
            for (int y = y0; y < y1; y += step)
                for (int x = x0; x < x1; x += step)
                {
                    int i = y * stride + x * 4; double b = px[i], g = px[i + 1], r = px[i + 2];
                    double lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                    hist[(int)Math.Min(255, lum)]++; n++;
                    if (lum > 55 && lum < 215 && Math.Max(r, Math.Max(g, b)) < 250) { sr += r; sg += g; sb += b; nm++; }
                }
            if (n == 0) { EndAuto("Auto could not read the picture."); return; }
            Func<double, double> pct = q => { int acc = 0, want = (int)(n * q); for (int k = 0; k < 256; k++) { acc += hist[k]; if (acc >= want) return k / 255.0; } return 1; };
            double p95 = pct(0.95), med = pct(0.5);
            // Step 1 decides what is actually wrong, so a picture that already looks right is left alone:
            // too dark or burnt out, a strong orange / blue cast, a strong green / magenta cast.
            double clip = 0; for (int k = 250; k < 256; k++) clip += hist[k]; clip /= n;
            bool colour = nm > n / 50;
            double rb = colour ? Math.Log(sr / Math.Max(1, sb)) : 0.3, gm = colour ? Math.Log(sg / Math.Sqrt(Math.Max(1, sr * sb))) : 0;
            if (autoStep == 1)
            {
                fixE = p95 < 0.52 || med < 0.14 ? 1 : clip > 0.03 ? -1 : 0;   // only a clearly dark picture is lifted: the look sets the mood
                fixT = colour && (rb > 0.50 || rb < -0.05);
                fixG = colour && Math.Abs(gm) > 0.12;
                if (fixE == 0 && !fixT && !fixG) { ApplyStart(); return; }
            }
            double dE = 0;
            if (fixE > 0) { dE = Math.Log(Lin(0.66) / Math.Max(1e-4, Lin(p95)), 2); if (dE > 0 && med > 0.38) dE = 0; }
            else if (fixE < 0) dE = clip > 0.01 ? -0.3 : 0;
            dE = Math.Max(-1.0, Math.Min(1.0, dE)) * 0.8;
            // colour: mid tones a little warm (skin and wood are), green and magenta in balance
            double eT = fixT ? rb - 0.28 : 0, eG = fixG ? gm : 0;
            autoLog += string.Format(CultureInfo.InvariantCulture, "p95 {0:0.00} med {1:0.00} eT {2:0.000} eG {3:0.000} nm {4}/{5} | ", p95, med, eT, eG, nm, n);
            bool done = Math.Abs(dE) < 0.1 && Math.Abs(eT) < 0.05 && Math.Abs(eG) < 0.03;
            if (done || autoStep > 8) { ApplyStart(); return; }
            double T = sliders["Temperature"].Value, tint = sliders["Tint"].Value, E = sliders["Exposure"].Value;
            // Temperature moves in mireds (1e6 / kelvin), the scale on which equal steps look equal. Measured on real takes:
            // one mired changes the red-to-blue balance by about 0.0046, one point of Tint the green balance by about 0.002.
            double mired = 1e6 / T + Math.Max(-60, Math.Min(60, eT * 150));
            double newT = 1e6 / Math.Max(100, Math.Min(400, mired));
            double dTint = Math.Max(-15, Math.Min(15, -eG * 350));
            if (!colour) { newT = T; dTint = 0; }
            loading = true;
            sliders["Exposure"].Value = Math.Max(-2, Math.Min(2, E + dE));
            sliders["Temperature"].Value = newT;
            sliders["Tint"].Value = Math.Max(-60, Math.Min(60, tint + dTint));
            loading = false;
            if (!dirty) { dirty = true; saveBtn.Content = "Save look *"; }
            autoStep++; autoBtn.Content = "Adjusting (" + (autoStep - 1) + ")...";
            autoWait = RenderNow();
        }
        string autoLog = ""; int fixE; bool fixT, fixG;

        void Render() { RenderNow(); }

        string RenderNow()
        {
            if (!ready || loading) return null;
            outN = (outN + 1) % 4;    // rotate files so the picture being shown is never the one being written
            string outp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_look_" + outN + ".jpg");
            var js = new JavaScriptSerializer();
            string extra = camMode ? (camJpg != null ? ", \"image\": " + js.Serialize(camJpg) : "") + (camDepth != null ? ", \"depth\": " + js.Serialize(camDepth) : "") : "";
            string json = "{\"look\": " + LookJson() + extra + ", \"t\": " + (camMode ? "0" : timeSlider.Value.ToString("0.00", CultureInfo.InvariantCulture)) +
                ", \"before\": " + (beforeBtn.IsChecked == true ? "true" : "false") + ", \"out\": " + new JavaScriptSerializer().Serialize(outp) + "}";
            server.Request(json);
            return outp;
        }

        void ShowImage(string path)
        {
            try
            {
                var bmp = new BitmapImage();
                using (var ms = new MemoryStream(File.ReadAllBytes(path)))
                {
                    bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.StreamSource = ms; bmp.EndInit();
                }
                bmp.Freeze();
                preview.Source = bmp;
            }
            catch (Exception ex) { SetStatus("Could not show the preview: " + ex.Message); }
        }

        void SetStatus(string s) { status.Text = s; }

        // ---------------------------------------------------------- depth and video jobs
        string Base() { return System.IO.Path.GetFileNameWithoutExtension(take ?? ""); }

        string DepthDir()
        {
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Teleprompter", "depth", Base() + "_depth");
        }

        void ShowCamControls()
        {
            snapBtn.Visibility = liveBox.Visibility = camMode ? Visibility.Visible : Visibility.Collapsed;
            timeSlider.Visibility = timeText.Visibility = camMode ? Visibility.Collapsed : Visibility.Visible;
        }

        // ---------------------------------------------------------- camera now
        void OpenCamera()
        {
            camMode = true; take = null; ShowCamControls();
            depthNote.Text = "Camera now: the look is set on what the camera sees where you are. Every take gets the saved look in the edit.";
            depthBtn.IsEnabled = false; videoBtn.IsEnabled = false;
            Snap(true);
        }

        void Snap(bool withDepth)
        {
            if (snapping || snapshot == null) return;
            snapping = true;
            if (withDepth) SetStatus("Looking through the camera...");
            snapN = (snapN + 1) % 4;
            string jpg = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_look_cam_" + snapN + ".jpg");
            snapshot(jpg, reply =>
            {
                snapping = false;
                if (!reply.StartsWith("ok")) { SetStatus("Camera: " + reply); liveBox.IsChecked = false; return; }
                if (!camMode) return;
                bool starting = !server.Running || server.Source != "camera";
                if (starting)
                {
                    camJpg = jpg; camDepth = null; ready = false;
                    server.Line -= OnLine; server.Line += OnLine;
                    server.Start(blender, System.IO.Path.Combine(appDir, "grade_take.py"), "--image \"" + jpg + "\"", lookFile, "camera");
                    SetStatus("Starting Blender (a few seconds)...");
                }
                StartDepthServer();
                // A picture is only shown together with the depth made from it. Depth from an earlier picture blurs
                // by where he was then: lean forward and the face went soft.
                if (depthReady) { if (!depthBusy) AskDepth(jpg); }          // busy: this picture is skipped
                else if (!starting) { camJpg = jpg; camDepth = NoDepth(); Render(); }   // no depth yet: the picture alone, no blur
            });
        }

        static string NoDepth()
        {   // grade_take.py's all-white stand-in: everything in focus
            string f = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_no_depth.png");
            return File.Exists(f) ? f : null;
        }

        void StartDepthServer()
        {
            if (depthProc != null && !depthProc.HasExited) return;
            if (!File.Exists(python)) return;
            depthReady = false; depthBusy = false;
            var psi = new ProcessStartInfo(python, "-u \"" + System.IO.Path.Combine(appDir, "depth_take.py") + "\" --serve");
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            psi.EnvironmentVariables["HF_HOME"] = hfHome; psi.EnvironmentVariables["HF_HUB_OFFLINE"] = "1";
            psi.EnvironmentVariables["HF_HUB_DISABLE_PROGRESS_BARS"] = "1"; psi.EnvironmentVariables["TRANSFORMERS_VERBOSITY"] = "error";
            Process p;
            try { p = Process.Start(psi); } catch { return; }
            depthProc = p;
            new Thread(() => { try { while (p.StandardError.ReadLine() != null) { } } catch { } }) { IsBackground = true }.Start();
            new Thread(() =>
            {
                string l;
                try
                {
                    while ((l = p.StandardOutput.ReadLine()) != null)
                    {
                        if (!(l.StartsWith("READY") || l.StartsWith("OK ") || l.StartsWith("ERR "))) continue;
                        string line = l;
                        Dispatcher.BeginInvoke(new Action(() => OnDepthLine(p, line)));
                    }
                }
                catch { }
                Dispatcher.BeginInvoke(new Action(() => { if (depthProc == p) { depthProc = null; depthReady = false; depthBusy = false; } }));
            }) { IsBackground = true }.Start();
        }

        void StopDepthServer()
        {
            var p = depthProc; depthProc = null; depthReady = false; depthBusy = false;
            try { if (p != null && !p.HasExited) p.Kill(); } catch { }
        }

        void AskDepth(string jpg)
        {
            depthN = (depthN + 1) % 4;
            depthJpg = jpg; depthPng = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_look_cam_depth_" + depthN + ".png");
            var js = new JavaScriptSerializer();
            try
            {
                depthProc.StandardInput.WriteLine("{\"image\": " + js.Serialize(jpg) + ", \"out\": " + js.Serialize(depthPng) + "}");
                depthProc.StandardInput.Flush(); depthBusy = true;
            }
            catch { depthBusy = false; camJpg = jpg; camDepth = NoDepth(); Render(); }
        }

        void OnDepthLine(Process p, string l)
        {
            if (p != depthProc || !camMode) return;
            if (l.StartsWith("READY")) { depthReady = true; if (camJpg != null) AskDepth(camJpg); return; }
            if (!depthBusy) return;
            depthBusy = false;
            // the picture and its own depth go to Blender together; if depth failed, the picture goes alone with no blur
            camJpg = depthJpg; camDepth = l.StartsWith("OK ") && File.Exists(depthPng) ? depthPng : NoDepth();
            Render();
        }

        void UpdateDepthNote()
        {
            if (camMode) return;
            bool have = take != null && Directory.Exists(DepthDir()) && Directory.EnumerateFiles(DepthDir(), "*.png").Any();
            depthNote.Text = have ? "Depth found for this take: the Aperture sliders work."
                : "Background blur needs this take's depth (once per take, GPU, about 2 min per minute of video).";
            depthBtn.IsEnabled = job == null && take != null && !have;
            videoBtn.IsEnabled = job == null && take != null;
        }

        void RunDepth()
        {
            if (take == null || job != null) return;
            if (!File.Exists(python)) { SetStatus("The Python environment (tts) was not found, so depth cannot run."); return; }
            var psi = new ProcessStartInfo(python, "-u \"" + System.IO.Path.Combine(appDir, "depth_take.py") + "\" --take \"" + take + "\"");
            psi.EnvironmentVariables["HF_HOME"] = hfHome;
            psi.EnvironmentVariables["HF_HUB_OFFLINE"] = "1";
            psi.EnvironmentVariables["HF_HUB_DISABLE_PROGRESS_BARS"] = "1";
            psi.EnvironmentVariables["TRANSFORMERS_VERBOSITY"] = "error";
            psi.EnvironmentVariables["TELEPROMPTER_BLENDER"] = blender;
            StartJob(psi, "Finding depth", l =>
            {
                var m = Regex.Match(l, @"DEPTH (\d+) / (\d+)");
                return m.Success ? "Finding depth: " + (int)(100.0 * int.Parse(m.Groups[1].Value) / int.Parse(m.Groups[2].Value)) + "%" :
                       l.StartsWith("DEPTH") ? "Finding depth: " + l.Substring(6) : null;
            }, ok =>
            {
                if (ok) { SetStatus("Depth done. Restarting the preview with background blur..."); var t = take; take = null; OpenTake(t); }
            });
        }

        void RunVideo()
        {
            if (take == null || job != null) return;
            if (dirty) SaveLook();
            string edit = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(take)), "edit");
            var psi = new ProcessStartInfo(blender, "-b --factory-startup -P \"" + System.IO.Path.Combine(appDir, "grade_take.py") + "\" -- --take \"" +
                take + "\" --look \"" + lookFile + "\" --out \"" + edit + "\"");
            int total = Math.Max(1, frames);
            string outFile = System.IO.Path.Combine(edit, Base() + "_graded.mp4");
            StartJob(psi, "Rendering", l =>
            {
                var m = Regex.Match(l, @"^Fra:(\d+)");
                return m.Success ? "Rendering the graded video: " + (int)(100.0 * int.Parse(m.Groups[1].Value) / total) + "%" : null;
            }, ok =>
            {
                if (ok && File.Exists(outFile)) { SetStatus("Done: " + outFile); try { Process.Start("explorer.exe", "/select,\"" + outFile + "\""); } catch { } }
            });
        }

        void StartJob(ProcessStartInfo psi, string what, Func<string, string> progress, Action<bool> done)
        {
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            Process p;
            try { p = Process.Start(psi); } catch (Exception ex) { SetStatus(what + " could not start: " + ex.Message); return; }
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }   // the preview stays responsive
            job = p; UpdateDepthNote();
            SetStatus(what + "...");
            var tail = new List<string>();
            new Thread(() => { try { string e; while ((e = p.StandardError.ReadLine()) != null) lock (tail) { tail.Add(e); if (tail.Count > 20) tail.RemoveAt(0); } } catch { } }) { IsBackground = true }.Start();
            new Thread(() =>
            {
                string l, last = null;
                try
                {
                    while ((l = p.StandardOutput.ReadLine()) != null)
                    {
                        lock (tail) { tail.Add(l); if (tail.Count > 20) tail.RemoveAt(0); }
                        string msg = progress(l);
                        if (msg != null && msg != last) { last = msg; var m2 = msg; Dispatcher.BeginInvoke(new Action(() => SetStatus(m2))); }
                    }
                }
                catch { }
                p.WaitForExit();
                bool ok = p.ExitCode == 0;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    job = null; UpdateDepthNote();
                    if (!ok) lock (tail) SetStatus(what + " failed: " + string.Join(" | ", tail.Skip(Math.Max(0, tail.Count - 3))));
                    done(ok);
                }));
            }) { IsBackground = true }.Start();
            Closed += (s, e) => { try { if (!p.HasExited) p.Kill(); } catch { } };
        }
    }
}
