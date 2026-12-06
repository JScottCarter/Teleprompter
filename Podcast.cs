// Podcast (audio only) support: the Sound check window. One reading is recorded on every microphone at once, with and
// without Windows' own voice processing; sound_check.py compares them, picks the best, sets the mic level and chooses
// the voice settings (voice_chain.py). Compiled with Teleprompter.cs (C# 5, .NET Framework).
using System;
using System.Collections;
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
using System.Windows.Media;
using System.Windows.Threading;

namespace Prompter
{
    // ------------------------------------------------------------------ the saved result of a sound check, per mic
    public static class VoiceProfile
    {
        public static string Dir(string appDir) { return System.IO.Path.Combine(appDir, "voice"); }
        public static string PathFor(string appDir, string mic)
        {
            return System.IO.Path.Combine(Dir(appDir), Regex.Replace(string.IsNullOrEmpty(mic) ? "Windows_default" : mic, @"[^A-Za-z0-9\-]+", "_").Trim('_') + ".json");
        }
        public static Dictionary<string, object> Load(string appDir, string mic)
        {
            try
            {
                string p = PathFor(appDir, mic);
                if (File.Exists(p)) return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(p));
            }
            catch { }
            return null;
        }
        public static string Str(Dictionary<string, object> d, string key, string def)
        {
            object v; return d != null && d.TryGetValue(key, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : def;
        }
        public static int Int(Dictionary<string, object> d, string key, int def)
        {
            object v; if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            try { return (int)Math.Round(Convert.ToDouble(v, CultureInfo.InvariantCulture)); } catch { return def; }
        }
        // the second mic the sound check found for the top end of this mic ("" when there is none)
        public static string BlendMic(Dictionary<string, object> d)
        {
            object v; var b = d != null && d.TryGetValue("blend", out v) ? v as Dictionary<string, object> : null;
            return Str(b, "mic", "");
        }
        public static bool BlendOn(Dictionary<string, object> d)
        {
            object v, on; var b = d != null && d.TryGetValue("blend", out v) ? v as Dictionary<string, object> : null;
            if (b == null) return false;
            try { return !b.TryGetValue("on", out on) || on == null || Convert.ToBoolean(on); } catch { return true; }
        }
    }

    // ------------------------------------------------------------------ the Sound check window
    public class SoundCheckWindow : Window
    {
        const string Passage =
            "Thanks for listening. Today I want to talk about something simple that most people skip. " +
            "Six small steps, taken every single day, beat one big push that burns you out by Friday. " +
            "Pick the part that matters, put your phone in another room, and begin before you feel ready. " +
            "That is the whole secret, and it still surprises people.";
        const double QuietSeconds = 3.5, MinRead = 8, MaxRead = 35;
        // the styles sound_check.py renders (TASTES there), with what each one is
        static readonly string[] Styles = {
            "natural|Just the correction this mic and room need",
            "warm|More chest, softer top",
            "bright|Crisper and more open",
            "professional|Clear, even and controlled, like an audiobook",
            "jazz|Late-night radio: deep, smooth, soft top",
            "blues|Forward mids and a little grit" };

