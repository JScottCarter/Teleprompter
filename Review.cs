// The take review card: shown on the strip right after a take is saved.
// It says in plain words whether the sound is usable (silent, too quiet, too loud, good), draws the take, and plays it
// back from any point with a click, so a bad take is caught before the next one is recorded.
// C# 5 only (compiled by Windows PowerShell's Add-Type).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Prompter
{
    public class WavStats
    {
        public double Seconds, PeakDb = -120, SpeechDb = -120, SpeechShare;
        public int Clipped;
        public float[] Env = new float[0];      // the loudest sample in each slice of the take, 0..1
        public string Error;
        public int Grade;                       // 0 good, 1 worth a look, 2 unusable
        public string Verdict = "";

        static double Db(double v) { return v <= 1e-6 ? -120 : 20 * Math.Log10(v); }

        // Reads a WAV (16 / 24 / 32 bit whole numbers or 32 bit float, any channel count) and measures it.
        public static WavStats Analyse(string path, int bins)
        {
            var st = new WavStats();
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var br = new BinaryReader(fs))
                {
                    if (fs.Length < 44 || new string(br.ReadChars(4)) != "RIFF") { st.Error = "not a WAV file"; return st; }
                    br.ReadInt32(); br.ReadChars(4);
                    int tag = 1, ch = 1, rate = 48000, align = 2, bits = 16; long dataPos = -1, dataLen = 0;
                    while (fs.Position + 8 <= fs.Length)
                    {
                        string id = new string(br.ReadChars(4)); long size = br.ReadUInt32(); long next = fs.Position + size + (size & 1);
                        if (id == "fmt ")
                        {
                            tag = br.ReadUInt16(); ch = br.ReadUInt16(); rate = br.ReadInt32(); br.ReadInt32(); align = br.ReadUInt16(); bits = br.ReadUInt16();
                            if (tag == 0xFFFE && size >= 26) { br.ReadBytes(8); tag = br.ReadUInt16(); }
                        }
                        else if (id == "data") { dataPos = fs.Position; dataLen = Math.Min(size == 0 ? long.MaxValue : size, fs.Length - fs.Position); break; }
                        if (next > fs.Length) break;
                        fs.Position = next;
                    }
                    if (dataPos < 0 || ch < 1 || align < 1 || rate < 1) { st.Error = "no sound in the file"; return st; }
                    int bytes = bits / 8;
                    if (!((tag == 1 && (bytes == 2 || bytes == 3 || bytes == 4)) || (tag == 3 && bytes == 4))) { st.Error = "a WAV format this check does not read"; return st; }
                    long frames = dataLen / align;
                    st.Seconds = frames / (double)rate;
                    if (frames == 0) { st.Error = "the file is empty"; return st; }
                    bins = (int)Math.Max(1, Math.Min(bins, frames));
                    st.Env = new float[bins];
                    int win = Math.Max(1, rate / 20);      // 50 ms
                    double peak = 0, winSum = 0, speechSum = 0; int winN = 0; long speechWins = 0, wins = 0;
                    double gate = Math.Pow(10, -45 / 20.0); gate *= gate;
                    fs.Position = dataPos;
                    var buf = new byte[align * 16384];
                    long done = 0;
                    while (done < frames)
                    {
                        int want = (int)Math.Min(16384, frames - done);
                        int got = 0, need = want * align;
                        while (got < need) { int r = fs.Read(buf, got, need - got); if (r <= 0) break; got += r; }
                        int n = got / align; if (n == 0) break;
                        for (int i = 0; i < n; i++)
                        {
                            double sum = 0; bool clip = false;
                            for (int c = 0; c < ch; c++)
                            {
                                int o = i * align + c * bytes; double v;
                                if (tag == 3) v = BitConverter.ToSingle(buf, o);
                                else if (bytes == 2) v = BitConverter.ToInt16(buf, o) / 32768.0;
                                else if (bytes == 3) v = ((buf[o] | (buf[o + 1] << 8) | ((sbyte)buf[o + 2] << 16))) / 8388608.0;
                                else v = BitConverter.ToInt32(buf, o) / 2147483648.0;
                                if (Math.Abs(v) >= 0.999) clip = true;
                                sum += v;
                            }
                            double m = sum / ch, a = Math.Abs(m);
                            if (clip) st.Clipped++;
                            if (a > peak) peak = a;
                            int b = (int)((done + i) * bins / frames);
                            if (a > st.Env[b]) st.Env[b] = (float)a;
                            winSum += m * m; winN++;
                            if (winN == win)
                            {
                                double e = winSum / winN; wins++;
                                if (e > gate) { speechSum += e; speechWins++; }
                                winSum = 0; winN = 0;
                            }
                        }
                        done += n;
                    }
                    st.PeakDb = Db(peak);
                    st.SpeechShare = wins > 0 ? speechWins / (double)wins : 0;
                    st.SpeechDb = speechWins > 0 ? 10 * Math.Log10(speechSum / speechWins) : -120;
                }
            }
            catch (Exception ex) { st.Error = ex.Message; return st; }
            st.Judge();
            return st;
        }

        void Judge()
        {
            var inv = CultureInfo.InvariantCulture;
            if (PeakDb < -50 || SpeechShare < 0.02)
            { Grade = 2; Verdict = "Silent. The mic picked up nothing: check Sound > Microphone, then record again."; }
            else if (Clipped >= 100)
            { Grade = 1; Verdict = "Too loud in places (" + Clipped + " clipped samples). Sit back a little, or run the Sound check again."; }
            else if (SpeechDb < -38)
            { Grade = 1; Verdict = "Quiet: your voice sits at " + SpeechDb.ToString("0", inv) + " dB. It can be lifted, but closer to the mic is cleaner."; }
            else
            {
                Grade = 0;
                Verdict = "Good level: voice " + SpeechDb.ToString("0", inv) + " dB, peaks " + PeakDb.ToString("0", inv) + " dB"
                    + (Clipped > 0 ? " (" + Clipped + " samples touched the top, not audible)." : ".");
            }
        }
    }

    // The take drawn as a row of bars. The part already played is bright; a click asks to play from there.
    public class WaveView : FrameworkElement
    {
        public float[] Env = new float[0];
        public double Progress = -1;             // 0..1 while playing or paused, below 0 = not started
        public Brush Ahead = Brushes.Gray, Played = Brushes.White, Head = Brushes.Orange, Back = Brushes.Transparent;
        public event Action<double> Seek;

        public WaveView() { Cursor = Cursors.Hand; ToolTip = "Click to play from here"; }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (Seek != null && ActualWidth > 0) Seek(Math.Max(0, Math.Min(1, e.GetPosition(this).X / ActualWidth)));
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));      // also makes the whole area clickable
            if (Env.Length == 0 || w < 4 || h < 4) return;
            double step = 3, mid = h / 2; int cols = (int)(w / step);
            float top = 0.05f; foreach (float v in Env) if (v > top) top = v;      // quiet takes still fill the height
            for (int x = 0; x < cols; x++)
            {
                int a = (int)((long)x * Env.Length / cols), b = Math.Max(a + 1, (int)((long)(x + 1) * Env.Length / cols));
                float v = 0; for (int i = a; i < b && i < Env.Length; i++) if (Env[i] > v) v = Env[i];
                double bar = Math.Max(1, v / top * (h - 2));
                bool played = Progress >= 0 && (x + 0.5) / cols <= Progress;
                dc.DrawRectangle(played ? Played : Ahead, null, new Rect(x * step, mid - bar / 2, 2, bar));
            }
            if (Progress >= 0) dc.DrawRectangle(Head, null, new Rect(Math.Max(0, Math.Min(w - 2, Progress * w - 1)), 0, 2, h));
        }
    }

    public class TakeReview : Border
    {
        static SolidColorBrush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
        static readonly SolidColorBrush Cream = B(0xF4, 0xF2, 0xE9), Gold = B(0xF4, 0xD6, 0x6F), Coral = B(0xFC, 0x7B, 0x48),
            Dim = B(0x9A, 0xA4, 0xA2), Green = B(0x7B, 0xD3, 0x8A), Bars = B(0x4F, 0x6B, 0x69);

        public event Action Again, Bad, Folder, Closed, MakeVideo;
        public static string AudioTool;       // take_audio.ps1: pulls the sound out of a video take so it can be judged
        public string File { get; private set; }
        public bool IsOpen { get { return Visibility == Visibility.Visible; } }
        public WavStats Stats { get; private set; }

        readonly TextBlock title, verdict, time;
        readonly WaveView wave;
        readonly System.Windows.Shapes.Rectangle videoBox; readonly VideoDrawing videoDraw; bool isVideo;
        readonly Border playBtn, badBtn, videoBtn;
        readonly MediaPlayer player = new MediaPlayer();
        readonly DispatcherTimer tick;
        bool playing, opened; double seconds; int showId;

        public TakeReview()
        {
            Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x10, 0x14, 0x16));
            Visibility = Visibility.Collapsed;
            var ui = new FontFamily("Segoe UI"); var semi = new FontFamily("Segoe UI Semibold");
            var g = new Grid { Margin = new Thickness(14, 8, 14, 6) };
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 18 });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var head = new DockPanel();
            time = new TextBlock { FontFamily = ui, FontSize = 13, Foreground = Dim, VerticalAlignment = VerticalAlignment.Bottom };
            DockPanel.SetDock(time, Dock.Right); head.Children.Add(time);
            title = new TextBlock { FontFamily = semi, FontSize = 16, Foreground = Cream, TextTrimming = TextTrimming.CharacterEllipsis };
            head.Children.Add(title);
            Grid.SetRow(head, 0); g.Children.Add(head);

            verdict = new TextBlock { FontFamily = ui, FontSize = 13.5, Foreground = Dim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) };
            Grid.SetRow(verdict, 1); g.Children.Add(verdict);

            wave = new WaveView { MaxHeight = 120, Ahead = Bars, Played = Cream, Head = Coral, Back = new SolidColorBrush(Color.FromArgb(0x30, 0x00, 0x00, 0x00)) };
            wave.Seek += f => PlayFrom(f);
            // a video take plays right here: the picture on top, the bar under it shows and sets the position
            videoDraw = new VideoDrawing { Player = player, Rect = new Rect(0, 0, 16, 9) };
            videoBox = new System.Windows.Shapes.Rectangle { Fill = new DrawingBrush(videoDraw) { Stretch = Stretch.Uniform }, Visibility = Visibility.Collapsed,
                Cursor = Cursors.Hand, ToolTip = "Click to play or pause" };
            videoBox.MouseLeftButtonDown += (s, e) => { e.Handled = true; };
            videoBox.MouseLeftButtonUp += (s, e) => { e.Handled = true; TogglePlay(); };
            var stage = new Grid();
            stage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(videoBox, 0); stage.Children.Add(videoBox);
            Grid.SetRow(wave, 0); Grid.SetRowSpan(wave, 2); stage.Children.Add(wave);
            Grid.SetRow(stage, 2); g.Children.Add(stage);
            player.ScrubbingEnabled = true;
            player.MediaOpened += (s, e) =>
            {
                if (player.NaturalVideoWidth > 0) videoDraw.Rect = new Rect(0, 0, player.NaturalVideoWidth, player.NaturalVideoHeight);
                if (player.NaturalDuration.HasTimeSpan && (isVideo || seconds <= 0)) seconds = player.NaturalDuration.TimeSpan.TotalSeconds;
                UpdateTime();
            };

            var row = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
            playBtn = Btn("▶  Play", Cream, "Play the take through your speakers or headphones", TogglePlay);
            row.Children.Add(playBtn);
            row.Children.Add(Btn("✓  Keep", Green, "Keep the take and go back to the script", () => Close()));
            row.Children.Add(Btn("↺  Record again", Coral, "Start a new take from the top", () => { Close(); if (Again != null) Again(); }));
            badBtn = Btn("✕  Bad take", Dim, "Rename the file with _BAD so it is left out later", () => { StopPlayer(); if (Bad != null) Bad(); });
            row.Children.Add(badBtn);
            videoBtn = Btn("★  Make the video", Gold, "Cut, frame, grade and caption this take into a finished video", () => { StopPlayer(); if (MakeVideo != null) MakeVideo(); });
            videoBtn.Visibility = Visibility.Collapsed; row.Children.Add(videoBtn);
            row.Children.Add(Btn("Folder", Dim, "Open the takes folder", () => { if (Folder != null) Folder(); }));
            Grid.SetRow(row, 3); g.Children.Add(row);
            Child = g;

            // a click on the card must not start dragging the strip into a button press; empty areas still drag the strip
            tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            tick.Tick += (s, e) => UpdateTime();
            player.MediaEnded += (s, e) => { playing = false; player.Stop(); wave.Progress = -1; wave.InvalidateVisual(); SetPlay(); tick.Stop(); UpdateTime(); };
            player.MediaFailed += (s, e) => { playing = false; SetPlay(); tick.Stop(); verdict.Text = "Could not play it here: " + e.ErrorException.Message; };
        }

        Border Btn(string label, Brush color, string tip, Action click)
        {
            var t = new TextBlock { Text = label, FontFamily = new FontFamily("Segoe UI Semibold"), FontSize = 13, Foreground = color, VerticalAlignment = VerticalAlignment.Center };
            var b = new Border { Child = t, CornerRadius = new CornerRadius(12), Padding = new Thickness(11, 3, 11, 4), Margin = new Thickness(0, 0, 7, 3),
                BorderThickness = new Thickness(1), BorderBrush = color, Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = tip };
            var hover = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
            b.MouseEnter += (s, e) => { b.Background = hover; };
            b.MouseLeave += (s, e) => { b.Background = Brushes.Transparent; };
            b.MouseLeftButtonDown += (s, e) => { e.Handled = true; };
            b.MouseLeftButtonUp += (s, e) => { e.Handled = true; click(); };
            return b;
        }

        static string Clock(double s) { s = Math.Max(0, s); return ((int)s / 60) + ":" + ((int)s % 60).ToString("00"); }

        // Shows the card for a saved take. Sound takes (.wav) are measured in the background; the card is usable at once.
        public void Show(string file, string heading, double lengthSeconds)
        {
            StopPlayer();
            File = file; Stats = null; seconds = lengthSeconds; int id = ++showId;
            title.Text = heading; verdict.Foreground = Dim; wave.Env = new float[0]; wave.Progress = -1; wave.InvalidateVisual();
            bool wav = file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);
            isVideo = !wav;
            string fn = System.IO.Path.GetFileName(file);       // a raw video take, not something already made from one
            videoBtn.Visibility = isVideo && fn.Contains("_take_") && !fn.Contains("_16x9") && !fn.Contains("_9x16") && !fn.Contains("_graded") ? Visibility.Visible : Visibility.Collapsed;
            videoBox.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetRow(wave, isVideo ? 1 : 0); Grid.SetRowSpan(wave, isVideo ? 1 : 2);
            wave.Height = isVideo ? 10 : double.NaN; wave.Margin = new Thickness(0, isVideo ? 4 : 0, 0, 0);
            SetPlay(); UpdateTime();
            Visibility = Visibility.Visible;
            if (isVideo)
            {   // open it paused, so the first picture shows
                verdict.Text = "Video take. Press Play (or click the picture) to watch it here.";
                if (EnsureOpen()) { player.Pause(); UpdateTime(); }
                if (AudioTool == null || !System.IO.File.Exists(AudioTool)) return;
                verdict.Text = "Video take. Checking the sound...";
            }
            else verdict.Text = "Checking the sound...";
            bool video = isVideo;
            ThreadPool.QueueUserWorkItem(o =>
            {
                string measure = file;
                if (video)
                {   // Windows pulls the sound out as a small WAV (take_audio.ps1), then it is judged like a podcast take
                    measure = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_review_" + id + ".wav");
                    string err = null;
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                            "-NoProfile -ExecutionPolicy Bypass -File \"" + AudioTool + "\" \"" + file + "\" \"" + measure + "\"")
                            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                        using (var p = System.Diagnostics.Process.Start(psi))
                        {
                            string outp = p.StandardOutput.ReadToEnd(); p.WaitForExit();
                            if (!outp.TrimStart().StartsWith("ok")) err = outp.Trim();
                        }
                    }
                    catch (Exception ex) { err = ex.Message; }
                    if (err != null)
                    {
                        Dispatcher.BeginInvoke((Action)(() => { if (id == showId) verdict.Text = "Video take. Press Play (or click the picture) to watch it here."; }));
                        return;
                    }
                }
                var st = WavStats.Analyse(measure, 1200);
                Dispatcher.BeginInvoke((Action)(() =>
                {
                    if (id != showId) return;
                    Stats = st;
                    if (st.Error != null) { verdict.Text = "Could not check the sound: " + st.Error; return; }
                    seconds = st.Seconds; wave.Env = st.Env; wave.InvalidateVisual();
                    verdict.Text = st.Verdict; verdict.Foreground = st.Grade == 0 ? Green : st.Grade == 1 ? Gold : Coral;
                    UpdateTime();
                }));
            });
        }

        public void SetHeading(string heading, string file) { title.Text = heading; if (file != null) File = file; }

        public void Close()
        {
            if (!IsOpen) return;
            StopPlayer(); showId++;
            Visibility = Visibility.Collapsed;
            if (Closed != null) Closed();
        }

        // Stops the sound and lets go of the file (so it can be renamed or rebuilt).
        public void StopPlayer()
        {
            tick.Stop();
            if (opened) { try { player.Stop(); player.Close(); } catch { } }
            opened = false; playing = false; wave.Progress = -1; wave.InvalidateVisual(); SetPlay(); UpdateTime();
        }

        void SetPlay() { ((TextBlock)playBtn.Child).Text = playing ? "❚❚  Pause" : "▶  Play"; }

        void UpdateTime()
        {
            double at = opened ? player.Position.TotalSeconds : 0;
            if (opened && seconds > 0) { wave.Progress = Math.Min(1, at / seconds); wave.InvalidateVisual(); }
            time.Text = seconds > 0 ? (opened ? Clock(at) + " / " : "") + Clock(seconds) : "";
        }

        bool EnsureOpen()
        {
            if (File == null || !System.IO.File.Exists(File)) { verdict.Text = "The file is gone: " + (File ?? ""); return false; }
            if (!opened) { player.Open(new Uri(File)); opened = true; }
            return true;
        }

        public void TogglePlay()
        {
            if (playing) { player.Pause(); playing = false; tick.Stop(); SetPlay(); UpdateTime(); return; }
            if (!EnsureOpen()) return;
            player.Play(); playing = true; tick.Start(); SetPlay();
        }

        void PlayFrom(double fraction)
        {
            if (seconds <= 0 || !EnsureOpen()) return;
            player.Position = TimeSpan.FromSeconds(fraction * seconds);
            if (!playing) { player.Play(); playing = true; tick.Start(); SetPlay(); }
            UpdateTime();
        }
    }
}
