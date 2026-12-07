// Build the podcast without leaving the app: tick the takes, pick the music, press Build.
// It runs the same edit_podcast.py as "Make Podcast.bat", shows each step in plain words, and hands the finished file
// back to the strip's review card to listen to.
// C# 5 only (compiled by Windows PowerShell's Add-Type).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Prompter
{
    public class PodcastBuilder : Window
    {
        static SolidColorBrush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
        static readonly Brush Back = B(0x10, 0x14, 0x16), Ink = B(0xE8, 0xEC, 0xEC), Dim = B(0x8A, 0x96, 0x98), Coral = B(0xFF, 0x80, 0x66),
            Panel = B(0x1C, 0x23, 0x26), Green = B(0x7B, 0xD3, 0x8A), Gold = B(0xF4, 0xD6, 0x6F);

        class Row { public string File; public CheckBox Tick; public FrameworkElement View; public Button Play, Cut; public TextBlock Note, When; public double Start, Seconds; public int Grade = -1; }

        // listening to a take before choosing it
        readonly MediaPlayer player = new MediaPlayer(); Row playingRow; System.Windows.Threading.DispatcherTimer playTick; bool touched;

        readonly string appDir, takesDir, blender;
        readonly Settings cfg; readonly Action save; readonly Action<string, string> finished;     // (wav, heading) -> the review card
        readonly List<Row> rows = new List<Row>();
        readonly StackPanel list = new StackPanel();
        TextBlock head, sub, musicLabel, bedLabel, status;
        TextBox nameBox, log; ComboBox afterBox, underBox;
        Button buildBtn, playBtn, folderBtn, pausesBtn;
        ProgressBar bar;
        Process proc; string resultWav, pausesFile; readonly StringBuilder output = new StringBuilder();

        public PodcastBuilder(string appDir, string takesDir, string blender, Settings cfg, Action save, Action<string, string> finished)
        {
            this.appDir = appDir; this.takesDir = takesDir; this.blender = blender; this.cfg = cfg; this.save = save; this.finished = finished;
            Title = "Build the podcast"; Width = 860; Height = 760; MinWidth = 640; MinHeight = 520; Background = Back; Topmost = true;
            WindowStartupLocation = WindowStartupLocation.CenterScreen; FontFamily = new FontFamily("Segoe UI");

            var root = new DockPanel { Margin = new Thickness(22, 16, 22, 16) };
            head = new TextBlock { Text = "Build the podcast", Foreground = Ink, FontSize = 22, FontWeight = FontWeights.Bold };
            sub = new TextBlock { Foreground = Dim, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 12),
                Text = "Tick one take for each part, in the order they should play. I trim the ends, clean your voice with the sound check's settings, " +
                       "tighten the pauses, add the music and save an MP3." };
            DockPanel.SetDock(head, Dock.Top); root.Children.Add(head);
            DockPanel.SetDock(sub, Dock.Top); root.Children.Add(sub);

            // ---- bottom: build, progress, result
            var bottom = new StackPanel();
            DockPanel.SetDock(bottom, Dock.Bottom);
            status = new TextBlock { Foreground = Gold, FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 6) };
            bar = new ProgressBar { Height = 8, Minimum = 0, Maximum = 5, Visibility = Visibility.Collapsed, Foreground = Coral, Background = Panel, BorderThickness = new Thickness(0) };
            var btns = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            buildBtn = Btn("Build the podcast", true, Build);
            playBtn = Btn("▶  Listen to it", true, () => { if (resultWav != null && finished != null) { finished(resultWav, "Podcast:  " + System.IO.Path.GetFileName(resultWav)); } });
            folderBtn = Btn("Open its folder", false, () => { if (resultWav != null) Process.Start("explorer.exe", "/select,\"" + System.IO.Path.ChangeExtension(resultWav, ".mp3") + "\""); });
            pausesBtn = Btn("What was trimmed, and what to check", false, () => { if (pausesFile != null && File.Exists(pausesFile)) Process.Start("notepad.exe", "\"" + pausesFile + "\""); });
            playBtn.Visibility = folderBtn.Visibility = pausesBtn.Visibility = Visibility.Collapsed;
            btns.Children.Add(buildBtn); btns.Children.Add(playBtn); btns.Children.Add(folderBtn); btns.Children.Add(pausesBtn);
            log = new TextBox { IsReadOnly = true, Background = Panel, Foreground = Dim, BorderThickness = new Thickness(0), FontFamily = new FontFamily("Consolas"), FontSize = 12,
                Height = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            bottom.Children.Add(status); bottom.Children.Add(bar); bottom.Children.Add(btns); bottom.Children.Add(log);
            root.Children.Add(bottom);

            // ---- options: name and music
            var opts = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(opts, Dock.Bottom);
            opts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            opts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < 4; i++) opts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            nameBox = new TextBox { Text = DefaultName(), FontSize = 14, Padding = new Thickness(6, 3, 6, 3), Background = Panel, Foreground = Ink, BorderBrush = Dim, MinWidth = 260,
                HorizontalAlignment = HorizontalAlignment.Left, CaretBrush = Ink };
            AddOpt(opts, 0, "Name", nameBox);

            musicLabel = new TextBlock { Foreground = Ink, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300 };
            afterBox = new ComboBox { FontSize = 13, Width = 150, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Where the piece plays" };
            underBox = new ComboBox { FontSize = 13, Width = 250, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "The piece can start early, quietly under your voice, and come up to full when you stop talking" };
            foreach (var t in new[] { "starts when you stop talking", "comes in quietly 30 s before", "comes in quietly 60 s before", "comes in quietly 90 s before" }) underBox.Items.Add(t);
            underBox.SelectedIndex = Math.Max(0, Math.Min(3, cfg.PodcastMusicUnder / 30));
            var mrow = new WrapPanel();
            mrow.Children.Add(musicLabel);
            mrow.Children.Add(Btn("Choose...", false, () => PickMusic(true), 8)); mrow.Children.Add(Btn("None", false, () => { cfg.PodcastMusic = ""; ShowMusic(); save(); }, 4));
            mrow.Children.Add(afterBox); mrow.Children.Add(underBox);
            AddOpt(opts, 1, "Music to listen to", mrow);

            bedLabel = new TextBlock { Foreground = Ink, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300 };
            var brow = new WrapPanel();
            brow.Children.Add(bedLabel);
            brow.Children.Add(Btn("Choose...", false, () => PickMusic(false), 8)); brow.Children.Add(Btn("None", false, () => { cfg.PodcastBed = ""; ShowMusic(); save(); }, 4));
            AddOpt(opts, 2, "Quiet music under your voice", brow);
            var note = new TextBlock { Foreground = Dim, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
                Text = "Only use music you have the right to use." };
            Grid.SetRow(note, 3); Grid.SetColumn(note, 1); opts.Children.Add(note);
            root.Children.Add(opts);

            // ---- the takes
            var listHead = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            DockPanel.SetDock(listHead, Dock.Top);
            var add = Btn("Add files from somewhere else...", false, AddFiles, 0); DockPanel.SetDock(add, Dock.Right); listHead.Children.Add(add);
            listHead.Children.Add(new TextBlock { Text = "TAKES   ▶ listens to one.  Newest take of each script is ticked.  ▲ ▼ change the order.", Foreground = Dim, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Bottom });
            root.Children.Add(listHead);
            root.Children.Add(new Border { Background = Panel, CornerRadius = new CornerRadius(6), Padding = new Thickness(6),
                Child = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
            Content = root;

            LoadTakes(); ShowMusic(); FillAfter();
            Closing += (s, e) => { StopPlay(); try { player.Close(); } catch { } try { if (proc != null && !proc.HasExited) proc.Kill(); } catch { } };
            player.MediaEnded += (s, e) => StopPlay();
            playTick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            playTick.Tick += (s, e) => { if (playingRow != null) ShowWhen(playingRow); };
            CheckSound();
            if (rows.Count == 0) { status.Text = "No podcast takes here yet (" + takesDir + "). Record one in podcast mode, or add files."; }
        }

        void AddOpt(Grid g, int row, string label, UIElement what)
        {
            var l = new TextBlock { Text = label, Foreground = Dim, FontSize = 14, Margin = new Thickness(0, 6, 16, 6), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(l, row); Grid.SetColumn(l, 0); g.Children.Add(l);
            var fe = what as FrameworkElement; if (fe != null) fe.Margin = new Thickness(fe.Margin.Left, 4, 0, 4);
            Grid.SetRow(what, row); Grid.SetColumn(what, 1); g.Children.Add(what);
        }

        Button Btn(string text, bool primary, Action click, double left = 0)
        {
            var b = new Button { Content = text, FontSize = 14, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(left, 0, 8, 0), Cursor = Cursors.Hand,
                Background = primary ? Coral : Panel, Foreground = primary ? Back : Ink, BorderThickness = new Thickness(0), FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal };
            b.Click += (s, e) => click();
            return b;
        }

        string DefaultName()
        {
            try { var d = new DirectoryInfo(takesDir).Parent; if (d != null && d.Name.Length > 0 && d.Name != "Teleprompter") return Regex.Replace(d.Name, @"[^\w\-]+", "_"); } catch { }
            return "podcast";
        }

        static double WavSeconds(string f)
        {
            try
            {
                using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var br = new BinaryReader(fs))
                {
                    if (fs.Length < 44 || new string(br.ReadChars(4)) != "RIFF") return 0;
                    br.ReadInt32(); br.ReadChars(4); int byteRate = 0;
                    while (fs.Position + 8 <= fs.Length)
                    {
                        string id = new string(br.ReadChars(4)); long size = br.ReadUInt32();
                        if (id == "fmt ") { br.ReadInt32(); br.ReadInt32(); byteRate = br.ReadInt32(); fs.Position += size - 12; }
                        // a size of 0 or 0xFFFFFFFF is a recorder that never went back to fill it in: the sound runs to the end of the file
                        else if (id == "data") return byteRate > 0 ? Math.Min(size == 0 || size == 0xFFFFFFFFL ? long.MaxValue : size, fs.Length - fs.Position) / (double)byteRate : 0;
                        else fs.Position += size + (size & 1);
                    }
                }
            }
            catch { }
            return 0;
        }

        static string Clock(double s) { return ((int)s / 60) + ":" + ((int)s % 60).ToString("00"); }

        void LoadTakes()
        {
            var files = !Directory.Exists(takesDir) ? new List<FileInfo>() : new DirectoryInfo(takesDir).GetFiles("*_take_*.wav")
                .Where(f => !f.Name.Contains("_BAD.")).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            // the newest good-length take of each script
            var newest = files.GroupBy(f => Regex.Replace(f.Name, @"_take_\d+.*$", "")).Select(g => g.OrderByDescending(f => WavSeconds(f.FullName) >= 20 ? 1 : 0).ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase).First().FullName).ToList();
            foreach (var f in files) AddRow(f.FullName, newest.Contains(f.FullName) && WavSeconds(f.FullName) >= 20);
        }

        void AddRow(string file, bool ticked)
        {
            var r = new Row { File = file };
            double sec = WavSeconds(file);
            var dp = new DockPanel { Margin = new Thickness(4, 3, 4, 3) };
            r.Seconds = sec;
            var down = SmallBtn("▼", "Play later", () => Move(r, 1)); var up = SmallBtn("▲", "Play earlier", () => Move(r, -1));
            DockPanel.SetDock(down, Dock.Right); DockPanel.SetDock(up, Dock.Right); dp.Children.Add(down); dp.Children.Add(up);
            r.When = new TextBlock { Foreground = Dim, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 12, 0) };
            DockPanel.SetDock(r.When, Dock.Right); dp.Children.Add(r.When);
            r.Cut = new Button { Content = "Start here", FontSize = 12, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0), Background = Back, Foreground = Gold,
                BorderThickness = new Thickness(0), Cursor = Cursors.Hand, Visibility = Visibility.Collapsed,
                ToolTip = "Cut off a false start: the podcast uses this take from the moment you are hearing now" };
            r.Cut.Click += (s, e) =>
            {
                if (playingRow == r) { r.Start = Math.Max(0, player.Position.TotalSeconds - 0.25); if (r.Start < 0.5) r.Start = 0; }
                else r.Start = 0;      // not playing: the button reads "From the top"
                ShowWhen(r);
            };
            DockPanel.SetDock(r.Cut, Dock.Right); dp.Children.Add(r.Cut);
            r.Note = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), Foreground = Dim };
            DockPanel.SetDock(r.Note, Dock.Right); dp.Children.Add(r.Note);
            r.Play = SmallBtn("▶", "Listen to this take", () => TogglePlay(r)); r.Play.Foreground = Ink; r.Play.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(r.Play, Dock.Left); dp.Children.Add(r.Play);
            r.Tick = new CheckBox { IsChecked = ticked, VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = System.IO.Path.GetFileName(file) + (sec > 0 && sec < 20 ? "   (very short)" : ""), Foreground = Ink, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis } };
            r.Tick.Checked += (s, e) => FillAfter(); r.Tick.Unchecked += (s, e) => FillAfter(); r.Tick.Click += (s, e) => touched = true;
            dp.Children.Add(r.Tick);
            ShowWhen(r);
            r.View = dp; rows.Add(r); list.Children.Add(dp);
        }

        // the right-hand text of a row: where playback is, or its length and day; and the "Start here" button
        void ShowWhen(Row r)
        {
            bool playing = playingRow == r;
            string len = r.Seconds > 0 ? Clock(r.Seconds) : "";
            r.When.Text = playing ? Clock(player.Position.TotalSeconds) + " / " + len
                : (r.Start > 0 ? "from " + Clock(r.Start) + " of " + len : len) + "     " + new FileInfo(r.File).LastWriteTime.ToString("ddd HH:mm");
            r.When.Foreground = playing ? Gold : Dim;
            r.Cut.Content = playing ? "Start here" : "From the top";
            r.Cut.Visibility = playing || r.Start > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void TogglePlay(Row r)
        {
            bool was = playingRow == r;
            StopPlay();
            if (was) return;
            try
            {
                player.Open(new Uri(r.File)); player.Position = TimeSpan.FromSeconds(r.Start); player.Play();
                playingRow = r; r.Play.Content = "■"; r.Play.ToolTip = "Stop"; playTick.Start(); ShowWhen(r);
            }
            catch (Exception ex) { status.Text = "Could not play it: " + ex.Message; status.Foreground = Coral; }
        }

        void StopPlay()
        {
            var r = playingRow; playingRow = null;
            if (playTick != null) playTick.Stop();
            try { player.Stop(); } catch { }
            if (r != null) { r.Play.Content = "▶"; r.Play.ToolTip = "Listen to this take"; ShowWhen(r); }
        }

        // Measures every take in the background: a silent one is marked and never chosen for you.
        void CheckSound()
        {
            var todo = rows.Where(r => r.File.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)).ToList();
            System.Threading.ThreadPool.QueueUserWorkItem(o =>
            {
                foreach (var r in todo)
                {
                    var st = WavStats.Analyse(r.File, 8); var row = r;
                    Dispatcher.BeginInvoke((Action)(() =>
                    {
                        if (st.Error != null) return;
                        row.Grade = st.Grade;
                        row.Note.Text = st.Grade == 0 ? "good sound" : st.Verdict.StartsWith("Silent") ? "silent" : st.Verdict.StartsWith("Too loud") ? "too loud in places" : "quiet";
                        row.Note.Foreground = st.Grade == 0 ? Green : st.Grade == 1 ? Gold : Coral; row.Note.ToolTip = st.Verdict;
                        if (st.Grade == 2 && row.Tick.IsChecked == true && !touched)
                        {   // swap a silent pick for the newest take of the same script that has sound (or is not measured yet)
                            row.Tick.IsChecked = false;
                            string key = Regex.Replace(System.IO.Path.GetFileName(row.File), @"_take_\d+.*$", "");
                            var alt = rows.Where(x => x != row && x.Grade != 2 && x.Seconds >= 20 && Regex.Replace(System.IO.Path.GetFileName(x.File), @"_take_\d+.*$", "") == key)
                                .OrderByDescending(x => System.IO.Path.GetFileName(x.File), StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                            if (alt != null && !rows.Any(x => x.Tick.IsChecked == true && Regex.Replace(System.IO.Path.GetFileName(x.File), @"_take_\d+.*$", "") == key)) alt.Tick.IsChecked = true;
                        }
                    }));
                }
            });
        }

        Button SmallBtn(string t, string tip, Action click)
        {
            var b = new Button { Content = t, FontSize = 11, Width = 26, Height = 22, Margin = new Thickness(2, 0, 0, 0), Background = Back, Foreground = Dim, BorderThickness = new Thickness(0),
                ToolTip = tip, Cursor = Cursors.Hand };
            b.Click += (s, e) => click();
            return b;
        }

        void Move(Row r, int d)
        {
            int i = rows.IndexOf(r), j = i + d;
            if (j < 0 || j >= rows.Count) return;
            rows.RemoveAt(i); rows.Insert(j, r);
            list.Children.RemoveAt(i); list.Children.Insert(j, r.View);
        }

        void AddFiles()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "Sound files|*.wav;*.mp3;*.m4a;*.flac;*.mp4|All files|*.*", Title = "Add takes" };
            if (Directory.Exists(takesDir)) dlg.InitialDirectory = takesDir;
            if (dlg.ShowDialog(this) != true) return;
            foreach (var f in dlg.FileNames) if (!rows.Any(x => string.Equals(x.File, f, StringComparison.OrdinalIgnoreCase))) AddRow(f, true);
            FillAfter();
        }

        List<string> Chosen() { return rows.Where(r => r.Tick.IsChecked == true).Select(r => r.File).ToList(); }
        // what edit_podcast gets: the file, or file@start- when a false start was cut off with "Start here"
        List<string> ChosenSpecs() { return rows.Where(r => r.Tick.IsChecked == true)
            .Select(r => r.Start > 0 ? r.File + "@" + r.Start.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "-" : r.File).ToList(); }

        void FillAfter()
        {
            if (afterBox == null) return;
            int n = Math.Max(1, Chosen().Count), keep = afterBox.SelectedIndex;
            afterBox.Items.Clear();
            afterBox.Items.Add("before part 1");
            for (int i = 1; i <= n; i++) afterBox.Items.Add(i == n ? "at the end" : "after part " + i);
            afterBox.SelectedIndex = keep >= 0 && keep < afterBox.Items.Count ? keep : Math.Min(Math.Max(0, cfg.PodcastMusicAfter), afterBox.Items.Count - 1);
        }

        void ShowMusic()
        {
            bool m = !string.IsNullOrEmpty(cfg.PodcastMusic) && File.Exists(cfg.PodcastMusic), b = !string.IsNullOrEmpty(cfg.PodcastBed) && File.Exists(cfg.PodcastBed);
            musicLabel.Text = m ? System.IO.Path.GetFileName(cfg.PodcastMusic) : "none"; musicLabel.Foreground = m ? Ink : Dim; musicLabel.ToolTip = m ? cfg.PodcastMusic : null;
            bedLabel.Text = b ? System.IO.Path.GetFileName(cfg.PodcastBed) : "none"; bedLabel.Foreground = b ? Ink : Dim; bedLabel.ToolTip = b ? cfg.PodcastBed : null;
            if (afterBox != null) afterBox.Visibility = underBox.Visibility = m ? Visibility.Visible : Visibility.Collapsed;
        }

        void PickMusic(bool piece)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Music|*.wav;*.mp3;*.m4a;*.flac|All files|*.*", Title = piece ? "Music to listen to" : "Quiet music under your voice" };
            string cur = piece ? cfg.PodcastMusic : cfg.PodcastBed;
            try { if (!string.IsNullOrEmpty(cur)) dlg.InitialDirectory = System.IO.Path.GetDirectoryName(cur); } catch { }
            if (dlg.ShowDialog(this) != true) return;
            if (piece) cfg.PodcastMusic = dlg.FileName; else cfg.PodcastBed = dlg.FileName;
            ShowMusic(); save();
        }

        static string Q(string s) { return "\"" + s + "\""; }

        void Build()
        {
            if (proc != null && !proc.HasExited) return;
            StopPlay();
            var takes = ChosenSpecs();
            if (takes.Count == 0) { status.Text = "Tick at least one take first."; status.Foreground = Coral; return; }
            string script = System.IO.Path.Combine(appDir, "edit_podcast.py");
            if (blender == null || !File.Exists(script)) { status.Text = "Blender or edit_podcast.py was not found, so I cannot build here."; status.Foreground = Coral; return; }
            string name = Regex.Replace(nameBox.Text.Trim(), @"[^\w\-]+", "_"); if (name.Length == 0) name = "podcast";
            cfg.PodcastMusicAfter = Math.Max(0, afterBox.SelectedIndex); cfg.PodcastMusicUnder = Math.Max(0, underBox.SelectedIndex) * 30; save();

            var a = new StringBuilder();
            a.Append("-b --factory-startup -P " + Q(script) + " -- --clean --name " + name + " --target 0-999");
            foreach (var t in takes) a.Append(" --seg " + Q(t));
            bool music = !string.IsNullOrEmpty(cfg.PodcastMusic) && File.Exists(cfg.PodcastMusic);
            if (music)
            {
                a.Append(" --music " + Q(cfg.PodcastMusic) + " --music-after " + cfg.PodcastMusicAfter + " --music-start 0 --music-len 600 --music-db -2");
                if (cfg.PodcastMusicUnder > 0 && cfg.PodcastMusicAfter > 0) a.Append(" --music-under-last " + cfg.PodcastMusicUnder);
            }
            if (!string.IsNullOrEmpty(cfg.PodcastBed) && File.Exists(cfg.PodcastBed)) a.Append(" --bed " + Q(cfg.PodcastBed) + " --bed-db -24");

            string fast = System.IO.Path.GetFullPath(System.IO.Path.Combine(appDir, "..", "Blender", "tools", "run_fast.ps1"));
            var psi = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = appDir,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            if (File.Exists(fast)) { psi.FileName = "powershell.exe"; psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -File " + Q(fast) + " " + Q(blender) + " " + a; }
            else { psi.FileName = blender; psi.Arguments = a.ToString(); }

            output.Clear(); log.Text = ""; log.Visibility = Visibility.Visible; resultWav = null; pausesFile = null;
            playBtn.Visibility = folderBtn.Visibility = pausesBtn.Visibility = Visibility.Collapsed;
            buildBtn.IsEnabled = false; buildBtn.Content = "Building...";
            bar.Value = 0; bar.Visibility = Visibility.Visible; status.Foreground = Gold;
            status.Text = "Step 1 of 5: reading " + takes.Count + " take" + (takes.Count == 1 ? "" : "s") + " and trimming the ends...";
            try
            {
                proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                proc.OutputDataReceived += (s, e) => { if (e.Data != null) Dispatcher.BeginInvoke((Action)(() => Line(e.Data))); };
                proc.ErrorDataReceived += (s, e) => { if (e.Data != null) Dispatcher.BeginInvoke((Action)(() => { output.AppendLine(e.Data); })); };
                proc.Exited += (s, e) => Dispatcher.BeginInvoke((Action)Done);
                proc.Start(); proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
            }
            catch (Exception ex) { status.Text = "Could not start the build: " + ex.Message; status.Foreground = Coral; buildBtn.IsEnabled = true; buildBtn.Content = "Build the podcast"; bar.Visibility = Visibility.Collapsed; }
        }

        string trimLine = "", checkLine = "", doneLine = "";

        void Line(string l)
        {
            output.AppendLine(l);
            bool show = l.StartsWith("SEG") || l.StartsWith("CLEAN") || l.StartsWith("TRIM") || l.StartsWith("MUSIC") || l.StartsWith("DONE") || l.StartsWith("edit_podcast") || l.Contains("Error");
            if (!show) return;
            log.AppendText(l + "\n"); log.ScrollToEnd();
            if (l.StartsWith("SEG")) { bar.Value = 1; status.Text = "Step 2 of 5: cleaning your voice with the sound check's settings..."; }
            else if (l.StartsWith("CLEAN")) { bar.Value = 2; status.Text = "Step 3 of 5: listening for pauses and stumbles (this is the slow part)..."; }
            else if (l.StartsWith("TRIM PAUSES")) { trimLine = l; bar.Value = 3; status.Text = "Step 4 of 5: adding the music..."; }
            else if (l.StartsWith("TRIM CHECK BY EAR")) checkLine = l;
            else if (l.StartsWith("TRIM details:")) pausesFile = l.Substring("TRIM details:".Length).Trim();
            else if (l.StartsWith("MUSIC")) { bar.Value = 4; status.Text = "Step 5 of 5: setting the loudness and saving..."; }
            else if (l.StartsWith("DONE")) doneLine = l;
        }

        void Done()
        {
            buildBtn.IsEnabled = true; buildBtn.Content = "Build again"; bar.Visibility = Visibility.Collapsed;
            var m = Regex.Match(doneLine, @"^DONE (.+\.mp3)\s+(\d+:\d\d)\s+(-?[\d.]+) LUFS");
            if (!m.Success)
            {
                status.Foreground = Coral;
                string all = output.ToString().Trim(); var last = all.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).LastOrDefault() ?? "";
                status.Text = "The build did not finish. " + (last.Length > 220 ? last.Substring(0, 220) : last);
                log.Text = all.Length > 4000 ? all.Substring(all.Length - 4000) : all; log.ScrollToEnd();
                return;
            }
            string mp3 = m.Groups[1].Value.Trim(); resultWav = System.IO.Path.ChangeExtension(mp3, ".wav");
            var tm = Regex.Match(trimLine, @"(\d+) trimmed, ([\d.]+) s removed"); var cm = Regex.Match(checkLine, @"(\d+) possible");
            status.Foreground = Green;
            status.Text = "Done.  " + System.IO.Path.GetFileName(mp3) + "  is  " + m.Groups[2].Value + "  long."
                + (tm.Success ? "  Pauses tightened: " + tm.Groups[1].Value + " (" + tm.Groups[2].Value + " s saved)." : "")
                + (cm.Success ? "  " + cm.Groups[1].Value + " spot" + (cm.Groups[1].Value == "1" ? "" : "s") + " to check by ear." : "  No stumbles found.");
            playBtn.Visibility = folderBtn.Visibility = Visibility.Visible;
            pausesBtn.Visibility = pausesFile != null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // "Make the video": one take in, a finished wide video and a tall one out. Runs make_edit.py (the same steps as
    // Edit Take.bat) and says what is happening in plain words.
    public class VideoMaker : Window
    {
        static SolidColorBrush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
        static readonly Brush Back = B(0x10, 0x14, 0x16), Ink = B(0xE8, 0xEC, 0xEC), Dim = B(0x8A, 0x96, 0x98), Coral = B(0xFF, 0x80, 0x66),
            Panel = B(0x1C, 0x23, 0x26), Green = B(0x7B, 0xD3, 0x8A), Gold = B(0xF4, 0xD6, 0x6F);

        readonly string appDir, python, blender; readonly Action<string, string> watch;
        ComboBox takeBox; CheckBox wideBox, tallBox, lookBox; TextBlock status; ProgressBar bar; TextBox log;
        Button makeBtn, wideBtn, tallBtn, folderBtn, reviewBtn;
        Process proc; System.Windows.Threading.DispatcherTimer reviewTick; DateTime reviewBegan; bool reviewSeen; readonly StringBuilder output = new StringBuilder(); string take, lastStep = ""; int stepN, stepCount; bool finished;

        public VideoMaker(string appDir, string takesDir, string python, string blender, string startTake, Action<string, string> watch)
        {
            this.appDir = appDir; this.python = python; this.blender = blender; this.watch = watch;
            Title = "Make the video"; Closed += (s, e) => { if (reviewTick != null) { reviewTick.Stop(); reviewTick = null; } }; Width = 760; Height = 560; MinWidth = 560; MinHeight = 440; Background = Back; Topmost = true;
            WindowStartupLocation = WindowStartupLocation.CenterScreen; FontFamily = new FontFamily("Segoe UI");
            var root = new StackPanel { Margin = new Thickness(22, 16, 22, 16) };
            root.Children.Add(new TextBlock { Text = "Make the video", Foreground = Ink, FontSize = 22, FontWeight = FontWeights.Bold });
            root.Children.Add(new TextBlock { Foreground = Dim, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 14),
                Text = "Pick a take. I cut off the start and the end, follow your face with wide and close shots, apply your look, " +
                       "master the sound and add captions." });

            takeBox = new ComboBox { FontSize = 14, Margin = new Thickness(0, 0, 0, 12) };
            var files = !Directory.Exists(takesDir) ? new List<FileInfo>() : new DirectoryInfo(takesDir).GetFiles("*_take_*.mp4")
                .Where(f => !f.Name.Contains("_BAD.")).OrderByDescending(f => f.LastWriteTime).ToList();
            if (startTake != null && File.Exists(startTake) && !files.Any(f => string.Equals(f.FullName, startTake, StringComparison.OrdinalIgnoreCase)))
                files.Insert(0, new FileInfo(startTake));
            foreach (var f in files)
            {
                var it = new ComboBoxItem { Content = f.Name + "      " + f.LastWriteTime.ToString("ddd d MMM HH:mm") + "   " + (f.Length / 1048576) + " MB", Tag = f.FullName };
                takeBox.Items.Add(it);
                if (startTake != null && string.Equals(f.FullName, startTake, StringComparison.OrdinalIgnoreCase)) takeBox.SelectedItem = it;
            }
            if (takeBox.SelectedItem == null && takeBox.Items.Count > 0) takeBox.SelectedIndex = 0;
            root.Children.Add(Label("Take")); root.Children.Add(takeBox);

            root.Children.Add(Label("Make"));
            wideBox = Check("Wide, for YouTube  (16:9, subtitles in a file beside it)", true);
            tallBox = Check("Tall, for Shorts, Reels and TikTok  (9:16, captions on the picture)", true);
            string look = "evening";
            try { look = System.IO.Path.GetFileNameWithoutExtension(LookWindow.ActiveLook(appDir)); } catch { }
            lookBox = Check("Use my look  (\"" + look + "\", picked in menu > Picture > Look)", true);
            root.Children.Add(wideBox); root.Children.Add(tallBox); root.Children.Add(lookBox);

            status = new TextBlock { Foreground = Gold, FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 6) };
            bar = new ProgressBar { Height = 8, Minimum = 0, Maximum = 5, Visibility = Visibility.Collapsed, Foreground = Coral, Background = Panel, BorderThickness = new Thickness(0) };
            root.Children.Add(status); root.Children.Add(bar);
            var btns = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            makeBtn = Btn("Make the video", true, Make);
            wideBtn = Btn("▶  Watch the wide one", true, () => Watch("_16x9")); tallBtn = Btn("▶  Watch the tall one", true, () => Watch("_9x16"));
            folderBtn = Btn("Open its folder", false, () => { string f = Out("_16x9"); if (!File.Exists(f)) f = Out("_9x16"); if (File.Exists(f)) Process.Start("explorer.exe", "/select,\"" + f + "\""); });
            // "Review this edit": the editor's expert reviewers (the user's own AI) read the finished edit. It runs in its own
            // console window (Review Edit (AI).bat in the editor's folder), says what it will send, and asks before sending.
            reviewBtn = Btn("Review this edit", false, ReviewEdit);
            reviewBtn.ToolTip = "Your own AI reads the measurements of this edit and lists what to fix. It asks before anything is sent.";
            wideBtn.Visibility = tallBtn.Visibility = folderBtn.Visibility = reviewBtn.Visibility = Visibility.Collapsed;
            btns.Children.Add(makeBtn); btns.Children.Add(wideBtn); btns.Children.Add(tallBtn); btns.Children.Add(folderBtn); btns.Children.Add(reviewBtn);
            root.Children.Add(btns);
            log = new TextBox { IsReadOnly = true, Background = Panel, Foreground = Dim, BorderThickness = new Thickness(0), FontFamily = new FontFamily("Consolas"), FontSize = 12,
                Height = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
            root.Children.Add(log);
            Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            takeBox.SelectionChanged += (s, e) => ShowExisting();
            Closing += (s, e) =>
            {
                if (proc != null && !proc.HasExited)
                {
                    if (MessageBox.Show(this, "The video is still being made. Stop it?", "Make the video", MessageBoxButton.YesNo) != MessageBoxResult.Yes) { e.Cancel = true; return; }
                    KillTree();
                }
            };
            if (takeBox.Items.Count == 0) { status.Text = "No video takes here yet (" + takesDir + "). Record one in video mode first."; makeBtn.IsEnabled = false; }
            else ShowExisting();
        }

        TextBlock Label(string t) { return new TextBlock { Text = t.ToUpperInvariant(), Foreground = Dim, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4) }; }
        CheckBox Check(string t, bool on) { return new CheckBox { IsChecked = on, Margin = new Thickness(0, 3, 0, 3), Content = new TextBlock { Text = t, Foreground = Ink, FontSize = 14 } }; }
        Button Btn(string text, bool primary, Action click)
        {
            var b = new Button { Content = text, FontSize = 14, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 6), Cursor = Cursors.Hand,
                Background = primary ? Coral : Panel, Foreground = primary ? Back : Ink, BorderThickness = new Thickness(0), FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal };
            b.Click += (s, e) => click();
            return b;
        }

        string Take() { var it = takeBox.SelectedItem as ComboBoxItem; return it == null ? null : (string)it.Tag; }
        string Out(string shape)
        {
            string t = take ?? Take(); if (t == null) return "";
            return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(t)), "edit", System.IO.Path.GetFileNameWithoutExtension(t) + shape + ".mp4");
        }

        // a take that was already made into a video: offer to watch it straight away
        void ShowExisting()
        {
            if (proc != null && !proc.HasExited) return;
            take = Take(); bool w = File.Exists(Out("_16x9")), t = File.Exists(Out("_9x16"));
            wideBtn.Visibility = w ? Visibility.Visible : Visibility.Collapsed; tallBtn.Visibility = t ? Visibility.Visible : Visibility.Collapsed;
            folderBtn.Visibility = w || t ? Visibility.Visible : Visibility.Collapsed;
            reviewBtn.Visibility = w && File.Exists(System.IO.Path.Combine(appDir, "Review Edit (AI).bat")) ? Visibility.Visible : Visibility.Collapsed;
            makeBtn.Content = w || t ? "Make it again" : "Make the video";
            status.Foreground = Dim; status.Text = w || t ? "This take already has a video. Watch it, or make it again (for a new look, say)." : "Allow about three minutes for each minute of the take the first time. Most of that is the look; you can leave it running.";
        }

        void ReviewEdit()
        {
            string f = Out("_16x9"), bat = System.IO.Path.Combine(appDir, "Review Edit (AI).bat");
            if (!File.Exists(f) || !File.Exists(bat)) return;
            // one review at a time: a second click used to open a second window
            if (reviewTick != null || ReviewWindowOpen())
            { status.Foreground = Gold; status.Text = "The review window is already open. If you cannot see it, look for \"Review this edit\" on the taskbar."; return; }
            // the edit folder holds every take's video, so the review is told which take this is
            string name = System.IO.Path.GetFileNameWithoutExtension(f); name = name.Substring(0, name.Length - "_16x9".Length);
            try
            {
                Process.Start(new ProcessStartInfo(bat, "\"" + System.IO.Path.GetDirectoryName(f) + "\" \"" + name + "\"") { UseShellExecute = true, WorkingDirectory = appDir, WindowStyle = ProcessWindowStyle.Hidden });
                status.Foreground = Gold; status.Text = "The review window is opening (a few seconds). It asks before anything is sent.";
                reviewBtn.IsEnabled = false; reviewBtn.Content = "Review window is open";
                // The .bat hands over to its own window and ends at once, so the window itself is watched: the button
                // comes back when that window has closed (or never appeared within 25 seconds).
                reviewBegan = DateTime.Now; reviewSeen = false;
                reviewTick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                reviewTick.Tick += (s, e) =>
                {
                    bool open = ReviewWindowOpen();
                    if (open) { reviewSeen = true; return; }
                    if (reviewSeen || (DateTime.Now - reviewBegan).TotalSeconds > 25) ReviewClosed();
                };
                reviewTick.Start();
            }
            catch (Exception ex) { status.Text = "Could not start the review: " + ex.Message; status.Foreground = Coral; }
        }

        // the editor's review windows are PowerShell windows whose titles start with "Review"
        // (this app is a PowerShell process too, so it leaves itself out)
        static string reviewTitle = "Review";
        static bool ReviewWindowOpen()
        {
            try
            {
                int me = Process.GetCurrentProcess().Id;
                foreach (var p in Process.GetProcessesByName("powershell"))
                    using (p) { try { if (p.Id != me && (p.MainWindowTitle ?? "").StartsWith(reviewTitle, StringComparison.OrdinalIgnoreCase)) return true; } catch { } }
            }
            catch { }
            return false;
        }

        void ReviewClosed()
        {
            if (reviewTick != null) { reviewTick.Stop(); reviewTick = null; }
            reviewBtn.IsEnabled = true; reviewBtn.Content = "Review this edit";
            if (status.Text.StartsWith("The review window is"))
            {
                status.Foreground = reviewSeen ? Dim : Coral;
                status.Text = reviewSeen ? "The review window was closed. Its notes, if it made any, are in the edit folder: Open its folder, then review."
                                         : "The review window did not open. Try again, or drag the edit folder onto \"Review Edit (AI).bat\" in the TakeEditor folder to see why.";
            }
        }

        void Watch(string shape)
        {
            string f = Out(shape);
            if (File.Exists(f) && watch != null) watch(f, (shape == "_16x9" ? "Wide video:  " : "Tall video:  ") + System.IO.Path.GetFileName(f));
        }

        void KillTree()
        {
            try { var k = Process.Start(new ProcessStartInfo("taskkill", "/PID " + proc.Id + " /T /F") { UseShellExecute = false, CreateNoWindow = true }); if (k != null) k.WaitForExit(4000); } catch { }
        }

        void Make()
        {
            if (proc != null && !proc.HasExited) return;
            take = Take();
            if (take == null) return;
            var shapes = new List<string>(); if (wideBox.IsChecked == true) shapes.Add("16x9"); if (tallBox.IsChecked == true) shapes.Add("9x16");
            if (shapes.Count == 0) { status.Text = "Tick wide, tall or both first."; status.Foreground = Coral; return; }
            string script = System.IO.Path.Combine(appDir, "make_edit.py");
            if (python == null || !File.Exists(python) || !File.Exists(script) || blender == null)
            { status.Text = "The video tools (Python, Blender or make_edit.py) were not found, so I cannot make it here."; status.Foreground = Coral; return; }
            var psi = new ProcessStartInfo(python, "-u \"" + script + "\" \"" + take + "\" --shapes " + string.Join(",", shapes) + (lookBox.IsChecked == true ? "" : " --no-grade"))
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = appDir,
                  StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            psi.EnvironmentVariables["TELEPROMPTER_BLENDER"] = blender; psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            output.Clear(); log.Text = ""; log.Visibility = Visibility.Visible; finished = false; lastStep = ""; stepN = 0;
            stepCount = 1 + (lookBox.IsChecked == true ? 1 : 0) + shapes.Count; bar.Maximum = stepCount; bar.Value = 0; bar.Visibility = Visibility.Visible;
            wideBtn.Visibility = tallBtn.Visibility = folderBtn.Visibility = reviewBtn.Visibility = Visibility.Collapsed;
            makeBtn.IsEnabled = false; makeBtn.Content = "Working..."; takeBox.IsEnabled = false;
            began = DateTime.Now; Step("finding your face and timing your words...");
            try
            {
                proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                proc.OutputDataReceived += (s, e) => { if (e.Data != null) Dispatcher.BeginInvoke((Action)(() => Line(e.Data))); };
                proc.ErrorDataReceived += (s, e) => { if (e.Data != null) Dispatcher.BeginInvoke((Action)(() => { output.AppendLine(e.Data); })); };
                proc.Exited += (s, e) => Dispatcher.BeginInvoke((Action)Done);
                proc.Start(); proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
            }
            catch (Exception ex) { status.Text = "Could not start: " + ex.Message; status.Foreground = Coral; makeBtn.IsEnabled = true; makeBtn.Content = "Make the video"; takeBox.IsEnabled = true; bar.Visibility = Visibility.Collapsed; }
        }

        string stepText = ""; DateTime began; System.Windows.Threading.DispatcherTimer clock;
        void Step(string what)
        {
            stepN++; bar.Value = stepN - 1; status.Foreground = Gold;
            SayStep(what);
        }
        // the step, and how long it has been going, so a slow step never looks stuck
        void SayStep(string what)
        {
            stepText = "Step " + Math.Min(stepN, stepCount) + " of " + stepCount + ": " + what;
            if (clock == null)
            {
                clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                clock.Tick += (s, e) => { if (proc != null && !proc.HasExited) { var d = DateTime.Now - began; status.Text = stepText + "   (" + (int)d.TotalMinutes + ":" + d.Seconds.ToString("00") + " so far)"; } else clock.Stop(); };
            }
            status.Text = stepText; clock.Start();
        }

        void Line(string l)
        {
            output.AppendLine(l);
            if (l.Trim().Length == 0) return;
            log.AppendText(l + "\n"); log.ScrollToEnd();
            string key = l.StartsWith("DEPTH") ? "DEPTH" : l.StartsWith("GRADE") ? "GRADE" : l.StartsWith("EDIT 16x9") ? "W" : l.StartsWith("EDIT 9x16") ? "T" : "";
            if (key.Length > 0 && key != lastStep)
            {
                bool depthThenGrade = lastStep == "DEPTH" && key == "GRADE";     // both belong to the look's step
                lastStep = key;
                var est = Regex.Match(l, @"\((about \d+ min)\)");          // make_edit.py says how long the look will take
                string what = key == "DEPTH" ? "measuring distance for the background blur (about as long as the take itself)..."
                    : key == "GRADE" ? (l.Contains("reusing") ? "your look is already on this take..." : "applying your look (the slow part" + (est.Success ? ", " + est.Groups[1].Value : "") + ")...")
                    : key == "W" ? "cutting the wide video..." : "cutting the tall video and drawing the captions...";
                if (depthThenGrade) SayStep(what); else Step(what);
            }
            if (l.StartsWith("QA checking")) SayStep("checking the finished video (faces, cuts, sound, captions)...");
            if (l.StartsWith("DONE ")) finished = true;
        }

        void Done()
        {
            makeBtn.IsEnabled = true; takeBox.IsEnabled = true; bar.Visibility = Visibility.Collapsed;
            bool w = File.Exists(Out("_16x9")), t = File.Exists(Out("_9x16"));
            if (!finished)
            {
                status.Foreground = Coral; makeBtn.Content = "Try again";
                string all = output.ToString().Trim(); var last = all.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).LastOrDefault() ?? "";
                var ns = Regex.Match(all, @"PLAN no script at (.+?\.txt)");
                status.Text = ns.Success ? "I need the script this take was read from, to time the captions, and it is not where it was: " + ns.Groups[1].Value + ". Put the text file back there and try again."
                    : "The video was not finished. " + (last.Length > 220 ? last.Substring(0, 220) : last);
                log.Text = all.Length > 4000 ? all.Substring(all.Length - 4000) : all; log.ScrollToEnd();
                return;
            }
            makeBtn.Content = "Make it again";
            // the quality check's verdict (qa_edit.py): a video with a FAIL is shown as needing a look, not as ready
            var fails = output.ToString().Split('\n').Select(x => x.Trim()).Where(x => x.StartsWith("QA   FAIL")).Select(x => x.Substring(9).Trim()).ToList();
            if (fails.Count > 0)
            {
                status.Foreground = Gold;
                status.Text = "Done, but the quality check found " + fails.Count + " problem" + (fails.Count == 1 ? "" : "s") + ": " + (fails[0].Length > 150 ? fails[0].Substring(0, 150) : fails[0]) +
                    (fails.Count > 1 ? " (and more, listed below)." : ".") + " The full list is in the _QA.txt file beside the video.";
                log.Text = string.Join("\n", fails); log.Visibility = Visibility.Visible;
            }
            else
            {
                status.Foreground = Green;
                status.Text = "Done. Your video is ready" + (w && t ? ", wide and tall." : ".") + " It passed the quality check. Watch it here, or open its folder to upload it.";
            }
            wideBtn.Visibility = w ? Visibility.Visible : Visibility.Collapsed; tallBtn.Visibility = t ? Visibility.Visible : Visibility.Collapsed;
            folderBtn.Visibility = Visibility.Visible;
            reviewBtn.Visibility = w && File.Exists(System.IO.Path.Combine(appDir, "Review Edit (AI).bat")) ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