        static readonly Brush Back = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x16));
        static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0xE8, 0xEC, 0xEC));
        static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x8A, 0x96, 0x98));
        static readonly Brush Coral = new SolidColorBrush(Color.FromRgb(0xFF, 0x80, 0x66));
        static readonly Brush Panel = new SolidColorBrush(Color.FromRgb(0x1C, 0x23, 0x26));

        readonly string appDir, py, workDir;
        readonly Recorder rec;
        readonly Action<string> saved;         // called with the chosen mic's name after "Use these settings"
        readonly string currentMic;

        TextBlock head, big, body;
        StackPanel micBox, playRow;
        Button goBtn, useBtn, lastBtn;
        CheckBox blendBox;                     // "blend in the second mic": shown when the check found one, ticked by default
        ProgressBar bar;
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        readonly Stopwatch sw = new Stopwatch();
        string phase = "idle";                 // idle | starting | quiet | read | analysing | result
        string desc = "";
        Dictionary<string, object> result;
        string taste = "natural";
        string levelMic = ""; int levelNext = -1;   // the mic level the last check asked for, used by the next reading
        System.Media.SoundPlayer player;
        readonly Dictionary<string, Button> tasteBtns = new Dictionary<string, Button>();

        public SoundCheckWindow(string appDir, string py, Recorder rec, string currentMic, Action<string> saved)
        {
            this.appDir = appDir; this.py = py; this.rec = rec; this.saved = saved; this.currentMic = currentMic ?? "";
            workDir = System.IO.Path.Combine(VoiceProfile.Dir(appDir), "_check");
            Title = "Sound check"; Width = 1040; Height = 760; Background = Back; Topmost = true;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            var root = new DockPanel { Margin = new Thickness(22) };
            head = new TextBlock { Foreground = Ink, FontSize = 22, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            DockPanel.SetDock(head, Dock.Top); root.Children.Add(head);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            goBtn = Btn("Start sound check", Coral, Brushes.Black); goBtn.Click += (s, e) => Go();
            useBtn = Btn("Use these settings", Coral, Brushes.Black); useBtn.Click += (s, e) => Use(); useBtn.Visibility = Visibility.Collapsed;
            lastBtn = Btn("Open my last sound check", Panel, Ink);
            lastBtn.Click += (s, e) => { try { ShowResult(File.ReadAllText(System.IO.Path.Combine(workDir, "result.json")), ""); } catch (Exception ex) { body.Text = ex.Message; } };
            buttons.Children.Add(useBtn); buttons.Children.Add(goBtn); buttons.Children.Add(lastBtn);
            DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);

            playRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
            playRow.Children.Add(new TextBlock { Text = "Listen:  ", Foreground = Dim, FontSize = 15, VerticalAlignment = VerticalAlignment.Center });
            var before = Btn("▶ Before", Panel, Ink); before.Click += (s, e) => Play("before"); playRow.Children.Add(before);
            foreach (string t in Styles)
            {
                string tt = t.Split('|')[0];
                var b = Btn("▶ " + char.ToUpper(tt[0]) + tt.Substring(1), Panel, Ink);
                b.ToolTip = t.Split('|')[1];
                b.Click += (s, e) => { taste = tt; MarkTaste(); Play(StyleFile(tt)); };
                tasteBtns[tt] = b; playRow.Children.Add(b);
            }
            var stop = Btn("■", Panel, Ink); stop.Click += (s, e) => StopPlay(); playRow.Children.Add(stop);
            DockPanel.SetDock(playRow, Dock.Bottom); root.Children.Add(playRow);

            blendBox = new CheckBox { Foreground = Ink, FontSize = 15, Margin = new Thickness(0, 12, 0, 0), IsChecked = true, Visibility = Visibility.Collapsed };
            blendBox.Click += (s, e) => { if (player != null) Play(StyleFile(taste)); };     // switch what is playing, to compare
            DockPanel.SetDock(blendBox, Dock.Bottom); root.Children.Add(blendBox);

            bar = new ProgressBar { Height = 8, Margin = new Thickness(0, 10, 0, 0), Minimum = 0, Maximum = 1, Foreground = Coral, Background = Panel, BorderThickness = new Thickness(0), Visibility = Visibility.Hidden };
            DockPanel.SetDock(bar, Dock.Bottom); root.Children.Add(bar);

            var inner = new StackPanel();
            big = new TextBlock { Foreground = Ink, FontSize = 30, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, LineHeight = 44, Margin = new Thickness(0, 6, 0, 10), Visibility = Visibility.Collapsed };
            body = new TextBlock { Foreground = Ink, FontSize = 15, TextWrapping = TextWrapping.Wrap, LineHeight = 23 };
            micBox = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            inner.Children.Add(big); inner.Children.Add(body); inner.Children.Add(micBox);
            root.Children.Add(new ScrollViewer { Content = inner, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Content = root;

            timer.Tick += (s, e) => Tick();
            Closed += (s, e) => { timer.Stop(); StopPlay(); if (phase == "quiet" || phase == "read" || phase == "starting") rec.Send("chkstop", null); };
            ShowIdle();
        }

        static Button Btn(string text, Brush back, Brush fore)
        {
            return new Button { Content = text, Background = back, Foreground = fore, FontSize = 15, FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(13, 8, 13, 8), Margin = new Thickness(0, 0, 8, 0), BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand };
        }

        void ShowIdle()
        {
            phase = "idle";
            head.Text = "Sound check";
            big.Visibility = Visibility.Collapsed; playRow.Visibility = Visibility.Collapsed; useBtn.Visibility = Visibility.Collapsed; bar.Visibility = Visibility.Hidden;
            blendBox.Visibility = Visibility.Collapsed;
            body.Text = "Sit where you will record, at the distance you will keep. Press Start, stay quiet for 3 seconds (that measures the room), " +
                "then read the text that appears in your podcast voice.\n\n" +
                "Every ticked microphone records the same reading at once, with and without Windows' own voice processing. " +
                "Then I pick the best one, set its level, choose the voice settings, and you listen to before and after.\n\nMicrophones to test:";
            goBtn.Content = "Start sound check"; goBtn.IsEnabled = true; goBtn.Visibility = Visibility.Visible;
            lastBtn.Visibility = File.Exists(System.IO.Path.Combine(workDir, "result.json")) ? Visibility.Visible : Visibility.Collapsed;
            micBox.Visibility = Visibility.Visible;
            micBox.Children.Clear();
            micBox.Children.Add(new TextBlock { Text = "(looking...)", Foreground = Dim, FontSize = 15 });
            rec.Send("mics", reply =>
            {
                micBox.Children.Clear();
                if (!reply.StartsWith("mics ")) { micBox.Children.Add(new TextBlock { Text = "No microphone found: " + reply, Foreground = Coral, FontSize = 15 }); return; }
                foreach (string name in reply.Substring(5).Split('|').Where(x => x.Length > 0))
                {
                    bool headset = Regex.IsMatch(name, @"^(Headset|Hands-Free)|AirPods");
                    micBox.Children.Add(new CheckBox { Content = name + (headset ? "   (a headset mic: testing it switches the headset to call mode for a moment)" : ""),
                        Tag = name, IsChecked = !headset, Foreground = Ink, FontSize = 15, Margin = new Thickness(0, 4, 0, 4) });
                }
            });
        }

        void Go()
        {
            if (phase == "read") { if (sw.Elapsed.TotalSeconds >= QuietSeconds + MinRead) Finish(); return; }
            if (phase != "idle" && phase != "result") return;
            StopPlay();
            var mics = micBox.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
            if (mics.Count == 0) { body.Text = "Tick at least one microphone."; return; }
            try
            {
                Directory.CreateDirectory(workDir);
                foreach (string f in Directory.GetFiles(workDir)) File.Delete(f);   // only this window's own scratch recordings
            }
            catch { }
            phase = "starting"; lastBtn.Visibility = Visibility.Collapsed;
            head.Text = "Opening the microphones..."; body.Text = ""; micBox.Visibility = Visibility.Collapsed;
            playRow.Visibility = Visibility.Collapsed; useBtn.Visibility = Visibility.Collapsed; goBtn.IsEnabled = false; blendBox.Visibility = Visibility.Collapsed;
            rec.InitCamera = null;   // the recorder lets go of the camera for this
            string lev = levelNext >= 0 && levelMic.Length > 0 ? levelMic + "=" + levelNext : "";
            rec.Send("chkstart " + workDir + "|" + string.Join(";", mics) + "|" + lev, reply =>
            {
                if (!reply.StartsWith("ok chkstart ")) { phase = "idle"; head.Text = "Sound check"; body.Text = "Could not record: " + reply; goBtn.IsEnabled = true; micBox.Visibility = Visibility.Visible; return; }
                desc = reply.Substring(12);
                phase = "quiet"; sw.Restart(); timer.Start();
                head.Text = "Stay quiet: measuring the room";
                big.Text = "..."; big.Foreground = Dim; big.Visibility = Visibility.Visible;
                bar.Visibility = Visibility.Visible; bar.Value = 0;
                goBtn.Content = "Done reading"; goBtn.Visibility = Visibility.Collapsed;
            });
        }

        void Tick()
        {
            double t = sw.Elapsed.TotalSeconds;
            if (phase == "quiet")
            {
                bar.Value = t / QuietSeconds;
                if (t >= QuietSeconds)
                {
                    phase = "read";
                    head.Text = "Now read this out loud, in your podcast voice";
                    big.Text = Passage; big.Foreground = Ink;
                    goBtn.Visibility = Visibility.Visible; goBtn.IsEnabled = false;
                }
            }
            else if (phase == "read")
            {
                bar.Value = (t - QuietSeconds) / MaxRead;
                goBtn.IsEnabled = t >= QuietSeconds + MinRead;
                if (t >= QuietSeconds + MaxRead) Finish();
            }
        }

        void Finish()
        {
            if (phase != "read") return;
            phase = "analysing"; timer.Stop();
            head.Text = "Listening back..."; big.Visibility = Visibility.Collapsed; bar.Visibility = Visibility.Hidden; goBtn.Visibility = Visibility.Collapsed;
            body.Text = "Comparing the microphones and choosing the settings (a few seconds).";
            rec.Send("chkstop", reply =>
            {
                string d = desc;
                var th = new Thread(() =>
                {
                    string outText = "", err = "";
                    try
                    {
                        var psi = new ProcessStartInfo(py, "\"" + System.IO.Path.Combine(EditorHome.Dir(appDir), "sound_check.py") + "\" --dir \"" + workDir + "\" --desc \"" + d.Replace("\"", "'") + "\" --room 3");
                        psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                        psi.StandardOutputEncoding = Encoding.UTF8;
                        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                        using (var p = Process.Start(psi))
                        {
                            var errTask = p.StandardError.ReadToEndAsync();
                            outText = p.StandardOutput.ReadToEnd(); p.WaitForExit(); err = errTask.Result;
                        }
                    }
                    catch (Exception ex) { err = ex.Message; }
                    Dispatcher.BeginInvoke(new Action(() => ShowResult(outText, err)));
                }) { IsBackground = true };
                th.Start();
            });
        }

        static IEnumerable<object> List(object o) { var e = o as IEnumerable; return e == null || o is string ? new object[0] : e.Cast<object>(); }
        static double Num(object o, double def) { try { return o == null ? def : Convert.ToDouble(o, CultureInfo.InvariantCulture); } catch { return def; } }

        void ShowResult(string json, string err)
        {
            result = null;
            try
            {
                string line = json.Split('\n').Select(x => x.Trim()).LastOrDefault(x => x.StartsWith("{"));
                if (line != null) result = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(line);
            }
            catch (Exception ex) { err = ex.Message + "\n" + err; }
            goBtn.Visibility = Visibility.Visible; goBtn.IsEnabled = true; goBtn.Content = "Read again"; micBox.Visibility = Visibility.Visible;
            phase = "result"; lastBtn.Visibility = Visibility.Collapsed;
            blendBox.Visibility = Visibility.Collapsed;
            if (result == null || result.ContainsKey("error"))
            {
                head.Text = "That did not work";
                body.Text = result != null ? Convert.ToString(result["error"]) : "The analysis failed:\n" + (err.Length > 900 ? err.Substring(err.Length - 900) : err);
                result = null; return;
            }
            string mic = VoiceProfile.Str(result, "mic", ""), mode = VoiceProfile.Str(result, "mode", "raw");
            int level = VoiceProfile.Int(result, "level", 100); bool again = result.ContainsKey("again") && Convert.ToBoolean(result["again"]);
            levelMic = mic; levelNext = level;
            var sb = new StringBuilder();
            // the short answer first, in plain words; the measurements follow for anyone who wants them
            int pickN = VoiceProfile.Int(result, "pick", -1); double pickSnr = -1;
            foreach (var co in List(result["candidates"]))
            {
                var c = co as Dictionary<string, object>;
                if (c != null && VoiceProfile.Int(c, "n", 0) == pickN) pickSnr = Num(c["snr"], -1);
            }
            var adv = List(result["advice"]).ToList();
            sb.AppendLine("IN SHORT");
            sb.AppendLine("  Best microphone here:  " + (mic.Length > 0 ? mic : "the Windows default mic") + ".");
            if (pickSnr >= 0) sb.AppendLine("  Background noise:  " + (pickSnr >= 40 ? "very low. Good." : pickSnr >= 30 ? "low. Good." : pickSnr >= 20 ? "noticeable. A quieter spot or sitting closer would help."
                : "high. Find a quieter spot or sit closer to the mic, then read again."));
            sb.AppendLine(adv.Count > 0 ? "  Worth knowing:  " + adv[0] : "  Nothing to fix at the mic or in the room.");
            sb.AppendLine("  Next:  press a style below to hear yourself, pick the one you like, then press Use these settings.");
            sb.AppendLine();
            sb.AppendLine("THE DETAILS");
            sb.AppendLine("USE:  " + mic + ",  "+ (mode == "raw" ? "Windows voice processing OFF" : "Windows voice processing on") + ",  mic level " + level);
            sb.AppendLine();
            sb.AppendLine("WHAT I HEARD");
            int pick = VoiceProfile.Int(result, "pick", -1);
            foreach (var co in List(result["candidates"]))
            {
                var c = co as Dictionary<string, object>; if (c == null) continue;
                double echo = Num(c.ContainsKey("echo") ? c["echo"] : null, -1); int clipped = VoiceProfile.Int(c, "clipped", 0);
                sb.AppendLine((VoiceProfile.Int(c, "n", 0) == pick ? "  ✔  " : "       ") + VoiceProfile.Str(c, "mic", "") + (VoiceProfile.Str(c, "mode", "") == "raw" ? "  (processing off)" : "  (processing on)") +
                    ":  noise " + Num(c["snr"], 0).ToString("0") + " dB under your voice,  reaches " + (Num(c["reach"], 0) / 1000).ToString("0.#") + " kHz" +
                    (echo > 0 ? ",  echo " + echo.ToString("0.00") + " s" : "") + ",  loudest " + Num(c["top"], 0).ToString("0") + " dBFS" + (clipped > 20 ? ",  CLIPPED" : ""));
            }
            sb.AppendLine();
            sb.AppendLine("AT THE MIC AND IN THE ROOM");
            foreach (var a in List(result["advice"])) sb.AppendLine("  •  " + a);
            sb.AppendLine();
            sb.AppendLine("VOICE SETTINGS (Natural; the other styles build on these. Hover a style to see what it is)");
            foreach (var a in List(result["settings"])) sb.AppendLine("  •  " + a);
            head.Text = again ? "Mic level changed: read once more to confirm" : "Listen, pick the sound you like, then Use these settings";
            body.Text = sb.ToString();
            playRow.Visibility = Visibility.Visible; useBtn.Visibility = Visibility.Visible;
            taste = VoiceProfile.Str(VoiceProfile.Load(appDir, mic), "taste", "natural");      // the style saved for this mic last time
            if (!tasteBtns.ContainsKey(taste)) taste = "natural";
            MarkTaste();
            var bl = Blend();
            if (bl != null)
            {
                var old = VoiceProfile.Load(appDir, mic);
                blendBox.Content = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 940, Text = "Blend in a second mic for the top end:  " + VoiceProfile.Str(bl, "line", VoiceProfile.Str(bl, "mic", "")) +
                    ".  Untick to hear and use " + (mic.Length > 0 ? mic : "the main mic") + " alone." };
                blendBox.IsChecked = VoiceProfile.BlendMic(old).Length == 0 || VoiceProfile.BlendOn(old);     // on unless it was turned off for this mic
                blendBox.Visibility = Visibility.Visible;
            }
        }

        Dictionary<string, object> Blend()
        {
            object v; return result != null && result.TryGetValue("blend", out v) ? v as Dictionary<string, object> : null;
        }
        // the file a style button plays: the blended version while the box is ticked
        string StyleFile(string t)
        {
            bool b = Blend() != null && blendBox.IsChecked == true && File.Exists(System.IO.Path.Combine(workDir, "blend_" + t + ".wav"));
            return (b ? "blend_" : "after_") + t;
        }

        void MarkTaste()
        {
            foreach (var kv in tasteBtns) { kv.Value.Background = kv.Key == taste ? Coral : Panel; kv.Value.Foreground = kv.Key == taste ? Brushes.Black : Ink; }
        }

        void Play(string name)
        {
            StopPlay();
            string f = System.IO.Path.Combine(workDir, name + ".wav");
            if (!File.Exists(f)) return;
            try { player = new System.Media.SoundPlayer(f); player.Play(); } catch { }
        }
        void StopPlay() { try { if (player != null) { player.Stop(); player.Dispose(); } } catch { } player = null; }

        void Use()
        {
            if (result == null) return;
            try
            {
                string mic = VoiceProfile.Str(result, "mic", "");
                var profiles = result["profiles"] as Dictionary<string, object>;
                var save = new Dictionary<string, object>();
                save["mic"] = mic; save["mode"] = VoiceProfile.Str(result, "mode", "raw"); save["level"] = VoiceProfile.Int(result, "level", 100);
                save["taste"] = taste; save["saved"] = DateTime.Now.ToString("s");
                save["profile"] = profiles[taste]; save["measured"] = result["measured"];
                save["advice"] = result["advice"];
                var bl = Blend();
                if (bl != null)
                {   // kept even when unticked, so the Sound menu can turn the blend back on without a new sound check
                    var b = new Dictionary<string, object>();
                    b["mic"] = VoiceProfile.Str(bl, "mic", ""); b["on"] = blendBox.IsChecked == true;
                    b["profile"] = ((Dictionary<string, object>)bl["profiles"])[taste]; b["line"] = VoiceProfile.Str(bl, "line", "");
                    save["blend"] = b;
                }
                Directory.CreateDirectory(VoiceProfile.Dir(appDir));
                // the app reads the profile back by the name it uses for this mic
                File.WriteAllText(VoiceProfile.PathFor(appDir, mic), new JavaScriptSerializer().Serialize(save));
                File.WriteAllText(System.IO.Path.Combine(VoiceProfile.Dir(appDir), "_active.txt"), System.IO.Path.GetFileName(VoiceProfile.PathFor(appDir, mic)));
                StopPlay();
                if (saved != null) saved(mic);
                Close();
            }
            catch (Exception ex) { head.Text = "Could not save: " + ex.Message; }
        }
    }
}
