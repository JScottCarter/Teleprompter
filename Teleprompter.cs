// Teleprompter: a strip under the webcam that follows your voice and records each take.
// Compiled at launch by Teleprompter.ps1 (Add-Type, C# 5). No installs, no network.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Prompter
{
    // The editor (make_edit.py, the looks, the voice tools) is its own program in its own folder since Dec 6, 2026.
    // Found like the tts folder: TAKE_EDITOR, or a "TakeEditor" folder beside this one. The Look, Sound check,
    // Make video and Build podcast windows run its scripts; recording and the prompter need nothing from it.
    public static class EditorHome
    {
        public static string Dir(string appDir)
        {
            var cands = new System.Collections.Generic.List<string>();
            string env = Environment.GetEnvironmentVariable("TAKE_EDITOR");
            if (!string.IsNullOrEmpty(env)) cands.Add(env);
            cands.Add(System.IO.Path.Combine(appDir, "..", "TakeEditor"));
            cands.Add(appDir);
            foreach (string c in cands)
                try { if (System.IO.File.Exists(System.IO.Path.Combine(c, "make_edit.py"))) return System.IO.Path.GetFullPath(c); } catch { }
            return System.IO.Path.GetFullPath(System.IO.Path.Combine(appDir, "..", "TakeEditor"));
        }
        public static bool Found(string appDir) { return System.IO.File.Exists(System.IO.Path.Combine(Dir(appDir), "make_edit.py")); }
    }

    // ------------------------------------------------------------------ settings
    public class Settings
    {
        public double Left = double.NaN, Top = double.NaN, Width = 760, Height = 300;
        public double FontSize = 46;
        public double BackOpacity = 1.0;
        public double ReadingLine = 1.0;      // lines from the top of the strip (closest to the lens)
        public string Mode = "voice";         // voice | speed | manual
        public int Wpm = 150;
        public int LeadIn = 3;                // seconds of countdown after recording starts
        public int Tail = 3;                  // seconds kept rolling after the last word / stop (the edit keeps 1 s of it)
        public bool Record = true;
        public bool Podcast = false;          // audio only: no camera, lossless WAV takes, no blackout or screen light (D)
        public string PodcastMusic = "", PodcastBed = "";   // the builder window's last music choices
        public int PodcastMusicAfter = 1, PodcastMusicUnder = 0;   // the piece plays after this part; it starts this many seconds early, quietly
        public bool ReviewTakes = true;       // after each take, show the review card (sound verdict, playback)
        public string Camera = "Samsung SlimFit Cam";
        public string Camera2 = "";           // a second camera recorded with every video take ("" = off)
        public double[] Strip2 = new double[0];   // where the strip sits for second-camera lines: left, top, width, height in screen pixels
        public string[] KnownMics = { };      // every mic seen so far, for the same reason as KnownCameras
        public string[] KnownCameras = { "Samsung SlimFit Cam" };   // every camera seen so far: an unplugged one is listed as "not connected"
        public string Quality = "1080";
        public string Mic = "";               // recording mic; empty = Windows default
        public string FollowMic = "";         // voice-follow mic; empty = same as the recording mic
        public bool Mirror = false;
        public bool Center = false;
        public bool Focus = true;             // one short phrase at a time under the lens: your eyes barely move
        public int FocusChars = 18;           // longest phrase in focus mode (about 2 to 3 words)
        public int TargetSeconds = 175;       // 2:55, the Shorts limit including the end card
        public string LastScript = "";
        public double LastPos = 0;
        public bool FirstRunDone = false;
        public string TtsDir = "";            // Whisper environment folder; empty = search (see FindTts)
        public bool Blackout = false;         // keep the strip's screen black all the time (L)
        public bool BlackoutTakes = true;     // black it out during takes and light checks: a bright monitor lights you from below and reflects in glass behind you
        public bool BlackoutAll = false;      // ...and every other screen too
        public bool CheckCams = true;         // before every take: one still from each camera, and the take waits if a view is bad
        public bool ScreenLight = false;      // light your face with the screen behind the strip (set by Auto light)
        public double[] PanelLevels = new double[27];
        public string PanelTint = "#FFFFFF";
        public string[] PanelColors = new string[0];   // per-area tint chosen by the lighting style
        public string LightStyle = "cinematic";
        public string KeySide = "auto";       // auto | left | right (side of the picture the key light comes from)
        public double[] MapBase = new double[0];        // Auto light measurements, kept so styles can be switched
        public double[] MapD = new double[0];
        public bool[] MapUsable = new bool[0];
        public string MapWhere = "";          // camera + screens the scan was made with; a different setup scans again
        public double[] MapGlare = new double[0];   // lens glare each strip adds at full brightness
        public double MapGlareLimit = 0;
        public string CamExposure = "auto";   // locked by Auto light so the picture does not drift during a take
        public string CamWhiteBalance = "auto";

        public static string PathFor(string dir) { return System.IO.Path.Combine(dir, "settings.json"); }
        public static Settings Load(string dir)
        {
            try
            {
                string p = PathFor(dir);
                if (File.Exists(p)) return new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(p));
            }
            catch { }
            return new Settings();
        }
        public void Save(string dir)
        {
            try { File.WriteAllText(PathFor(dir), new JavaScriptSerializer().Serialize(this)); } catch { }
        }
    }

    // ------------------------------------------------------------------ script
    public class Word
    {
        public string Text;        // as displayed (with punctuation)
        public string Norm;        // for matching
        public bool SentenceEnd, Comma, ParaEnd;
        public string Cue;         // delivery note shown before this word, e.g. "slight smile" from {slight smile}
        public bool PauseBefore;  // "//" in the script: a beat before this word
        public bool Cam2;         // read into the second camera: after {camera 2}, to the end of the line or {camera 1}
    }

    public static class ScriptParser
    {
        static readonly string[] Ones = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine",
            "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen" };
        static readonly string[] Tens = { "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety" };

        public static string Normalize(string w)
        {
            var sb = new StringBuilder();
            foreach (char c in w.ToLowerInvariant())
                if (char.IsLetterOrDigit(c)) sb.Append(c);
            string s = sb.ToString();
            int n;
            if (s.Length > 0 && s.Length <= 2 && int.TryParse(s, out n))
            {
                if (n < 20) return Ones[n];
                return Tens[n / 10] + (n % 10 == 0 ? "" : Ones[n % 10]);
            }
            return s;
        }

        public static List<Word> Parse(string text)
        {
            var words = new List<Word>();
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            text = Regex.Replace(text, @"\[[^\]\n]*\]", " ");          // ElevenLabs audio tags like [warmly]
            text = text.Replace('—', ' ').Replace(" - ", " ");      // dashes are not words
            bool wasCam2 = false;
            foreach (string rawPara in text.Split('\n'))
            {
                string para = rawPara.Trim();
                if (para.Length == 0) continue;
                Word last = null;
                string cue = null; bool pause = false, cam2 = false;
                // {delivery notes} and // pauses are shown on the strip but never read or matched
                foreach (string seg in Regex.Split(para, @"(\{[^}]*\}|//)"))
                {
                    if (seg == "//") { pause = true; continue; }
                    if (seg.StartsWith("{") && seg.EndsWith("}"))
                    {
                        string c = seg.Substring(1, seg.Length - 2).Trim();
                        var cm = Regex.Match(c, @"^cam(era)?\s*(1|2|one|two)$", RegexOptions.IgnoreCase);
                        if (cm.Success) { string v = cm.Groups[2].Value.ToLowerInvariant(); cam2 = v == "2" || v == "two"; continue; }
                        if (c.Length > 0) cue = cue == null ? c : cue + ", " + c;
                        continue;
                    }
                    foreach (string tok in Regex.Split(seg, @"\s+"))
                    {
                        if (tok.Length == 0) continue;
                        string norm = Normalize(tok);
                        if (norm.Length == 0)
                        {   // lone punctuation: glue it to the previous word
                            if (last != null) { last.Text += tok; Mark(last); }
                            continue;
                        }
                        if (cam2 != wasCam2) { string c2 = cam2 ? "camera 2" : "camera 1"; cue = cue == null ? c2 : c2 + ", " + cue; wasCam2 = cam2; }
                        var w = new Word { Text = tok, Norm = norm, Cue = cue, PauseBefore = pause, Cam2 = cam2 };
                        cue = null; pause = false;
                        Mark(w);
                        words.Add(w);
                        last = w;
                    }
                }
                if (last != null) { last.ParaEnd = true; last.SentenceEnd = true; }
            }
            return words;
        }

        static void Mark(Word w)
        {
            string t = w.Text.TrimEnd('"', '”', '’', '\'', ')');
            w.SentenceEnd = t.EndsWith(".") || t.EndsWith("?") || t.EndsWith("!") || t.EndsWith(":");
            w.Comma = t.EndsWith(",") || t.EndsWith(";") || t.EndsWith("…");
        }
    }

    // ------------------------------------------------------------------ voice alignment
    public static class Aligner
    {
        public const int Window = 30;
        const int Tail = 6;

        public static double Sim(string a, string b)
        {
            if (a == b) return 1;
            if (a.Length == 0 || b.Length == 0) return 0;
            int[] prev = new int[b.Length + 1], cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                var t = prev; prev = cur; cur = t;
            }
            return 1.0 - (double)prev[b.Length] / Math.Max(a.Length, b.Length);
        }

        static double Weight(string w) { return w.Length >= 4 ? 1.0 : 0.6; }

        // Returns the new "next word to read" index, or -1 when nothing confident was found.
        public static int Align(List<string> hyp, List<Word> words, int pos)
        {
            int n = hyp.Count, N = words.Count;
            if (n == 0 || N == 0) return -1;
            int k = Math.Min(Tail, n);
            int bestJ = -1; double best = 0;
            int lo = Math.Max(0, pos - 1), hi = Math.Min(N - 1, pos + Window);
            for (int j = lo; j <= hi; j++)
            {
                // anchor: the last (or, if the last is still a partial word, second-to-last) heard word is script word j
                double a1 = Sim(hyp[n - 1], words[j].Norm);
                double a2 = n >= 2 ? Sim(hyp[n - 2], words[j].Norm) * 0.9 : 0;
                if (Math.Max(a1, a2) < 0.7) continue;
                int hEnd = a1 >= a2 ? n - 1 : n - 2;
                double anchor = Math.Max(a1, a2) * Weight(words[j].Norm);
                // A small anchor word ("the", "a", "and") only counts when the word before it in the script was
                // heard right before it too. Otherwise a misheard phrase ("down the road" for "downstream") lets a
                // later "the" pull the highlight ahead of the speaker.
                if (words[j].Norm.Length < 4)
                {
                    bool joined = j > 0 && ((hEnd >= 1 && Sim(hyp[hEnd - 1], words[j - 1].Norm) >= 0.7) ||
                                            (hEnd >= 2 && Sim(hyp[hEnd - 2], words[j - 1].Norm) >= 0.7));
                    if (!joined) continue;
                }
                // Align the rest of the heard tail to the script before j, read backwards. Skipping a heard word is
                // free (mishearings); skipping a script word costs, because the speaker does not skip words.
                int m = Math.Min(j, k + 3);
                int kk = Math.Min(k - 1, hEnd);
                var dp = new double[kk + 1, m + 1];
                double rest = 0;
                for (int x = 0; x <= kk; x++)
                    for (int y = 0; y <= m; y++)
                    {
                        if (x == 0 && y == 0) continue;
                        double v = double.NegativeInfinity;
                        if (x > 0) v = Math.Max(v, dp[x - 1, y]);                       // skip a heard word
                        if (y > 0) v = Math.Max(v, dp[x, y - 1] - 0.35);                 // skip a script word
                        if (x > 0 && y > 0)
                        {
                            Word s = words[j - y];
                            double sim = Sim(hyp[hEnd - x], s.Norm);
                            if (sim >= 0.7) v = Math.Max(v, dp[x - 1, y - 1] + sim * Weight(s.Norm));
                        }
                        dp[x, y] = v;
                        if (v > rest) rest = v;
                    }
                double score = anchor + rest - 0.05 * Math.Max(0, j - pos - 1);
                bool ok = score >= 1.5 || (score >= 0.9 && words[j].Norm.Length >= 5 && j - pos <= 2) ||
                          (score >= 0.55 && j == pos);
                if (ok && score > best) { best = score; bestJ = j; }
            }
            if (bestJ < 0) return -1;
            return bestJ + 1;
        }

        // The recognizer listens for the script's own words (far more accurate than open dictation),
        // with low-weight dictation alongside so ad-libs land there instead of being forced onto script words.
        public static Grammar[] BuildGrammars(List<Word> words, double dictationWeight)
        {
            var list = new List<Grammar>();
            var vocab = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in words)
            {
                string t = Regex.Replace(w.Text, @"[^\w'’\-]", "").Replace('’', '\'').Trim('\'', '-');
                if (t.Length > 0) vocab.Add(t);
            }
            if (vocab.Count > 0)
            {
                var gb = new GrammarBuilder(new GrammarBuilder(new Choices(vocab.ToArray())), 1, 60);
                gb.Culture = new CultureInfo("en-US");
                var g = new Grammar(gb) { Name = "script", Weight = 1f };
                list.Add(g);
            }
            if (dictationWeight > 0)
                list.Add(new DictationGrammar { Name = "dictation", Weight = (float)dictationWeight });
            return list.ToArray();
        }

        public static List<string> Tokens(string text)
        {
            var list = new List<string>();
            foreach (string t in Regex.Split(text ?? "", @"\s+"))
            {
                string n = ScriptParser.Normalize(t);
                if (n.Length > 0) list.Add(n);
            }
            return list;
        }
    }

    // ------------------------------------------------------------------ recorder (child process)
    public class Recorder
    {
        Process proc;
        readonly Queue<Action<string>> pending = new Queue<Action<string>>();
        readonly Dispatcher ui;
        readonly string script;
        public string InitCamera;      // camera the recorder has open, null when closed
        public bool Busy { get { lock (pending) return pending.Count > 0; } }

        public Recorder(Dispatcher ui, string recorderScript) { this.ui = ui; script = recorderScript; }

        void EnsureProcess()
        {
            if (proc != null && !proc.HasExited) return;
            lock (pending) pending.Clear();
            InitCamera = null;
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -STA -ExecutionPolicy Bypass -File \"" + script + "\"");
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            proc = Process.Start(psi);
            var p = proc;
            var th = new Thread(() =>
            {
                string line;
                bool ready = false;
                try
                {
                    while ((line = p.StandardOutput.ReadLine()) != null)
                    {
                        if (!ready && line == "ready") { ready = true; continue; }
                        Action<string> cb = null;
                        lock (pending) if (pending.Count > 0) cb = pending.Dequeue();
                        if (cb != null) { string l = line; ui.BeginInvoke(new Action(() => cb(l))); }
                    }
                }
                catch { }
                // process died: fail anything still waiting
                lock (pending)
                    while (pending.Count > 0) { var cb = pending.Dequeue(); ui.BeginInvoke(new Action(() => cb("err recorder stopped"))); }
            });
            th.IsBackground = true; th.Start();
        }

        public void Send(string cmd, Action<string> cb)
        {
            try
            {
                EnsureProcess();
                lock (pending) pending.Enqueue(cb ?? (s => { }));
                proc.StandardInput.WriteLine(cmd);
                proc.StandardInput.Flush();
            }
            catch (Exception ex) { if (cb != null) cb("err " + ex.Message); }
        }

        public void Quit()
        {
            try
            {
                if (proc != null && !proc.HasExited)
                {
                    proc.StandardInput.WriteLine("quit"); proc.StandardInput.Flush();
                    if (!proc.WaitForExit(4000)) proc.Kill();
                }
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ voice look-ahead
    // Recognition confirms a word about half a second after it is spoken. While the speaker is talking, the shown
    // position runs ahead of the last confirmed word at their own measured pace, never past the end of the
    // current sentence and never more than MaxAhead words, and it stops when they stop.
    public class Predictor
    {
        public double LagComp = 0.5;   // seconds between saying a word and it being confirmed
        public double MaxAhead = 3.5;
        public int Heard;              // next word after the last confirmed one
        double heardAt, shown, rate = 2.5, talkClock, lastT = -1;
        bool talking; double talkStopAt = -1;
        readonly List<double[]> samples = new List<double[]>();   // [talkClock, Heard]
        List<Word> words;

        public void Reset(List<Word> w, int at, double t)
        {
            words = w; Heard = at; heardAt = t; shown = at; samples.Clear(); talkClock = 0; lastT = t;
            talking = false; talkStopAt = t;
        }

        public void Vad(bool on, double t)
        {
            Advance(t);
            if (talking && !on) talkStopAt = t;
            // speaking again after a pause that ended a sentence: they are on the next sentence now
            if (!talking && on && words != null)
            {
                int end = SentenceEndFrom(Heard);
                if (shown >= end && t - talkStopAt >= 0.15 && end + 1 < words.Count) { crossFrom = end + 1; resumeAt = t; }
            }
            talking = on;
        }

        int crossFrom = -1; double resumeAt;
        int SentenceEndFrom(int i)
        {
            while (i < words.Count && !words[i].SentenceEnd) i++;
            return Math.Min(i, words.Count - 1);
        }

        public void Confirm(int next, double t)
        {
            Advance(t);
            if (next <= Heard) return;
            Heard = next; heardAt = t;
            samples.Add(new[] { talkClock, (double)Heard });
            // pace over roughly the last 6 seconds of actual talking
            double[] old = null;
            foreach (var s in samples) if (talkClock - s[0] <= 6) { old = s; break; }
            if (old != null && talkClock - old[0] > 1.5)
                rate = Math.Max(1.4, Math.Min(5, (Heard - old[1]) / (talkClock - old[0])));
            while (samples.Count > 60) samples.RemoveAt(0);
        }

        void Advance(double t)
        {
            if (lastT >= 0 && talking) talkClock += t - lastT;
            lastT = t;
        }

        public double Shown(double t)
        {
            Advance(t);
            if (words == null || words.Count == 0) return Heard;
            // Finished the sentence but its last word or two were not recognised (a reading change like "them" for
            // "him"): after a short pause, count the sentence as done so the highlight moves to the next line
            // instead of waiting for a word that already went by.
            if (!talking)
            {
                int end = SentenceEndFrom(Heard);
                if (end - Heard <= 1 && shown >= end && t - talkStopAt >= 0.6 && talkStopAt > heardAt - 3 && end + 1 < words.Count)
                {
                    Heard = end + 1; heardAt = t; shown = Heard; crossFrom = -1;
                }
            }
            double since = (talking ? t : Math.Max(heardAt, talkStopAt)) - heardAt;
            double ahead = Math.Min(MaxAhead, rate * Math.Max(0, since + LagComp));
            // do not run into the next sentence before the speaker is confirmed there,
            // unless they paused at the sentence end and started speaking again
            int limit = SentenceEndFrom(Heard);
            double target = Math.Min(Heard + ahead, limit + 0.99);
            if (crossFrom > Heard && crossFrom == limit + 1)
            {
                double into = rate * Math.Max(0, (talking ? t : talkStopAt) - resumeAt + LagComp);
                target = Math.Max(target, Math.Min(crossFrom + Math.Min(MaxAhead, into), SentenceEndFrom(crossFrom) + 0.99));
            }
            else crossFrom = -1;
            if (target > shown) shown = target;
            if (shown < Heard) shown = Heard;
            return shown;
        }
    }

    // ------------------------------------------------------------------ light check
    public class LightReport
    {
        public int W, H;
        public Int32Rect Face = Int32Rect.Empty;
        public double FaceMean = -1, SideRatio = 1, BackMean, Clipped;
        public List<Int32Rect> HotSpots = new List<Int32Rect>();
        public List<string> Good = new List<string>(), Fix = new List<string>();
    }

    // ------------------------------------------------------------------ lighting styles for the screen panel
    public class LightStyle
    {
        public string Id, Name, About;
        public double KeyFill, TopBottom, FaceRoom, SkinRB;   // targets: key/fill side, top/bottom, face vs room (a minimum), skin red/blue
        public double FrontShare;                              // at least this share of the light on the face comes from the screen
        public string KeyTint, FillTint;
        public static readonly LightStyle[] All =
        {
            new LightStyle { Id = "cinematic", Name = "Cinematic", About = "warm key from one side, soft cool fill, about 2.5:1 (portrait / YouTube look)",
                KeyFill = 2.5, TopBottom = 1.2, FaceRoom = 1.9, SkinRB = 1.7, FrontShare = 0.35, KeyTint = "#FFE4C8", FillTint = "#D2E2FF" },
            new LightStyle { Id = "natural", Name = "Natural", About = "soft window-like light, 1.5:1, true colour",
                KeyFill = 1.5, TopBottom = 1.12, FaceRoom = 1.75, SkinRB = 1.55, FrontShare = 0.45, KeyTint = "#FFF1E4", FillTint = "#F2F5FF" },
            new LightStyle { Id = "dramatic", Name = "Dramatic", About = "strong side light, about 4:1, deep shadow side",
                KeyFill = 4.0, TopBottom = 1.2, FaceRoom = 1.9, SkinRB = 1.7, FrontShare = 0.25, KeyTint = "#FFDDBE", FillTint = "#C8DAFF" },
            new LightStyle { Id = "beauty", Name = "Beauty", About = "even left/right, light from above, flattering and bright",
                KeyFill = 1.0, TopBottom = 1.3, FaceRoom = 1.85, SkinRB = 1.6, FrontShare = 0.5, KeyTint = "#FFF0E2", FillTint = "#FFF0E2" },
            new LightStyle { Id = "even", Name = "Even", About = "flat front light (the first Auto light)",
                KeyFill = 1.0, TopBottom = 1.0, FaceRoom = 1.7, SkinRB = 1.55, FrontShare = 0.6, KeyTint = "#FFFFFF", FillTint = "#FFFFFF" },
        };
        public static LightStyle Get(string id) { return All.FirstOrDefault(s => s.Id == id) ?? All[0]; }
    }

    // Linear model of how each screen area lights the four face zones (image-left, image-right, top, bottom),
    // all divided by the room's brightness so the camera's auto exposure cancels out.
    public static class LightPlanner
    {
        public static double Lum(string hex)
        {
            try { var c = (Color)ColorConverter.ConvertFromString(hex); return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0; } catch { return 1; }
        }

        // keyZone: 0 = image-left side of the face is the key, 1 = image-right
        public static double[] Predict(double[] baseZ, double[] d, double[] eff)
        {
            var z = (double[])baseZ.Clone();
            for (int i = 0; i < eff.Length; i++) for (int j = 0; j < 4; j++) z[j] += eff[i] * d[i * 4 + j];
            return z;
        }

        public static double Cost(double[] z, LightStyle st, int keyZone, double[] lv, double baseFace)
        {
            double key = Math.Max(0.01, z[keyZone]), fill = Math.Max(0.01, z[1 - keyZone]);
            double fr = (z[0] + z[1]) / 2, tb = Math.Max(0.01, z[2]) / Math.Max(0.01, z[3]);
            // Priorities: 1. a face at least FaceRoom times the room. A brighter face is never a fault: in a dark room
            // a lamp already lights the face several times the room, and more front light only lets the camera's
            // automatic exposure lower its gain (cleaner picture, darker background). 2. the screen really is a front
            // light: at least FrontShare of the face's light comes from it. 3. the style's key:fill shape, never flatter
            // than about 1.15:1 for a shaped style. 4. top:bottom.
            double ex = Math.Log(Math.Max(0.01, fr) / st.FaceRoom);
            double c = ex < 0 ? 12 * Sq(ex) : 0;
            double share = (fr - baseFace) / Math.Max(0.01, fr);
            if (share < st.FrontShare) c += 10 * Sq(st.FrontShare - share);
            double r = key / fill;
            c += 2 * Sq(Math.Log(r / st.KeyFill));
            if (st.KeyFill > 1.3 && r < 1.15) c += 6 * Sq(Math.Log(r / 1.15));
            c += 1.5 * Sq(Math.Log(tb / st.TopBottom));
            foreach (var v in lv) c += 0.004 * v;          // prefer less screen light when it makes no difference
            return c;
        }
        static double Sq(double x) { return x * x; }

        public static double[] Plan(double[] baseZ, double[] d, bool[] usable, LightStyle st, int keyZone, out string[] tints)
        {
            return Plan(baseZ, d, usable, st, keyZone, out tints, null, 0);
        }

        // glare: lens glare each area adds at full brightness; the plan keeps their sum under glareBudget (glare adds up:
        // strips that are each fine alone can flare the glasses together)
        public static double[] Plan(double[] baseZ, double[] d, bool[] usable, LightStyle st, int keyZone, out string[] tints, double[] glare, double glareBudget)
        {
            int n = usable.Length;
            tints = new string[n];
            var f = new double[n];
            for (int i = 0; i < n; i++)
            {
                bool isKey = d[i * 4 + keyZone] >= d[i * 4 + 1 - keyZone];
                tints[i] = isKey ? st.KeyTint : st.FillTint;
                f[i] = Lum(tints[i]);
            }
            double[] best = null; double bestC = double.MaxValue;
            var starts = new List<double[]>();
            starts.Add(new double[n]);
            starts.Add(Enumerable.Range(0, n).Select(i => usable[i] ? 0.5 : 0).ToArray());
            starts.Add(Enumerable.Range(0, n).Select(i => usable[i] ? 1.0 : 0).ToArray());
            starts.Add(Enumerable.Range(0, n).Select(i => usable[i] && d[i * 4 + keyZone] >= d[i * 4 + 1 - keyZone] ? 1.0 : 0).ToArray());
            foreach (var s0 in starts)
            {
                var lv = (double[])s0.Clone();
                double baseFace = (baseZ[0] + baseZ[1]) / 2;
                Func<double> eval = () =>
                {
                    double cst = Cost(Predict(baseZ, d, lv.Select((v, i) => v * f[i]).ToArray()), st, keyZone, lv, baseFace);
                    if (glare != null && glare.Length == n && glareBudget > 0)
                    {
                        double g = 0; for (int i = 0; i < n; i++) g += lv[i] * glare[i];
                        if (g > glareBudget * 0.8) cst += 20 * Sq((g - glareBudget * 0.8) / glareBudget);
                    }
                    return cst;
                };
                double c = eval();
                for (int pass = 0; pass < 40; pass++)
                {
                    bool improved = false;
                    for (int i = 0; i < n; i++)
                    {
                        if (!usable[i]) { lv[i] = 0; continue; }
                        double keep = lv[i], bestV = keep, bc = c;
                        for (int k = 0; k <= 20; k++)
                        {
                            lv[i] = k / 20.0; double cc = eval();
                            if (cc < bc - 1e-9) { bc = cc; bestV = lv[i]; }
                        }
                        lv[i] = bestV;
                        if (bc < c - 1e-9) { c = bc; improved = true; }
                    }
                    if (!improved) break;
                }
                if (c < bestC) { bestC = c; best = lv; }
            }
            return best;
        }

        public static string Describe(double[] z, int keyZone)
        {
            double key = z[keyZone], fill = z[1 - keyZone];
            return string.Format("key:fill {0:0.0}:1, top:bottom {1:0.00}, face {2:0.00}x the room", key / Math.Max(0.01, fill),
                z[2] / Math.Max(0.01, z[3]), (z[0] + z[1]) / 2);
        }
    }

    public class LightMeas
    {
        public double FaceY, FaceR, FaceG, FaceB;   // skin area of the face box, 0..255
        public double[] Zone = new double[4];         // skin luminance: image-left half, image-right half, top half, bottom half
        public int Glare;                           // eye-band pixels clearly brighter than the skin (glasses reflections)
        public double[] Cells;                      // 32 x 18 luminance grid of the whole frame
        public int W, H;
    }

    public static class LightCheckAnalysis
    {
        public const int GX = 32, GY = 18;

        public static LightMeas Measure(string jpg, Int32Rect face)
        {
            var src = new BitmapImage();
            src.BeginInit(); src.CacheOption = BitmapCacheOption.OnLoad; src.StreamSource = new MemoryStream(File.ReadAllBytes(jpg)); src.EndInit();
            var bgr = new FormatConvertedBitmap(src, PixelFormats.Bgr32, null, 0);
            int W = bgr.PixelWidth, H = bgr.PixelHeight;
            var px = new byte[W * H * 4];
            bgr.CopyPixels(px, W * 4, 0);
            var m = new LightMeas { W = W, H = H, Cells = new double[GX * GY] };
            var cn = new int[GX * GY];
            int sx0 = face.X + face.Width / 5, sx1 = face.X + face.Width * 4 / 5, sy0 = face.Y + face.Height / 4, sy1 = face.Y + face.Height * 4 / 5;
            int ey0 = face.Y + face.Height / 5, ey1 = face.Y + face.Height * 3 / 5;   // eye / glasses band
            double sr = 0, sg = 0, sb = 0; long ns = 0;
            var zs = new double[4]; var zn = new int[4]; int zmx = (sx0 + sx1) / 2, zmy = (sy0 + sy1) / 2;
            var eye = new List<double>(); var cheek = new List<double>();
            int cy0 = face.Y + face.Height * 3 / 5, cy1 = face.Y + face.Height * 4 / 5;               // cheek band, under the glasses
            int lx0 = face.X + face.Width / 8, lx1 = face.X + face.Width * 7 / 8;                      // the lenses, not the ears
            for (int y = 0; y < H; y += 2)
                for (int x = 0; x < W; x += 2)
                {
                    int o = (y * W + x) * 4; double b = px[o], g = px[o + 1], r = px[o + 2];
                    double lum = 0.299 * r + 0.587 * g + 0.114 * b;
                    int c = (y * GY / H) * GX + (x * GX / W); m.Cells[c] += lum; cn[c]++;
                    if (x >= sx0 && x < sx1 && y >= sy0 && y < sy1)
                    {
                        sr += r; sg += g; sb += b; ns++;
                        int zh = x < zmx ? 0 : 1, zv = y < zmy ? 2 : 3;
                        zs[zh] += lum; zn[zh]++; zs[zv] += lum; zn[zv]++;
                    }
                    if (x >= lx0 && x < lx1 && y >= ey0 && y < ey1) eye.Add(lum);
                    if (x >= sx0 && x < sx1 && y >= cy0 && y < cy1) cheek.Add(lum);
                }
            for (int i = 0; i < m.Cells.Length; i++) m.Cells[i] /= Math.Max(1, cn[i]);
            for (int z = 0; z < 4; z++) m.Zone[z] = zs[z] / Math.Max(1, zn[z]);
            if (ns > 0) { m.FaceR = sr / ns; m.FaceG = sg / ns; m.FaceB = sb / ns; m.FaceY = 0.299 * m.FaceR + 0.587 * m.FaceG + 0.114 * m.FaceB; }
            // A lens reflection is brighter than the brightest cheek skin (the cheeks get the same light as the skin
            // around the lenses); eyes, brows and frames are darker. Pure white alone missed reflections the camera's
            // automatic exposure keeps below white, and the average skin was too low a bar on the lamp-lit side.
            double th = 250;
            if (cheek.Count > 20) { cheek.Sort(); th = Math.Min(250, cheek[(int)(cheek.Count * 0.95)] * 1.05); }
            foreach (var v in eye) if (v >= th) m.Glare++;
            return m;
        }

        static bool Background(LightMeas a, Int32Rect face, int i, int j)
        {
            int cx = (i * a.W / GX) + a.W / GX / 2, cy = (j * a.H / GY) + a.H / GY / 2;
            int ex0 = face.X - face.Width, ex1 = face.X + face.Width * 2, ey0 = face.Y - face.Height / 3;
            return !(cx >= ex0 && cx <= ex1 && cy >= ey0);      // not face or body
        }

        public static double RoomLevel(LightMeas a, Int32Rect face)
        {
            var v = new List<double>();
            for (int j = 0; j < GY; j++) for (int i = 0; i < GX; i++) if (Background(a, face, i, j)) v.Add(a.Cells[j * GX + i]);
            if (v.Count == 0) return 1;
            v.Sort(); return Math.Max(1, v[v.Count / 2]);
        }

        public static double FaceToRoom(LightMeas a, Int32Rect face) { return a.FaceY / RoomLevel(a, face); }

        // Biggest relative brightening of one background cell beyond the room's overall change (auto exposure
        // moves everything together, a reflection moves one spot): 0.35 = that spot got 35% brighter than the rest.
        public static double Reflection(LightMeas a, LightMeas b, Int32Rect face)
        {
            double ra = RoomLevel(a, face), rb = RoomLevel(b, face);
            var d = new List<double>(); double max = 0;
            for (int j = 0; j < GY; j++)
                for (int i = 0; i < GX; i++)
                {
                    if (!Background(a, face, i, j)) continue;
                    double v = b.Cells[j * GX + i] / rb - a.Cells[j * GX + i] / ra;
                    d.Add(v); if (v > max) max = v;
                }
            if (d.Count == 0) return 0;
            d.Sort();
            return max - d[d.Count / 2];
        }
        static string Where(double cx, double cy)
        {
            string v = cy < 0.33 ? "top" : cy > 0.66 ? "bottom" : "middle";
            string h = cx < 0.33 ? "left" : cx > 0.66 ? "right" : "centre";
            return v == "middle" && h == "centre" ? "centre" : v + " " + h;
        }

        // faces: "x,y,w,h;..." in image pixels (from the recorder's Windows face detector)
        public static LightReport Analyze(string jpg, string faces, double wantSide = 1.0, string styleName = null)
        {
            var r = new LightReport();
            var src = new BitmapImage();
            src.BeginInit(); src.CacheOption = BitmapCacheOption.OnLoad; src.StreamSource = new MemoryStream(File.ReadAllBytes(jpg)); src.EndInit();
            var gray = new FormatConvertedBitmap(src, PixelFormats.Gray8, null, 0);
            int W = gray.PixelWidth, H = gray.PixelHeight; r.W = W; r.H = H;
            var px = new byte[W * H];
            gray.CopyPixels(px, W, 0);

            // biggest face
            foreach (var f in (faces ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = f.Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                if (p.Length == 4 && p[2] * p[3] > r.Face.Width * r.Face.Height) r.Face = new Int32Rect(p[0], p[1], p[2], p[3]);
            }

            long clip = 0; double sumBack = 0; long nBack = 0;
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    byte v = px[y * W + x];
                    if (v >= 250) clip++;
                    bool inFace = !r.Face.IsEmpty && x >= r.Face.X && x < r.Face.X + r.Face.Width && y >= r.Face.Y && y < r.Face.Y + r.Face.Height;
                    if (!inFace) { sumBack += v; nBack++; }
                }
            r.Clipped = 100.0 * clip / (W * H);
            r.BackMean = nBack > 0 ? sumBack / nBack : 0;

            if (!r.Face.IsEmpty)
            {
                // skin only: the middle of the face box (skips hair, glasses frames are thin)
                int fx0 = r.Face.X + r.Face.Width / 5, fx1 = r.Face.X + r.Face.Width * 4 / 5;
                int fy0 = r.Face.Y + r.Face.Height / 4, fy1 = r.Face.Y + r.Face.Height * 4 / 5;
                double sl = 0, sr = 0; long nl = 0, nr = 0; int mid = (fx0 + fx1) / 2;
                for (int y = Math.Max(0, fy0); y < Math.Min(H, fy1); y++)
                    for (int x = Math.Max(0, fx0); x < Math.Min(W, fx1); x++)
                    {
                        byte v = px[y * W + x];
                        if (x < mid) { sl += v; nl++; } else { sr += v; nr++; }
                    }
                double ml = nl > 0 ? sl / nl : 0, mr = nr > 0 ? sr / nr : 0;
                r.FaceMean = (sl + sr) / Math.Max(1, nl + nr);
                r.SideRatio = Math.Max(ml, mr) / Math.Max(1, Math.Min(ml, mr));

                if (r.FaceMean < 85) r.Fix.Add(string.Format("Your face is dark ({0:0}/255; aim for 110 to 170). Add soft light from the front: a lamp behind or beside the monitor, or bounced off the wall behind it.", r.FaceMean));
                else if (r.FaceMean < 105) r.Fix.Add(string.Format("Your face is a little dark ({0:0}/255; aim for 110 to 170). A bit more light from the front would help.", r.FaceMean));
                else if (r.FaceMean > 185) r.Fix.Add(string.Format("Your face is very bright ({0:0}/255). Dim or diffuse the light in front of you.", r.FaceMean));
                else r.Good.Add(string.Format("Face brightness {0:0}/255: good.", r.FaceMean));

                string fromSide = (sl / Math.Max(1, nl)) > (sr / Math.Max(1, nr)) ? "picture-left (your right)" : "picture-right (your left)";
                if (wantSide > 1.3)
                {   // a shaped style wants one side brighter: judge against the style, not against flat light
                    if (r.SideRatio < wantSide * 0.6) r.Fix.Add(string.Format("Side light is {0:0.0}:1, flatter than the {1} style's {2:0.0}:1. A stronger key lamp on one side adds shape.", r.SideRatio, styleName, wantSide));
                    else if (r.SideRatio > wantSide * 1.6) r.Fix.Add(string.Format("Side light is {0:0.0}:1, harsher than the {1} style's {2:0.0}:1. Soften or move the key lamp more in front.", r.SideRatio, styleName, wantSide));
                    else r.Good.Add(string.Format("Side light {0:0.0}:1 from the {1}: fits the {2} style.", r.SideRatio, fromSide, styleName));
                }
                else if (r.SideRatio > 1.6) r.Fix.Add(string.Format("One side of your face is {0:0.0}x brighter than the other: the light comes from the {1}. Move it more in front of you.", r.SideRatio, fromSide));
                else r.Good.Add("Even light across your face.");

                if (r.BackMean > r.FaceMean * 1.25) r.Fix.Add(string.Format("The background ({0:0}) is brighter than your face ({1:0}). The camera exposes for the room and leaves you dark.", r.BackMean, r.FaceMean));

                double cx = (r.Face.X + r.Face.Width / 2.0) / W, faceH = (double)r.Face.Height / H, top = (double)r.Face.Y / H;
                if (cx < 0.38 || cx > 0.62) r.Fix.Add(string.Format("You sit {0:0}% across the frame. Centre yourself, or turn the camera toward you.", cx * 100));
                else r.Good.Add("You are centred.");
                if (faceH < 0.17) r.Fix.Add(string.Format("Your face is only {0:0}% of the frame height. Sit closer to the camera (about 20 to 30% looks like a conversation).", faceH * 100));
                if (top < 0.06) r.Fix.Add("Your head is near the top edge. Tilt the camera up slightly.");
            }
            else r.Fix.Add("No face found. Check that you are in the shot and facing the camera.");

            // hot spots: 32 x 18 grid, cells mostly at or near white, merged into blobs
            int gx = 32, gy = 18; var hot = new bool[gx, gy];
            for (int j = 0; j < gy; j++)
                for (int i = 0; i < gx; i++)
                {
                    int x0 = i * W / gx, x1 = (i + 1) * W / gx, y0 = j * H / gy, y1 = (j + 1) * H / gy; long n = 0, b = 0;
                    for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) { n++; if (px[y * W + x] >= 235) b++; }
                    hot[i, j] = b > n * 0.25;
                }
            var seen = new bool[gx, gy];
            var spots = new List<string>();
            for (int j = 0; j < gy; j++)
                for (int i = 0; i < gx; i++)
                {
                    if (!hot[i, j] || seen[i, j]) continue;
                    int minx = i, maxx = i, miny = j, maxy = j, cells = 0;
                    var stack = new Stack<int[]>(); stack.Push(new[] { i, j }); seen[i, j] = true;
                    while (stack.Count > 0)
                    {
                        var c = stack.Pop(); cells++;
                        minx = Math.Min(minx, c[0]); maxx = Math.Max(maxx, c[0]); miny = Math.Min(miny, c[1]); maxy = Math.Max(maxy, c[1]);
                        foreach (var d in new[] { new[] { 1, 0 }, new[] { -1, 0 }, new[] { 0, 1 }, new[] { 0, -1 } })
                        {
                            int a = c[0] + d[0], b2 = c[1] + d[1];
                            if (a >= 0 && a < gx && b2 >= 0 && b2 < gy && hot[a, b2] && !seen[a, b2]) { seen[a, b2] = true; stack.Push(new[] { a, b2 }); }
                        }
                    }
                    var rect = new Int32Rect(minx * W / gx, miny * H / gy, (maxx - minx + 1) * W / gx, (maxy - miny + 1) * H / gy);
                    if (!r.Face.IsEmpty && rect.X < r.Face.X + r.Face.Width && rect.X + rect.Width > r.Face.X &&
                        rect.Y < r.Face.Y + r.Face.Height && rect.Y + rect.Height > r.Face.Y) continue;   // shine on the face is handled above
                    r.HotSpots.Add(rect);
                    string wh = Where((rect.X + rect.Width / 2.0) / W, (rect.Y + rect.Height / 2.0) / H);
                    if (!spots.Contains(wh)) spots.Add(wh);
                }
            if (spots.Count > 0)
                r.Fix.Add(string.Format("Bright spot{0} at the {1}. If it is the monitor or a lamp reflecting in glass, black out the screen (L), tilt or cover the glass, or move the lamp out of the shot.",
                    r.HotSpots.Count > 1 ? "s" : "", string.Join(" and the ", spots)));
            if (r.HotSpots.Count == 0) r.Good.Add("No hot spots or reflections in the background.");
            if (r.Clipped > 2) r.Fix.Add(string.Format("{0:0.0}% of the picture is pure white.", r.Clipped));
            return r;
        }
    }

    // ------------------------------------------------------------------ microphone (Windows waveIn, no installs)
    public class MicCapture
    {
        [StructLayout(LayoutKind.Sequential)]
        struct WAVEFORMATEX { public ushort wFormatTag, nChannels; public uint nSamplesPerSec, nAvgBytesPerSec; public ushort nBlockAlign, wBitsPerSample, cbSize; }
        [StructLayout(LayoutKind.Sequential)]
        struct WAVEHDR { public IntPtr lpData; public uint dwBufferLength, dwBytesRecorded; public IntPtr dwUser; public uint dwFlags, dwLoops; public IntPtr lpNext, reserved; }
        [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr h, int dev, ref WAVEFORMATEX f, IntPtr cb, IntPtr inst, int flags);
        [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInStart(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInReset(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInClose(IntPtr h);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WAVEINCAPS { public ushort wMid, wPid; public uint vDriverVersion; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname; public uint dwFormats; public ushort wChannels, wReserved1; }
        [DllImport("winmm.dll")] static extern int waveInGetNumDevs();
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern int waveInGetDevCapsW(IntPtr id, ref WAVEINCAPS caps, int size);

        public static List<string> DeviceNames()
        {
            var list = new List<string>();
            int n = waveInGetNumDevs();
            for (int i = 0; i < n; i++)
            {
                var c = new WAVEINCAPS();
                list.Add(waveInGetDevCapsW(new IntPtr(i), ref c, Marshal.SizeOf(typeof(WAVEINCAPS))) == 0 ? c.szPname : "?");
            }
            return list;
        }

        // waveIn names are cut to 31 characters, so match by prefix either way. -1 = Windows default.
        public static int Find(string name)
        {
            if (string.IsNullOrEmpty(name)) return -1;
            var names = DeviceNames();
            for (int i = 0; i < names.Count; i++)
                if (name.StartsWith(names[i], StringComparison.OrdinalIgnoreCase) || names[i].StartsWith(name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        public int Device = -1;
        public event Action<byte[]> Data;
        public long Bytes;          // total captured, for diagnostics
        public string Error;
        volatile bool running;
        Thread thread;

        public void Start()
        {
            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "mic" };
            thread.Start();
        }
        public void Stop() { running = false; }

        void Loop()
        {
            var fmt = new WAVEFORMATEX { wFormatTag = 1, nChannels = 1, nSamplesPerSec = 16000, nAvgBytesPerSec = 32000, nBlockAlign = 2, wBitsPerSample = 16 };
            IntPtr h;
            int err = waveInOpen(out h, Device, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);   // -1 = Windows default mic
            if (err != 0) { Error = "waveInOpen failed (" + err + ")"; return; }
            const int N = 6, BYTES = 3200;   // 100 ms buffers
            int hsz = Marshal.SizeOf(typeof(WAVEHDR));
            var hdrs = new IntPtr[N];
            for (int i = 0; i < N; i++)
            {
                hdrs[i] = Marshal.AllocHGlobal(hsz);
                var w = new WAVEHDR { lpData = Marshal.AllocHGlobal(BYTES), dwBufferLength = BYTES };
                Marshal.StructureToPtr(w, hdrs[i], false);
                waveInPrepareHeader(h, hdrs[i], hsz);
                waveInAddBuffer(h, hdrs[i], hsz);
            }
            waveInStart(h);
            try
            {
                while (running)
                {
                    bool any = false;
                    for (int i = 0; i < N; i++)
                    {
                        var w = (WAVEHDR)Marshal.PtrToStructure(hdrs[i], typeof(WAVEHDR));
                        if ((w.dwFlags & 1) == 0) continue;   // WHDR_DONE
                        any = true;
                        var bytes = new byte[w.dwBytesRecorded];
                        Marshal.Copy(w.lpData, bytes, 0, bytes.Length);
                        waveInUnprepareHeader(h, hdrs[i], hsz);
                        w.dwFlags = 0; w.dwBytesRecorded = 0;
                        Marshal.StructureToPtr(w, hdrs[i], false);
                        waveInPrepareHeader(h, hdrs[i], hsz);
                        waveInAddBuffer(h, hdrs[i], hsz);
                        Bytes += bytes.Length;
                        var d = Data; if (d != null && bytes.Length > 0) d(bytes);
                    }
                    if (!any) Thread.Sleep(15);
                }
            }
            finally
            {
                waveInReset(h);
                for (int i = 0; i < N; i++)
                {
                    waveInUnprepareHeader(h, hdrs[i], hsz);
                    var w = (WAVEHDR)Marshal.PtrToStructure(hdrs[i], typeof(WAVEHDR));
                    Marshal.FreeHGlobal(w.lpData); Marshal.FreeHGlobal(hdrs[i]);
                }
                waveInClose(h);
            }
        }
    }

    // ------------------------------------------------------------------ Whisper helper process (tts venv, GPU)
    public class WhisperFollower
    {
        Process proc; MicCapture mic; Stream input;
        readonly string py, script, hfHome;
        public event Action<string> Line;
        public int Device = -1;
        public WhisperFollower(string py, string script, string hfHome) { this.py = py; this.script = script; this.hfHome = hfHome; }

        public void Start()
        {
            var psi = new ProcessStartInfo(py, "-u \"" + script + "\"");
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            psi.EnvironmentVariables["HF_HOME"] = hfHome;
            psi.EnvironmentVariables["HF_HUB_OFFLINE"] = "1";
            psi.EnvironmentVariables["TRANSFORMERS_OFFLINE"] = "1";
            proc = Process.Start(psi);
            input = proc.StandardInput.BaseStream;
            var p = proc;
            new Thread(() =>
            {
                string l;
                try { while ((l = p.StandardOutput.ReadLine()) != null) { var h = Line; if (h != null) h(l); } } catch { }
                var h2 = Line; if (h2 != null && proc == p) h2("exited");
            }) { IsBackground = true }.Start();
            new Thread(() => { try { while (p.StandardError.ReadLine() != null) { } } catch { } }) { IsBackground = true }.Start();
            // the mic is opened only for takes (Listen): an open AirPods mic puts them in call mode, which
            // silences other audio on the AirPods (a video played between takes would have no sound)
        }

        public bool Listening { get { return mic != null; } }

        static void MicLog(string s)
        {
            try { File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_mic.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + Environment.NewLine); } catch { }
        }

        public void Listen(bool on)
        {
            if (on && mic == null)
            {
                mic = new MicCapture { Device = Device };
                mic.Data += bytes => { try { input.Write(bytes, 0, bytes.Length); input.Flush(); } catch { } };
                mic.Start();
                MicLog("mic open (device " + Device + ")");
            }
            else if (!on && mic != null) { MicLog("mic closed after " + mic.Bytes / 32000.0 + " s of audio"); mic.Stop(); mic = null; }
        }

        public void Stop()
        {
            var p = proc; proc = null;
            if (mic != null) { mic.Stop(); mic = null; }
            try { if (input != null) input.Close(); } catch { }
            try { if (p != null && !p.WaitForExit(2000)) p.Kill(); } catch { }
        }
    }

    // ------------------------------------------------------------------ take bookkeeping
    public class Take
    {
        public int Number;
        public string File;
        public DateTime RecStart;          // when recording actually began
        public double TextStartsAt = -1;   // seconds into the video when the text started
        public List<double> Marks = new List<double>();
        public List<double[]> Cam2Spans = new List<double[]>();   // take seconds read into the second camera
        public string Cam2;                // the second camera recorded with this take, null for none
        public bool Bad;
        public bool Recording;
    }

    enum State { Idle, Arming, Countdown, Running, Paused, Ending }

    // ------------------------------------------------------------------ the strip
    public class PrompterWindow : Window
    {
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int idx);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int idx, int val);
        const uint MOD_ALT = 1, MOD_CTRL = 2, MOD_NOREPEAT = 0x4000;
        const int HK_START = 1, HK_RESTART = 2, HK_STOP = 3, HK_FASTER = 4, HK_SLOWER = 5, HK_MARK = 6, HK_CLICK = 7, HK_CA_REC = 8, HK_CA_STOP = 9, HK_CA_NEW = 10, HK_CA_MARK = 11;

        readonly string appDir;
        readonly Settings cfg;
        readonly Recorder rec;

        // script
        List<Word> words = new List<Word>();
        List<Run> runs = new List<Run>();
        string scriptPath = "";
        double[] top; int[] lineFirst, lineNext; double lineH = 50;
        bool layoutDirty = true;

        // reading state
        double pos;                 // word position; voice/manual: integer = next word to read
        double shownY = double.NaN; // smoothed scroll
        int shownCur = -2;
        State state = State.Idle;
        Take take;
        Stopwatch clock = Stopwatch.StartNew();
        double countdownEnd, textStart, pausedAt, pausedTotal, endingUntil, lastTick, lastStatus;
        int takeCount;

        // voice
        SpeechRecognitionEngine sr;
        double micLevel;

        // ui
        Border root; Canvas textCanvas; TextBlock text; Grid textArea;
        TextBlock countdown, help, toast, statusLeft, statusMid, statusMode;
        Ellipse recDot, micDot; Polygon markL, markR, calibArrow;
        Border calibBox; TextBlock calibText;
        ScaleTransform mirror = new ScaleTransform(1, 1);
        double toastUntil;
        bool clickThrough;
        Window preview; Image previewImg; DispatcherTimer previewTimer, camListTimer; TextBlock previewLabel, welcomeCam;
        Window micWin; MicCapture micMeter; volatile float micPeak; TextBlock welcomeMic; string micWarned;
        string usedCamera;             // the camera the recorder really opened (another one when the chosen one is unplugged)
        string usedCamera2, cam2Warned; // the second camera the recorder opened, null for none
        Image previewImg2;
        FontFamily font;

        static readonly SolidColorBrush Future = Freeze(Color.FromRgb(0xF4, 0xF2, 0xE9));
        static readonly SolidColorBrush Spoken = Freeze(Color.FromArgb(0x70, 0xB8, 0xBC, 0xBA));
        static readonly SolidColorBrush Current = Freeze(Color.FromRgb(0xF4, 0xD6, 0x6F));
        static readonly SolidColorBrush Coral = Freeze(Color.FromRgb(0xFC, 0x7B, 0x48));
        static readonly SolidColorBrush Dim = Freeze(Color.FromRgb(0x9A, 0xA4, 0xA2));
        static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        public PrompterWindow(string appDir, string scriptArg)
        {
            this.appDir = appDir;
            cfg = Settings.Load(appDir);
            TakeReview.AudioTool = System.IO.Path.Combine(appDir, "take_audio.ps1");
            if (cfg.Tail < 3) cfg.Tail = 3;
            rec = new Recorder(Dispatcher, System.IO.Path.Combine(appDir, "recorder.ps1"));

            Title = "Teleprompter";
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            Topmost = true; ShowInTaskbar = true; ResizeMode = ResizeMode.NoResize;
            AllowDrop = true; Focusable = true;
            MinWidth = 300; MinHeight = 140;

            string fontDir = System.IO.Path.Combine(appDir, "fonts");
            if (!File.Exists(System.IO.Path.Combine(fontDir, "Geist-Bold.ttf"))) fontDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(appDir, "..", "fonts"));
            font = File.Exists(System.IO.Path.Combine(fontDir, "Geist-Bold.ttf"))
                ? new FontFamily(new Uri(fontDir.Replace('\\', '/') + "/"), "./#Geist, Segoe UI")
                : new FontFamily("Segoe UI");

            BuildUi();
            PlaceWindow();

            Loaded += (s, e) =>
            {
                string start = !string.IsNullOrEmpty(scriptArg) ? scriptArg : cfg.LastScript;
                if (!string.IsNullOrEmpty(start) && File.Exists(start)) LoadScriptFile(start, start == cfg.LastScript ? cfg.LastPos : 0);
                // no script yet: the welcome screen (BuildWelcome) shows instead of sample text
                if (!cfg.FirstRunDone) { ToggleCalibrate(); cfg.FirstRunDone = true; }
                ApplyBlackout();
                if (cfg.Mode == "voice") StartVoice();
                Activate();
            };
            SourceInitialized += (s, e) => HookWindow();
            SizeChanged += (s, e) => { layoutDirty = true; };
            Closing += (s, e) => Shutdown();
            PreviewKeyDown += OnKey;
            MouseWheel += (s, e) => { StepLines(e.Delta > 0 ? -1 : 1); e.Handled = true; };
            Drop += (s, e) =>
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0) LoadScriptFile(files[0], 0);
            };
            CompositionTarget.Rendering += Tick;
        }

        const string WelcomeText =
            "Welcome. Drop a script .txt on this strip, press O to open one, or Ctrl+V to paste.\n" +
            "Press Space to record a take: the camera starts, a countdown runs, then the words follow your voice.\n" +
            "Home starts over from the top as a new take. Esc stops. F1 shows every key.";

        // ---------------------------------------------------------- ui
        void BuildUi()
        {
            root = new Border { CornerRadius = new CornerRadius(0, 0, 16, 16), BorderThickness = new Thickness(1, 0, 1, 1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFC, 0x7B, 0x48)) };
            ApplyBackground();
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
            root.Child = grid;

            textArea = new Grid { ClipToBounds = true };
            textCanvas = new Canvas { RenderTransform = mirror, RenderTransformOrigin = new Point(0.5, 0.5) };
            text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontFamily = font, FontWeight = FontWeights.Bold,
                Foreground = Future, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
            TextOptions.SetTextFormattingMode(text, TextFormattingMode.Ideal);
            textCanvas.Children.Add(text);
            textArea.Children.Add(textCanvas);
            // fade the lines already read (above the reading line) and the far bottom
            textArea.OpacityMask = null;

            markL = new Polygon { Fill = Coral, Points = new PointCollection { new Point(0, 0), new Point(10, 7), new Point(0, 14) },
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(4, 0, 0, 0) };
            markR = new Polygon { Fill = Coral, Points = new PointCollection { new Point(10, 0), new Point(0, 7), new Point(10, 14) },
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 4, 0) };
            textArea.Children.Add(markL); textArea.Children.Add(markR);

            // focus mode: the current phrase, big and centred right under the lens, the next one dim below it
            focusCur = new TextBlock { FontFamily = font, FontWeight = FontWeights.Bold, Foreground = Future, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.NoWrap, HorizontalAlignment = HorizontalAlignment.Center };
            focusNext = new TextBlock { FontFamily = font, FontWeight = FontWeights.Bold, Foreground = Spoken, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.NoWrap, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
            focusBox = new StackPanel { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(10, 6, 10, 0) };
            focusBox.Children.Add(focusCur); focusBox.Children.Add(focusNext);
            textArea.Children.Add(focusBox);

            countdown = new TextBlock { FontFamily = font, FontWeight = FontWeights.Bold, FontSize = 120, Foreground = Coral,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
            var cdBack = new Border { Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x10, 0x14, 0x16)), Child = countdown,
                Visibility = Visibility.Collapsed, Tag = "cd" };
            countdown.Tag = cdBack;
            textArea.Children.Add(cdBack);

            help = new TextBlock { FontFamily = new FontFamily("Segoe UI"), FontSize = 14, Foreground = Future, Margin = new Thickness(18, 10, 18, 6),
                TextWrapping = TextWrapping.Wrap, Text = HelpText };
            var helpBack = new Border { Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x10, 0x14, 0x16)), Child = new ScrollViewer {
                Content = help, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Visibility = Visibility.Collapsed };
            help.Tag = helpBack;
            textArea.Children.Add(helpBack);

            calibArrow = new Polygon { Fill = Coral, Points = new PointCollection { new Point(0, 26), new Point(22, 0), new Point(44, 26) },
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 0, 0) };
            calibText = new TextBlock { FontFamily = new FontFamily("Segoe UI"), FontSize = 17, Foreground = Future, TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center, Margin = new Thickness(20, 40, 20, 8),
                Text = "Place the strip under your camera\n\nDrag the strip so this arrow points straight at the lens. Drag an edge to resize; " +
                       "keep it narrow (5 to 7 words a line) so your eyes do not travel. Mouse wheel: bigger/smaller text with Ctrl.\n\nPress Enter or C when done." };
            var cg = new Grid(); cg.Children.Add(calibArrow); cg.Children.Add(calibText);
            calibBox = new Border { Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x07, 0x2E, 0x2D)), Child = cg, Visibility = Visibility.Collapsed };
            textArea.Children.Add(calibBox);

            // the card shown after each take: is the sound usable, and play it back (Review.cs)
            review = new TakeReview();
            review.Again += Restart;
            review.Folder += OpenTakesFolder;
            review.MakeVideo += () => MakeVideo(review.File);
            review.Bad += () =>
            {
                string f = review.File;
                if (f == null || !File.Exists(f)) return;
                if (System.IO.Path.GetFileNameWithoutExtension(f).EndsWith("_BAD")) { Toast("Already marked BAD"); return; }
                string bad = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(f), System.IO.Path.GetFileNameWithoutExtension(f) + "_BAD" + System.IO.Path.GetExtension(f));
                try
                {
                    File.Move(f, bad);
                    AppendLog(new[] { "", System.IO.Path.GetFileName(bad), DateTime.Now.ToString("s"), "", "", "", "BAD (marked after)", "" });
                    review.SetHeading(System.IO.Path.GetFileName(bad) + "  (marked BAD)", bad);
                    Toast("Marked BAD: it will be left out");
                }
                catch (Exception ex) { Toast("Could not rename: " + ex.Message); }
            };
            textArea.Children.Add(review);

            // nothing loaded yet: say what to do, with buttons
            welcome = BuildWelcome();
            textArea.Children.Add(welcome);

            // a free take (no script): the time so far, large, and what to do
            freeTime = new TextBlock { FontFamily = new FontFamily("Segoe UI Semibold"), FontSize = 44, Foreground = Future, TextAlignment = TextAlignment.Center };
            freeBox = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
            freeBox.Children.Add(freeTime);
            freeBox.Children.Add(new TextBlock { Text = "Just talk, and look at the lens above. Press Stop when you are done.", FontFamily = new FontFamily("Segoe UI"), FontSize = 15,
                Foreground = Dim, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 2, 12, 0) });
            textArea.Children.Add(freeBox);

            // messages: a banner along the bottom of the text, so a long one wraps instead of being cut off in the bar
            toastText = new TextBlock { FontFamily = new FontFamily("Segoe UI Semibold"), FontSize = 14, Foreground = Current, TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center };
            toastBox = new Border { Child = toastText, Background = new SolidColorBrush(Color.FromArgb(0xF4, 0x1C, 0x26, 0x28)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x70, 0xF4, 0xD6, 0x6F)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 6, 14, 7), Margin = new Thickness(14, 0, 14, 8), HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
            textArea.Children.Add(toastBox);

            Grid.SetRow(textArea, 0); grid.Children.Add(textArea);

            // status bar
            var bar = new DockPanel { Margin = new Thickness(12, 0, 8, 4), LastChildFill = true };
            var ui = new FontFamily("Segoe UI");
            recDot = new Ellipse { Width = 11, Height = 11, Fill = Dim, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            statusLeft = new TextBlock { FontFamily = ui, FontSize = 13, Foreground = Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            micDot = new Ellipse { Width = 9, Height = 9, Fill = Brushes.LimeGreen, Opacity = 0.2, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
            statusMode = new TextBlock { FontFamily = ui, FontSize = 13, Foreground = Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            statusMid = new TextBlock { FontFamily = ui, FontSize = 13, Foreground = Dim, VerticalAlignment = VerticalAlignment.Center };
            var menuBtn = new Button { Content = "☰", FontSize = 14, Width = 30, Background = Brushes.Transparent, Foreground = Dim,
                BorderThickness = new Thickness(0), Cursor = Cursors.Hand, ToolTip = "Menu (or right-click anywhere)", Focusable = false };
            menuBtn.Click += (s, e) => { ContextMenu.PlacementTarget = menuBtn; ContextMenu.IsOpen = true; };
            toast = new TextBlock { FontFamily = ui, FontSize = 13, Foreground = Current, VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(10, 0, 6, 0) };
            mainBtn = Pill("●  Record", Coral, () => { if (state == State.Idle) StartPause(); else StopTake(); });
            againBtn = Pill("↺  Start over", Dim, Restart);
            DockPanel.SetDock(recDot, Dock.Left); DockPanel.SetDock(statusLeft, Dock.Left); DockPanel.SetDock(micDot, Dock.Left);
            // a grip in the corner to drag the strip bigger or smaller (the hit test in WndProc makes the whole corner a resize handle)
            var grip = new System.Windows.Shapes.Path { Data = Geometry.Parse("M14,2 L2,14 M14,7 L7,14 M14,12 L12,14"), Stroke = Future, StrokeThickness = 1.6,
                Opacity = 0.75, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Bottom, ToolTip = "Drag to resize the strip" };
            DockPanel.SetDock(grip, Dock.Right); bar.Children.Add(grip);
            DockPanel.SetDock(statusMode, Dock.Left); DockPanel.SetDock(statusMid, Dock.Left); DockPanel.SetDock(menuBtn, Dock.Right);
            DockPanel.SetDock(mainBtn, Dock.Right); DockPanel.SetDock(againBtn, Dock.Right);
            bar.Children.Add(recDot); bar.Children.Add(statusLeft); bar.Children.Add(micDot); bar.Children.Add(statusMode);
            bar.Children.Add(statusMid); bar.Children.Add(menuBtn); bar.Children.Add(mainBtn); bar.Children.Add(againBtn); bar.Children.Add(toast);
            recDot.ToolTip = "Red and pulsing while a take is being recorded";
            statusLeft.ToolTip = "What is happening right now";
            micDot.ToolTip = "Lights up when the app hears your voice";
            statusMode.ToolTip = "How the words move. VOICE follows your voice, SPEED scrolls steadily, MANUAL waits for your keys or clicker. Click to change.";
            statusMode.Cursor = Cursors.Hand; statusMode.Background = Brushes.Transparent;
            statusMode.MouseLeftButtonDown += (s, e) => { e.Handled = true; SetMode(cfg.Mode == "voice" ? "speed" : cfg.Mode == "speed" ? "manual" : "voice"); };
            statusMid.ToolTip = "Time so far / how long the whole script will take, and how far through it you are";
            Grid.SetRow(bar, 1); grid.Children.Add(bar);

            Content = root;
            ContextMenu = BuildMenu();
            ApplyFont();
            ApplyFocusMode();
            mirror.ScaleX = cfg.Mirror ? -1 : 1;

            // Drag to move at any time, also mid-take. Done in screen pixels (DragMove misbehaves across mixed-DPI screens).
            MouseLeftButtonDown += (s, e) =>
            {
                if (clickThrough || hwnd == IntPtr.Zero) return;
                POINT p; GetCursorPos(out p);
                var r = PxRect();
                dragFrom = p; dragWin = new System.Drawing.Point(r.L, r.T); dragRect = r; dragging = true;
                sizing = EdgeAt(p);      // 0 = the middle: move the strip. An edge or the corner grip: resize it.
                CaptureMouse(); e.Handled = true;
            };
            MouseMove += (s, e) =>
            {
                POINT p; GetCursorPos(out p);
                if (!dragging) { if (!clickThrough && hwnd != IntPtr.Zero) Cursor = EdgeCursor(EdgeAt(p)); return; }
                if ((GetAsyncKeyState(0x01) & 0x8000) == 0) { dragging = false; ReleaseMouseCapture(); SaveSoon(); return; }  // button already up
                int dx = p.X - dragFrom.X, dy = p.Y - dragFrom.Y;
                if (sizing == 0)
                { SetWindowPos(hwnd, IntPtr.Zero, dragWin.X + dx, dragWin.Y + dy, 0, 0, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE); return; }
                double k = PxScale(); int minW = (int)(MinWidth * k), minH = (int)(MinHeight * k);
                int L = dragRect.L, T = dragRect.T, R = dragRect.R, B = dragRect.B;
                if ((sizing & 1) != 0) L = Math.Min(L + dx, R - minW);
                if ((sizing & 2) != 0) R = Math.Max(R + dx, L + minW);
                if ((sizing & 4) != 0) T = Math.Min(T + dy, B - minH);
                if ((sizing & 8) != 0) B = Math.Max(B + dy, T + minH);
                SetWindowPos(hwnd, IntPtr.Zero, L, T, R - L, B - T, SWP_NOZORDER | SWP_NOACTIVATE);
            };
            MouseLeftButtonUp += (s, e) => { if (dragging) { dragging = false; ReleaseMouseCapture(); layoutDirty = true; SaveSoon(); FollowBlackout(); } };
            LostMouseCapture += (s, e) => { dragging = false; };
            MouseLeave += (s, e) => { if (!dragging) Cursor = null; };
        }

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        bool dragging; POINT dragFrom; System.Drawing.Point dragWin; RECT dragRect; int sizing;

        double PxScale() { var r = PxRect(); return ActualWidth > 0 ? (r.R - r.L) / ActualWidth : 1; }

        // Which edge of the strip a screen point is on: 1 left, 2 right, 4 top, 8 bottom (added up at a corner), 0 = none.
        // Done by hand because the window has no Windows frame, so Windows will not resize it for us.
        int EdgeAt(POINT p)
        {
            var r = PxRect(); double k = PxScale();
            int e = (int)(9 * k), g = (int)(28 * k), c = (int)(18 * k), z = 0;
            if (p.X >= r.R - g && p.Y >= r.B - g) return 2 | 8;      // the drawn grip
            if (p.X < r.L + e) z |= 1; else if (p.X >= r.R - e) z |= 2;
            if (p.Y < r.T + (int)(5 * k)) z |= 4; else if (p.Y >= r.B - e) z |= 8;
            if ((z & 12) != 0 && (z & 3) == 0) { if (p.X < r.L + c) z |= 1; else if (p.X >= r.R - c) z |= 2; }      // near a corner along the top or bottom
            return z;
        }

        static Cursor EdgeCursor(int z)
        {
            if (z == 0) return null;
            if (z == (1 | 4) || z == (2 | 8)) return Cursors.SizeNWSE;
            if (z == (2 | 4) || z == (1 | 8)) return Cursors.SizeNESW;
            return (z & 3) != 0 ? Cursors.SizeWE : Cursors.SizeNS;
        }
        Border mainBtn, againBtn;
        TakeReview review;
        Border welcome, toastBox; TextBlock toastText, freeTime; StackPanel freeBox;

        // The first thing a new user sees: no script yet, so three big ways to bring one in.
        Border BuildWelcome()
        {
            var ui = new FontFamily("Segoe UI"); var semi = new FontFamily("Segoe UI Semibold");
            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(16, 8, 16, 8) };
            sp.Children.Add(new TextBlock { Text = "What would you like to say?", FontFamily = semi, FontSize = 22, Foreground = Future,
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap });
            sp.Children.Add(new TextBlock { Text = "Give me your words. I scroll them under the camera while you record, and follow your voice.", FontFamily = ui, FontSize = 14,
                Foreground = Dim, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 12) });
            var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
            row.Children.Add(BigButton("Open a script", "Pick a text file with what you want to say", OpenScript));
            row.Children.Add(BigButton("Paste my words", "Uses the text you last copied", PasteScript));
            row.Children.Add(BigButton("Write it here", "Type your words in a simple window", EditScript));
            row.Children.Add(BigButton("Just talk, no script", "Starts recording now. Talk freely; press Stop when you are done.", () => { if (state == State.Idle) BeginTake(); }));
            sp.Children.Add(row);
            // video or podcast, said in words and one click to change
            var kind = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
            kind.Children.Add(new TextBlock { Text = "I am recording:", FontFamily = ui, FontSize = 13.5, Foreground = Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            welcomeVideo = KindPill("a video (camera and sound)", () => SetPodcast(false));
            welcomePodcast = KindPill("a podcast (sound only)", () => SetPodcast(true));
            kind.Children.Add(welcomeVideo); kind.Children.Add(welcomePodcast);
            welcomeCam = new TextBlock { FontFamily = ui, FontSize = 13, Foreground = Dim, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0), TextDecorations = TextDecorations.Underline, ToolTip = "Choose the camera and see its picture" };
            welcomeCam.MouseLeftButtonDown += (s, e) => { e.Handled = true; };
            welcomeCam.MouseLeftButtonUp += (s, e) => { e.Handled = true; if (preview == null) TogglePreview(); };
            kind.Children.Add(welcomeCam);
            welcomeMic = new TextBlock { FontFamily = ui, FontSize = 13, Foreground = Dim, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0), TextDecorations = TextDecorations.Underline, ToolTip = "Choose the microphone and see what it hears" };
            welcomeMic.MouseLeftButtonDown += (s, e) => { e.Handled = true; };
            welcomeMic.MouseLeftButtonUp += (s, e) => { e.Handled = true; OpenMicWindow(); };
            kind.Children.Add(welcomeMic);
            sp.Children.Add(kind);
            sp.Children.Add(new TextBlock { Text = "Or drop a text file on this strip.  New here? Menu  \u2630  > How it works.", FontFamily = ui, FontSize = 12.5,
                Foreground = Dim, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) });
            return new Border { Child = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Visibility = Visibility.Collapsed };
        }

        Border welcomeVideo, welcomePodcast;
        Border KindPill(string label, Action click)
        {
            var t = new TextBlock { Text = label, FontFamily = new FontFamily("Segoe UI Semibold"), FontSize = 13 };
            var b = new Border { Child = t, CornerRadius = new CornerRadius(9), Padding = new Thickness(11, 4, 11, 5), Margin = new Thickness(3, 0, 3, 0),
                BorderThickness = new Thickness(1), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            b.MouseLeftButtonDown += (s, e) => { e.Handled = true; };
            b.MouseLeftButtonUp += (s, e) => { e.Handled = true; click(); ShowKind(); };
            return b;
        }
        void ShowKind()
        {
            if (welcomeVideo == null) return;
            welcomeCam.Text = "Camera: " + cfg.Camera + "  (change)";
            welcomeCam.Visibility = cfg.Podcast ? Visibility.Collapsed : Visibility.Visible;
            string mn = MicLabel(cfg.Mic);
            welcomeMic.Text = "Mic: " + (mn.Length > 36 ? mn.Substring(0, 34) + "..." : mn) + "  (change)";
            foreach (var p in new[] { welcomeVideo, welcomePodcast })
            {
                bool on = (p == welcomePodcast) == cfg.Podcast;
                p.BorderBrush = on ? Current : Dim; ((TextBlock)p.Child).Foreground = on ? Current : Dim;
                p.Background = on ? new SolidColorBrush(Color.FromArgb(0x22, 0xF4, 0xD6, 0x6F)) : Brushes.Transparent;
            }
        }

        Border BigButton(string label, string tip, Action click)
        {
            var dark = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x16));
            var t = new TextBlock { Text = label, FontFamily = new FontFamily("Segoe UI Semibold"), FontSize = 15, Foreground = dark };
            var b = new Border { Child = t, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 8, 16, 9), Margin = new Thickness(5, 4, 5, 4),
                Background = Coral, Cursor = Cursors.Hand, ToolTip = tip };
            b.MouseEnter += (s, e) => { b.Background = Current; };
            b.MouseLeave += (s, e) => { b.Background = Coral; };
            b.MouseLeftButtonDown += (s, e) => { e.Handled = true; };
            b.MouseLeftButtonUp += (s, e) => { e.Handled = true; click(); };
            return b;
        }

        void ShowReview(string file, int number, double length, bool bad)
        {
            if (file == null || !File.Exists(file)) return;
            if (((Border)help.Tag).Visibility == Visibility.Visible) ToggleHelp();
            review.Show(file, (number > 0 ? "Take " + number + ":  " : "") + System.IO.Path.GetFileName(file) + (bad ? "  (BAD)" : ""), length);
        }

        // The newest take in the takes folder, whatever script it was read from.
        void ReviewLast()
        {
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            string dir = TakesDir();
            var last = !Directory.Exists(dir) ? null : new DirectoryInfo(dir).GetFiles("*_take_*")
                .Where(f => f.Extension.ToLowerInvariant() == ".mp4" || f.Extension.ToLowerInvariant() == ".wav")
                .OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
            if (last == null) { Toast("No takes yet in " + dir, 6); return; }
            var m = Regex.Match(last.Name, @"_take_(\d+)"); int n = 0; if (m.Success) int.TryParse(m.Groups[1].Value, out n);
            ShowReview(last.FullName, n, 0, last.Name.Contains("_BAD."));
        }

        // Build the podcast in its own window (Builder.cs): tick takes, pick music, Build, then listen on the strip.
        // Make the video in its own window (Builder.cs): pick a take, Make, then watch it on the strip.
        VideoMaker videoWin;
        void MakeVideo(string startTake)
        {
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            if (!EditorHome.Found(appDir)) { Toast("The editor is not installed: put the TakeEditor folder beside the Teleprompter folder"); return; }
            if (videoWin != null) { videoWin.Activate(); return; }
            review.StopPlayer();
            // The Take Editor has its own window since Dec 7, 2026 (make, review, fix): one window for the job, whether it
            // is opened from here or on its own. The window below is only for an older TakeEditor folder without it.
            string editorWindow = System.IO.Path.Combine(EditorHome.Dir(appDir), "TakeEditor.ps1");
            if (System.IO.File.Exists(editorWindow))
            {
                try
                {
                    string args = "-NoProfile -STA -WindowStyle Hidden -ExecutionPolicy Bypass -File \"" + editorWindow + "\""
                                + (string.IsNullOrEmpty(startTake) ? "" : " -Take \"" + startTake + "\"");
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe", args)
                        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = EditorHome.Dir(appDir) });
                    Toast("The Take Editor is opening");
                    return;
                }
                catch (Exception ex) { Toast("The Take Editor could not start: " + ex.Message); }
            }
            string tts = FindTts();
            videoWin = new VideoMaker(EditorHome.Dir(appDir), TakesDir(), tts == null ? null : System.IO.Path.Combine(tts, ".venv", "Scripts", "python.exe"), FindBlender(), startTake, (mp4, heading) =>
            {
                if (((Border)help.Tag).Visibility == Visibility.Visible) ToggleHelp();
                review.Show(mp4, heading, 0); Activate();
            });
            videoWin.Closed += (s, e) => { videoWin = null; };
            videoWin.Show();
        }

        PodcastBuilder builderWin;
        void BuildPodcast()
        {
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            if (!EditorHome.Found(appDir)) { Toast("The editor is not installed: put the TakeEditor folder beside the Teleprompter folder"); return; }
            if (builderWin != null) { builderWin.Activate(); return; }
            review.StopPlayer();
            builderWin = new PodcastBuilder(EditorHome.Dir(appDir), TakesDir(), FindBlender(), cfg, SaveSoon, (wav, heading) =>
            {
                if (!File.Exists(wav)) { Toast("The podcast file is missing: " + wav, 8); return; }
                if (((Border)help.Tag).Visibility == Visibility.Visible) ToggleHelp();
                review.Show(wav, heading, 0); Activate();
            });
            builderWin.Closed += (s, e) => { builderWin = null; };
            builderWin.Show();
        }

        Border Pill(string label, Brush color, Action click)
        {
            var t = new TextBlock { Text = label, FontFamily = new FontFamily("Segoe UI Semibold"), FontSize = 13, Foreground = color,
                VerticalAlignment = VerticalAlignment.Center };
            var b = new Border { Child = t, CornerRadius = new CornerRadius(11), Padding = new Thickness(12, 2, 12, 3), Margin = new Thickness(6, 1, 0, 1),
                BorderThickness = new Thickness(1), BorderBrush = color, Background = Brushes.Transparent, Cursor = Cursors.Hand };
            b.MouseEnter += (s, e) => b.Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
            b.MouseLeave += (s, e) => b.Background = Brushes.Transparent;
            b.MouseLeftButtonDown += (s, e) => { e.Handled = true; click(); };
            return b;
        }

        void SetPill(Border b, string label, Brush color)
        {
            var t = (TextBlock)b.Child;
            if (t.Text != label) t.Text = label;
            t.Foreground = color; b.BorderBrush = color;
        }

        const string HelpText =
            "HOW IT WORKS\n\n" +
            "1.  Your words.  Menu > Script > Open or Paste, or drop a text file on the strip.\n" +
            "2.  The strip.  Drag it right under your camera lens (menu > Screen > Place the strip). Drag an edge or the corner grip to resize it.\n" +
            "3.  Sound check, once per microphone and room (menu > Sound). It picks the mic, the level and the voice settings for you.\n" +
            "4.  Record.  Press the Record button. The words follow your voice, so read at your own pace. Press Stop when you are done.\n" +
            "     No script? Press Record anyway and just talk.\n" +
            "5.  Review.  A card shows whether the sound is good and plays the take back. Keep it, or record again.\n" +
            "6.  Finish.  Menu > Takes > Build the podcast, or Make the video from a take. Both do the editing for you.\n\n" +
            "Video or podcast?  Menu > Mode. Practice mode scrolls the words without recording.\n" +
            "Everything is in the menu: the button with three lines at the bottom right, or right-click the strip.\n\n\n" +
            "KEYS, if you like them  (the Ctrl+Alt keys and F8 to F10 work even when another app is in front)\n\n" +
            "Space  or  Ctrl+Alt+R      Record. During a take: pause and resume.\n" +
            "Esc  or  Ctrl+Alt+S      Stop and save.\n" +
            "Home  or  Ctrl+Alt+N      Start over from the top as a new take.\n" +
            "F8 / F10 / F9      Record / stop / start over.\n" +
            "B      Mark the take as bad.        M      Drop a marker.\n" +
            "V      How the words move: voice, steady speed, manual.\n" +
            "Up / Down      Slower / faster in speed mode; a line back / forward otherwise.\n" +
            "PgUp / PgDn      A sentence back / forward (clickers send these).\n" +
            "Mouse wheel      Scroll.  With Ctrl: text size.\n" +
            "Ctrl+Down / Ctrl+Up      Strip one line taller / shorter.\n" +
            "D      Video or podcast.        R      Practice.\n" +
            "N      Sound check.        P      Camera preview.        K      Light check.\n" +
            "O      Open a script.        Ctrl+V      Paste one.        E      Edit it.\n" +
            "F      Focus: one phrase at a time under the lens.        X      Mirror.\n" +
            "C      Place the strip under the camera.        F11      Click-through.\n" +
            "L      Keep the screen black.        T      Takes folder.        Ctrl+Q      Quit.\n\n" +
            "Takes are saved next to the script in a 'takes' folder, with a log (takes_log.csv).";

        // The menu: the take on top, then what you are making (Mode), then one submenu per thing you set up.
        // Submenu titles show the current choice, and every on/off item shows a tick.
        ContextMenu BuildMenu()
        {
            var m = new ContextMenu();
            var refresh = new List<Action>();      // run each time the menu opens
            Func<string, string, Action, MenuItem> item = (h, g, a) => { var mi = new MenuItem { Header = h, InputGestureText = g }; mi.Click += (s, e) => a(); return mi; };
            Func<string, string, Func<bool>, Action, MenuItem> tick = (h, g, get, a) =>
            {
                var mi = new MenuItem { Header = h, InputGestureText = g, IsCheckable = true };
                mi.Click += (s, e) => a();
                refresh.Add(() => { mi.IsChecked = get(); });
                return mi;
            };
            Func<string, Action<MenuItem>, MenuItem> lazy = (h, fill) =>
            {   // a list that is looked up when it opens (cameras, mics)
                var mi = new MenuItem { Header = h };
                mi.Items.Add(new MenuItem { Header = "..." });
                mi.SubmenuOpened += (s, e) => { if (e.OriginalSource == mi) fill(mi); };
                return mi;
            };
            m.Opened += (s, e) => { foreach (var r in refresh) r(); };

            // ---- the take
            var takeItem = item("Record take", "Space", StartPause);
            var againItem = item("Start over as a new take", "Home", Restart);
            var stopItem = item("Stop and save", "Esc", StopTake);
            refresh.Add(() =>
            {
                takeItem.Header = state == State.Idle ? (!cfg.Record ? "Start reading (not recording)" : cfg.Podcast ? "Record podcast take" : "Record take")
                    : state == State.Paused ? "Resume" : state == State.Running ? "Pause" : state == State.Countdown ? "Skip the countdown" : "Record take";
                takeItem.IsEnabled = state != State.Arming && state != State.Ending;
                stopItem.IsEnabled = state != State.Idle;
            });
            m.Items.Add(takeItem); m.Items.Add(againItem); m.Items.Add(stopItem);
            m.Items.Add(new Separator());

            // ---- what you are making
            var mode = new MenuItem();
            mode.Items.Add(tick("Video (camera and mic)", "", () => !cfg.Podcast && cfg.Record, () => { cfg.Record = true; SetPodcast(false); SaveSoon(); }));
            mode.Items.Add(tick("Podcast (audio only)", "D", () => cfg.Podcast && cfg.Record, () => { cfg.Record = true; SetPodcast(true); SaveSoon(); }));
            mode.Items.Add(tick("Practice (prompter only, nothing recorded)", "R", () => !cfg.Record, () => { if (cfg.Record) ToggleRecord(); }));
            refresh.Add(() => { mode.Header = "Mode:  " + (!cfg.Record ? "Practice" : cfg.Podcast ? "Podcast" : "Video"); });
            m.Items.Add(mode);
            m.Items.Add(new Separator());

            // ---- the script and how it moves
            var script = new MenuItem { Header = "Script" };
            script.Items.Add(item("Open...", "O", OpenScript));
            script.Items.Add(item("Paste from the clipboard", "Ctrl+V", PasteScript));
            script.Items.Add(item("Edit...", "E", EditScript));
            script.Items.Add(item("Pick the lines for the second camera...", "", MarkCam2Lines));
            m.Items.Add(script);

            var follow = new MenuItem();
            follow.Items.Add(tick("My voice", "", () => cfg.Mode == "voice", () => SetMode("voice")));
            follow.Items.Add(tick("Steady speed", "", () => cfg.Mode == "speed", () => SetMode("speed")));
            follow.Items.Add(tick("Manual (keys or clicker)", "", () => cfg.Mode == "manual", () => SetMode("manual")));
            follow.Items.Add(new Separator());
            follow.Items.Add(lazy("Listen on", FillFollowMicMenu));
            refresh.Add(() => { follow.Header = "Follow:  " + (cfg.Mode == "voice" ? "my voice" : cfg.Mode == "speed" ? "steady speed, " + cfg.Wpm + " wpm" : "manual"); });
            m.Items.Add(follow);

            var text = new MenuItem { Header = "Text" };
            text.Items.Add(item("Bigger", "Ctrl +", () => SetFont(cfg.FontSize + 4)));
            text.Items.Add(item("Smaller", "Ctrl -", () => SetFont(cfg.FontSize - 4)));
            text.Items.Add(new Separator());
            text.Items.Add(tick("Focus: one phrase under the lens", "F", () => cfg.Focus, ToggleFocus));
            text.Items.Add(item("Taller strip: show one more line ahead", "Ctrl+Down", () => StripLines(1)));
            text.Items.Add(item("Shorter strip: one line less", "Ctrl+Up", () => StripLines(-1)));
            text.Items.Add(tick("Centre the lines", "", () => cfg.Center, () => { cfg.Center = !cfg.Center; ApplyFont(); SaveSoon(); }));
            text.Items.Add(tick("Mirror", "X", () => cfg.Mirror, ToggleMirror));
            text.Items.Add(new Separator());
            var op = new MenuItem { Header = "Background" };
            foreach (int pct in new[] { 60, 75, 88, 100 })
            {
                int p = pct;
                op.Items.Add(tick(p + "%", "", () => Math.Abs(cfg.BackOpacity - p / 100.0) < 0.01, () => { cfg.BackOpacity = p / 100.0; ApplyBackground(); SaveSoon(); }));
            }
            text.Items.Add(op);
            m.Items.Add(text);
            m.Items.Add(new Separator());

            // ---- sound, picture, screen
            var sound = new MenuItem { Header = "Sound" };
            sound.Items.Add(item("Choose the microphone and see its level...", "", OpenMicWindow));
            sound.Items.Add(item("Sound check (best mic, level, voice settings)...", "N", OpenSoundCheck));
            var micMenu = lazy("Microphone", FillMicMenu);
            refresh.Add(() => { micMenu.Header = "Microphone:  " + (cfg.Mic.Length == 0 ? "Windows default" : cfg.Mic); });
            sound.Items.Add(micMenu);
            var blendItem = tick("Blend a second mic for the top end (podcast)", "", () => AirMic(VoiceProfile.Load(appDir, cfg.Mic)).Length > 0, ToggleBlend);
            refresh.Add(() =>
            {
                string air = VoiceProfile.BlendMic(VoiceProfile.Load(appDir, cfg.Mic));
                blendItem.Header = air.Length > 0 ? "Blend in " + air + " for the top end (podcast)" : "Blend a second mic for the top end (needs a sound check)";
            });
            sound.Items.Add(blendItem);
            m.Items.Add(sound);

            var picture = new MenuItem { Header = "Picture" };
            var camMenu = lazy("Camera", FillCameraMenu);
            refresh.Add(() => { camMenu.Header = "Camera:  " + cfg.Camera + ", " + cfg.Quality + "p"; });
            picture.Items.Add(camMenu);
            picture.Items.Add(item("Choose the camera and check the framing...", "P", TogglePreview));
            var cam2Menu = lazy("Second camera", FillCamera2Menu);
            refresh.Add(() => { cam2Menu.Header = "Second camera:  " + (cfg.Camera2.Length == 0 ? "off" : cfg.Camera2); });
            picture.Items.Add(cam2Menu);
            picture.Items.Add(tick("Check the cameras before every take", "", () => cfg.CheckCams, () =>
            {
                cfg.CheckCams = !cfg.CheckCams; SaveSoon();
                Toast(cfg.CheckCams ? "Every camera's view is checked before a take starts" : "The cameras are not checked before a take");
            }));
            picture.Items.Add(new Separator());
            picture.Items.Add(item("Light check and Auto light...", "K", LightCheck));
            picture.Items.Add(tick("Light my face with the screen during takes", "", () => cfg.ScreenLight, ToggleScreenLight));
            picture.Items.Add(item("Camera back to automatic", "", ResetCamera));
            picture.Items.Add(new Separator());
            picture.Items.Add(item("Look: grade a take like Lightroom...", "G", OpenLook));
            refresh.Add(() => { picture.Header = cfg.Podcast ? "Picture (not used in podcast mode)" : "Picture"; });
            m.Items.Add(picture);

            var screen = new MenuItem { Header = "Screen" };
            screen.Items.Add(tick("Black during takes", "", () => cfg.BlackoutTakes, () => { cfg.BlackoutTakes = !cfg.BlackoutTakes; ApplyBlackout(); SaveSoon(); }));
            screen.Items.Add(tick("Black on every screen, not just this one", "", () => cfg.BlackoutAll, () => { cfg.BlackoutAll = !cfg.BlackoutAll; ApplyBlackout(); SaveSoon(); }));
            screen.Items.Add(tick("Black right now, until switched off", "L", () => cfg.Blackout, ToggleBlackout));
            screen.Items.Add(new Separator());
            screen.Items.Add(item("Place the strip under the camera", "C", ToggleCalibrate));
            screen.Items.Add(tick("Click-through (mouse passes through the strip)", "F11", () => clickThrough, ToggleClickThrough));
            m.Items.Add(screen);

            // ---- takes
            var takes = new MenuItem { Header = "Takes" };
            takes.Items.Add(item("Review the last take: play it, check its sound", "", ReviewLast));
            takes.Items.Add(tick("Show that review after every take", "", () => cfg.ReviewTakes, () => { cfg.ReviewTakes = !cfg.ReviewTakes; SaveSoon(); }));
            takes.Items.Add(item("Build the podcast...", "", BuildPodcast));
            takes.Items.Add(item("Make the video from a take...", "", () => MakeVideo(null)));
            takes.Items.Add(new Separator());
            takes.Items.Add(item("Open the takes folder", "T", OpenTakesFolder));
            takes.Items.Add(item("Mark the take as bad", "B", MarkBad));
            takes.Items.Add(item("Drop a marker", "M", Mark));
            takes.Items.Add(new Separator());
            var lead = new MenuItem();
            foreach (int sec in new[] { 0, 2, 3, 5, 8 })
            {
                int sc = sec;
                lead.Items.Add(tick(sc == 0 ? "None" : sc + " s", "", () => cfg.LeadIn == sc, () => { cfg.LeadIn = sc; Toast("Countdown " + sc + " s"); SaveSoon(); }));
            }
            refresh.Add(() => { lead.Header = "Countdown:  " + (cfg.LeadIn == 0 ? "none" : cfg.LeadIn + " s"); });
            takes.Items.Add(lead);
            var target = new MenuItem();
            foreach (int sec in new[] { 0, 60, 90, 175, 600, 900 })
            {
                int sc = sec;
                target.Items.Add(tick(sc == 0 ? "Off" : FormatTime(sc), "", () => cfg.TargetSeconds == sc, () => { cfg.TargetSeconds = sc; SaveSoon(); }));
            }
            refresh.Add(() => { target.Header = "Warn when longer than:  " + (cfg.TargetSeconds == 0 ? "off" : FormatTime(cfg.TargetSeconds)); });
            takes.Items.Add(target);
            m.Items.Add(takes);
            m.Items.Add(new Separator());

            m.Items.Add(item("How it works, and the keys", "F1", ToggleHelp));
            m.Items.Add(item("Quit", "Ctrl+Q", Close));
            foreach (var r in refresh) r();
            return m;
        }

        void SetPodcast(bool on) { if (cfg.Podcast != on) TogglePodcast(); }

        // What the recorder is asked to open for a video take. The last part is the sound check's choice for this mic
        // ("raw" = Windows' own noise suppression and level pumping off), empty when the mic has no sound check.
        string CamKey() { return cfg.Camera + "|" + cfg.Quality + "|" + cfg.Mic + "|" + VoiceProfile.Str(VoiceProfile.Load(appDir, cfg.Mic), "mode", "") + "|" + (cfg.Camera2 == cfg.Camera ? "" : cfg.Camera2); }

        // ---------------------------------------------------------- podcast mode (audio only)
        // The mic alone, opened the way the last sound check found best for it (Windows processing on or off, mic level).
        // Without a sound check: processing off, level untouched.
        string AudioKey(Dictionary<string, object> vp)
        {
            return "audio|" + cfg.Mic + "|" + VoiceProfile.Str(vp, "mode", "raw") + "|" + VoiceProfile.Int(vp, "level", -1) + "|" + AirMic(vp);
        }

        // The second mic of a blended take: the one the sound check found to hear higher than this mic. It is recorded
        // beside each podcast take (takes\air\) and Make Podcast adds its top end. "" = none, or switched off.
        string AirMic(Dictionary<string, object> vp) { return VoiceProfile.BlendOn(vp) ? VoiceProfile.BlendMic(vp) : ""; }

        void ToggleBlend()
        {
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            var vp = VoiceProfile.Load(appDir, cfg.Mic);
            string air = VoiceProfile.BlendMic(vp);
            if (air.Length == 0) { Toast("No second mic for this one yet: run a sound check (N) with two or more mics ticked", 8); return; }
            bool on = !VoiceProfile.BlendOn(vp);
            try
            {
                ((Dictionary<string, object>)vp["blend"])["on"] = on;
                File.WriteAllText(VoiceProfile.PathFor(appDir, cfg.Mic), new JavaScriptSerializer().Serialize(vp));
            }
            catch (Exception ex) { Toast("Could not save: " + ex.Message, 8); return; }
            if (cfg.Podcast) { rec.Send("release", null); rec.InitCamera = null; }     // the next take opens the mics afresh
            Toast(on ? "Blend on: podcast takes also record " + air + " for the top end" : "Blend off: podcast takes use " + (cfg.Mic.Length > 0 ? cfg.Mic : "the main mic") + " alone", 8);
        }

        void EnsureMic(Action ok, Action<string> fail)
        {
            var vp = VoiceProfile.Load(appDir, cfg.Mic);
            string key = AudioKey(vp);
            if (rec.InitCamera == key) { ok(); return; }
            string air = AirMic(vp);
            rec.Send("ainit " + cfg.Mic + "|" + VoiceProfile.Str(vp, "mode", "raw") + "|" + air, reply =>
            {
                if (!reply.StartsWith("ok ainit")) { fail(reply.Substring(Math.Min(4, reply.Length))); return; }
                rec.InitCamera = key;
                if (air.Length > 0 && reply.EndsWith("air=no")) Toast("The second mic (" + air + ") did not open: this take uses the main mic alone", 8);
                int level = VoiceProfile.Int(vp, "level", -1);
                if (level >= 0) rec.Send("micvol " + level, r => ok()); else ok();
            });
        }

        void TogglePodcast()
        {
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            cfg.Podcast = !cfg.Podcast;
            ClosePreview();
            rec.Send("release", null); rec.InitCamera = null;
            if (cfg.Podcast && !cfg.Record) cfg.Record = true;
            ApplyBlackout(); SaveSoon();
            if (!cfg.Podcast) { Toast("Video mode: takes record the camera again"); return; }
            var pvp = VoiceProfile.Load(appDir, cfg.Mic);
            Toast(pvp != null ? "Podcast mode: audio only, using this mic's sound check" + (AirMic(pvp).Length > 0 ? ", blended with " + AirMic(pvp) : "")
                : "Podcast mode: audio only. Press N for a sound check first (mic, level, voice settings)", 8);
        }

        SoundCheckWindow soundWin;
        void OpenSoundCheck()
        {
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            if (!EditorHome.Found(appDir)) { Toast("The editor is not installed: put the TakeEditor folder beside the Teleprompter folder"); return; }
            if (soundWin != null) { soundWin.Activate(); return; }
            string tts = FindTts();
            if (tts == null) { Toast("The Python environment (tts) was not found: see READ ME, WHISPER ENVIRONMENT", 8); return; }
            ClosePreview();
            if (wf != null) wf.Listen(false);
            soundWin = new SoundCheckWindow(appDir, System.IO.Path.Combine(tts, ".venv", "Scripts", "python.exe"), rec, cfg.Mic, mic =>
            {
                cfg.Mic = mic; rec.InitCamera = null; rec.Send("release", null);
                if (cfg.FollowMic.Length == 0 && wf != null) { StopVoice(); StartVoice(); }
                SaveSoon();
                string air = AirMic(VoiceProfile.Load(appDir, mic));
                string on = mic.Length > 0 ? mic : "the Windows default mic";
                if (!cfg.Record) Toast("Sound check saved for " + on + ". Practice mode is on, so nothing is recorded: pick Video or Podcast in the Mode menu.", 10);
                else if (cfg.Podcast) Toast("Sound check saved. Podcast takes record audio on " + on + (air.Length > 0 ? ", with " + air + " blended in for the top end" : ""), 8);
                else Toast("Sound check saved. Video takes now use " + on + " with its checked level and settings", 8);
            });
            soundWin.Closed += (s, e) => { soundWin = null; rec.InitCamera = null; };
            soundWin.Show();
        }

        // Open the camera if needed and apply the locked exposure / white balance from Auto light.
        void EnsureCamera(Action ok, Action<string> fail)
        {
            string key = CamKey();
            Action apply = () => rec.Send("camset exp=" + cfg.CamExposure + " wb=" + cfg.CamWhiteBalance, r => ok());
            if (rec.InitCamera == key) { apply(); return; }
            rec.Send("init " + key, reply =>
            {
                if (!reply.StartsWith("ok init")) { fail(reply.Substring(Math.Min(4, reply.Length))); return; }
                rec.InitCamera = key;
                string used = reply.Length > 8 ? reply.Substring(8) : "";
                int plus = used.IndexOf(" + "); if (plus > 0) used = used.Substring(0, plus);
                if (used.Length > 0 && used != cfg.Camera && used != usedCamera) Toast("\"" + cfg.Camera + "\" is not connected. Using " + used + " instead.", 8);
                usedCamera = used;
                string micPart = plus > 0 ? reply.Substring(8 + plus + 3) : "";
                if (cfg.Mic.Length > 0 && micPart.StartsWith("Windows default mic") && micWarned != cfg.Mic)
                { micWarned = cfg.Mic; Toast("\"" + cfg.Mic + "\" is not connected. Recording with the Windows default mic instead.", 8); }
                var c2 = Regex.Match(reply, @" cam2=(.+)$");
                usedCamera2 = c2.Success && c2.Groups[1].Value != "no" ? c2.Groups[1].Value : null;
                if (cfg.Camera2.Length > 0 && cfg.Camera2 != cfg.Camera && usedCamera2 == null && cam2Warned != cfg.Camera2)
                { cam2Warned = cfg.Camera2; Toast("The second camera \"" + cfg.Camera2 + "\" is not connected. Takes record one camera until it is plugged in.", 8); }
                if (usedCamera2 != null)
                {   // a moment for its exposure to settle, then look at where the head sits in its picture
                    var c2t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
                    c2t.Tick += (s2, e2) => { c2t.Stop(); CheckCam2Framing(); };
                    c2t.Start();
                }
                // video takes use the sound check too: the level it chose for this mic (put back when the camera is released)
                int level = VoiceProfile.Int(VoiceProfile.Load(appDir, cfg.Mic), "level", -1);
                if (level >= 0) rec.Send("micvol " + level, r => apply()); else apply();
            });
        }

        // The mics connected right now; every mic ever seen is remembered, like the cameras.
        void WithMics(Action<List<string>> got)
        {
            rec.Send("mics", reply =>
            {
                var on = new List<string>();
                if (reply.StartsWith("mics ")) on.AddRange(reply.Substring(5).Split('|').Where(x => x.Length > 0));
                var known = new List<string>(cfg.KnownMics ?? new string[0]);
                bool grew = false;
                foreach (string n in on) if (!known.Contains(n)) { known.Add(n); grew = true; }
                if (grew) { cfg.KnownMics = known.ToArray(); SaveSoon(); }
                got(on);
            });
        }
        List<string> MissingMics(List<string> on) { return new[] { cfg.Mic }.Concat(cfg.KnownMics ?? new string[0]).Where(x => x.Length > 0 && !on.Contains(x)).Distinct().ToList(); }
        static string MicLabel(string n) { return string.IsNullOrEmpty(n) ? "Windows default" : n; }

        // Switch the recording mic. The microphone window opens so its level is seen, not just announced.
        void SetMic(string n)
        {
            if (cfg.Mic.Length > 0 && !(cfg.KnownMics ?? new string[0]).Contains(cfg.Mic)) cfg.KnownMics = (cfg.KnownMics ?? new string[0]).Concat(new[] { cfg.Mic }).ToArray();
            cfg.Mic = n; micWarned = null; SaveSoon(); ShowKind();
            ReopenCamera();
            if (cfg.FollowMic.Length == 0 && wf != null) { StopVoice(); StartVoice(); }
            if (micWin == null && state == State.Idle) OpenMicWindow();
            else if (micWin == null) Toast("Recording mic: " + MicLabel(n));
        }

        void CloseMicWindow() { if (micWin != null) micWin.Close(); }

        // The mic is chosen here, beside a live level bar: pick one, talk, and see that it hears you.
        void OpenMicWindow()
        {
            if (micWin != null) { micWin.Activate(); return; }
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            var uiF = new FontFamily("Segoe UI"); var semi = new FontFamily("Segoe UI Semibold");
            micWin = new Window { Title = "Microphone", Width = 560, SizeToContent = SizeToContent.Height, Topmost = true, WindowStyle = WindowStyle.ToolWindow,
                Background = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x16)), ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
                Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var box = new ComboBox { Margin = new Thickness(8, 0, 0, 0), FontFamily = uiF, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Which microphone records your takes" };
            var row = new DockPanel();
            var cap = new TextBlock { Text = "Microphone", FontFamily = semi, FontSize = 13.5, Foreground = Future, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(cap, Dock.Left); row.Children.Add(cap); row.Children.Add(box);
            var hint = new TextBlock { FontFamily = uiF, FontSize = 12.5, Foreground = Current, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 10) };
            var fill = new Border { HorizontalAlignment = HorizontalAlignment.Left, Width = 0, CornerRadius = new CornerRadius(4), Background = Brushes.LimeGreen };
            var track = new Border { Height = 18, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.FromRgb(0x26, 0x2C, 0x30)), Child = fill };
            var heard = new TextBlock { FontFamily = semi, FontSize = 14.5, Foreground = Future, Margin = new Thickness(0, 7, 0, 10), TextWrapping = TextWrapping.Wrap };
            var checkNote = new TextBlock { FontFamily = uiF, FontSize = 12.5, Foreground = Dim, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            var checkBtn = BigButton("Sound check...", "Compares your mics, sets the level and the voice settings. A minute or two.", () => { CloseMicWindow(); OpenSoundCheck(); });
            var checkRow = new DockPanel(); DockPanel.SetDock(checkBtn, Dock.Right); checkRow.Children.Add(checkBtn); checkRow.Children.Add(checkNote);
            var sp = new StackPanel { Margin = new Thickness(14, 12, 14, 12) };
            sp.Children.Add(row); sp.Children.Add(hint); sp.Children.Add(track); sp.Children.Add(heard); sp.Children.Add(checkRow);
            micWin.Content = sp;

            bool filling = false; string shown = null;
            Action startMeter = () =>
            {
                if (micMeter != null) micMeter.Stop();
                micPeak = 0;
                var m = new MicCapture { Device = MicCapture.Find(cfg.Mic) };
                m.Data += bytes =>
                {
                    int pk = 0;
                    for (int i = 0; i + 1 < bytes.Length; i += 2) { int v = Math.Abs((int)(short)(bytes[i] | (bytes[i + 1] << 8))); if (v > pk) pk = v; }
                    float f = pk / 32768f; if (f > micPeak) micPeak = f;
                };
                micMeter = m; m.Start();
            };
            Action fillMics = () => WithMics(on =>
            {
                if (micWin == null) return;
                var gone = MissingMics(on);
                string sig = string.Join("|", on) + "#" + string.Join("|", gone) + "#" + cfg.Mic;
                if (sig == shown) return;
                shown = sig; filling = true; box.Items.Clear();
                box.Items.Add(new ComboBoxItem { Content = "Windows default", Tag = "", IsSelected = cfg.Mic.Length == 0 });
                foreach (string n in on) box.Items.Add(new ComboBoxItem { Content = n, Tag = n, IsSelected = n == cfg.Mic });
                foreach (string n in gone) box.Items.Add(new ComboBoxItem { Content = n + "   (not connected)", Tag = n, IsEnabled = false, IsSelected = n == cfg.Mic });
                filling = false;
                bool missing = cfg.Mic.Length > 0 && !on.Contains(cfg.Mic);
                hint.Text = missing ? "\"" + cfg.Mic + "\" is not connected, so the bar shows the Windows default mic. Video takes fall back to that mic; podcast takes will not start. Connect it, or pick another here."
                    : System.Text.RegularExpressions.Regex.IsMatch(cfg.Mic, "^(Headset|Hands-Free)|AirPods") ? "A Bluetooth headset switches to call sound while its mic is in use."
                    : gone.Count > 0 ? "Pick a microphone, then talk: the bar shows what it hears. " + gone[0] + " is not connected."
                    : "Pick a microphone, then talk: the bar shows what it hears.";
                checkNote.Text = VoiceProfile.Load(appDir, cfg.Mic) != null ? "This mic has a sound check: takes use its checked level and settings."
                    : "No sound check for this mic yet. It sets the right level and voice settings.";
                startMeter();
            });
            box.SelectionChanged += (s, e) =>
            {
                var it = box.SelectedItem as ComboBoxItem;
                if (filling || it == null || (string)it.Tag == cfg.Mic) return;
                SetMic((string)it.Tag); fillMics();
            };
            double level = 0; int ticks = 0; DateTime lastHeard = DateTime.MinValue;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (s, e) =>
            {
                if (state != State.Idle) { CloseMicWindow(); return; }      // a take owns the mic
                if (++ticks % 60 == 0 && !box.IsDropDownOpen) fillMics();
                if (micMeter == null) return;
                double p = micPeak; micPeak = 0;
                level = Math.Max(p, level * 0.8);
                double db = level > 0.00003 ? 20 * Math.Log10(level) : -90;
                fill.Width = Math.Max(0, track.ActualWidth * Math.Max(0, Math.Min(1, (db + 60) / 60)));
                fill.Background = db > -3 ? Coral : Brushes.LimeGreen;
                if (db > -40) lastHeard = DateTime.Now;
                heard.Text = micMeter.Error != null ? "This microphone could not be opened. Pick another."
                    : db > -3 ? "Very loud. Move back a little, or run the sound check."
                    : (DateTime.Now - lastHeard).TotalSeconds < 1.5 ? "I can hear you."
                    : "Say something. The bar should move when you talk.";
            };
            micWin.Closed += (s, e) => { timer.Stop(); if (micMeter != null) { micMeter.Stop(); micMeter = null; } micWin = null; };
            micWin.Show();
            fillMics(); timer.Start();
        }

        void FillMicMenu(MenuItem micMenu)
        {
            micMenu.Items.Clear();
            micMenu.Items.Add(new MenuItem { Header = "(looking...)", IsEnabled = false });
            WithMics(on =>
            {
                micMenu.Items.Clear();
                foreach (string name in new[] { "" }.Concat(on))
                {
                    string n = name;
                    var mi = new MenuItem { Header = MicLabel(n), IsCheckable = true, IsChecked = n == cfg.Mic };
                    mi.Click += (s, e) => SetMic(n);
                    micMenu.Items.Add(mi);
                }
                foreach (string name in MissingMics(on))
                    micMenu.Items.Add(new MenuItem { Header = name + "   (not connected)", IsEnabled = false, IsCheckable = true, IsChecked = name == cfg.Mic });
            });
        }

        // The cameras connected right now. Every camera ever seen is remembered, so an unplugged one can be shown
        // as "not connected" instead of silently vanishing from the list.
        void WithCameras(Action<List<string>> got)
        {
            rec.Send("list", reply =>
            {
                var on = new List<string>();
                if (reply.StartsWith("cams ")) on.AddRange(reply.Substring(5).Split('|').Where(x => x.Length > 0));
                var known = new List<string>(cfg.KnownCameras ?? new string[0]);
                bool grew = false;
                foreach (string n in on) if (!known.Contains(n)) { known.Add(n); grew = true; }
                if (grew) { cfg.KnownCameras = known.ToArray(); SaveSoon(); }
                got(on);
            });
        }
        List<string> MissingCameras(List<string> on) { return new[] { cfg.Camera }.Concat(cfg.KnownCameras ?? new string[0]).Where(x => x.Length > 0 && !on.Contains(x)).Distinct().ToList(); }

        // Switch camera (or picture size). The framing window opens so the change is seen, not just announced.
        void SetCamera(string n)
        {
            if (cfg.Camera.Length > 0 && !(cfg.KnownCameras ?? new string[0]).Contains(cfg.Camera)) cfg.KnownCameras = (cfg.KnownCameras ?? new string[0]).Concat(new[] { cfg.Camera }).ToArray();
            if (cfg.Camera2 == n) cfg.Camera2 = "";      // one camera cannot be both
            cfg.Camera = n; SaveSoon(); ShowKind();
            ReopenCamera();
            if (preview == null && state == State.Idle && !cfg.Podcast) TogglePreview();
            else if (preview == null) Toast("Camera: " + n);
        }
        void ReopenCamera()
        {
            rec.InitCamera = null; usedCamera = null; usedCamera2 = null; rec.Send("release", null);
            if (preview == null) return;
            if (previewLabel != null) previewLabel.Text = "Switching camera...";
            EnsureCamera(() => { }, err => { if (previewLabel != null) previewLabel.Text = "Camera failed: " + err; });
        }

        // ---------------------------------------------------------- second camera
        // With two cameras connected, every video take also records the second one (takes\cam2\<same name>.mp4).
        // Lines marked {camera 2} in the script are read into it: the strip jumps to the other screen, under that
        // camera, and back afterwards. The times are saved beside the second file so the edit cuts to it there.
        // The second camera's picture is not on screen during a take, so a head cut off at its top edge is found only
        // in the edit (Dec 11, Gettysburg: every second-camera shot of the take). One still and Windows' face finder
        // say so when the camera opens and after each take.
        // ---- the check before every take. Every camera's view, not only the main one: one still each, Windows' face
        // finder, and the take does not start on a bad view until you have seen it (Dec 11: a whole take with the top of
        // the head cut off on the second camera, found only in the edit). A camera added later goes in the list in
        // CheckCamerasThen and gets the same check.
        Window camCheckWin; string camCheckPassed2;      // the second camera that has passed with your face in view, this session

        static string CamFault(string jpg, string faces, out Int32Rect box, out bool noFace)
        {
            box = Int32Rect.Empty; noFace = false;
            BitmapSource bmp;
            using (var fs = File.OpenRead(jpg)) bmp = BitmapDecoder.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            int W = bmp.PixelWidth, H = bmp.PixelHeight, area = 0;
            foreach (var f in faces.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int[] q;
                try { q = f.Split(',').Select(v => int.Parse(v.Trim(), CultureInfo.InvariantCulture)).ToArray(); } catch { continue; }
                if (q.Length == 4 && q[2] * q[3] > area) { area = q[2] * q[3]; box = new Int32Rect(q[0], q[1], q[2], q[3]); }
            }
            if (area == 0) { noFace = true; return "it cannot find your face. Sit where you will be for the take and look at this camera."; }
            // the face finder's box stops at the forehead: a box that starts at the top edge means the hair is out of the picture
            if ((double)box.Y / H < 0.06) return "the top of your head is cut off. Tilt this camera up, or sit lower.";
            if ((double)(box.Y + box.Height) / H > 0.97) return "your chin is cut off at the bottom. Tilt this camera down, or sit higher.";
            if ((double)box.X / W < 0.02 || (double)(box.X + box.Width) / W > 0.98) return "your face is cut off at the side. Turn this camera toward you.";
            double size = (double)box.Height / H;
            if (size < 0.12) return "you are too far away: your face is small in the picture. Move this camera closer.";
            if (size > 0.62) return "you are too close: your face fills the picture. Move this camera back.";
            int cx = Math.Max(0, box.X + box.Width / 4), cy = Math.Max(0, box.Y + box.Height * 3 / 10);
            int cw = Math.Min(Math.Max(1, box.Width / 2), W - cx), ch = Math.Min(Math.Max(1, box.Height * 45 / 100), H - cy);
            if (cw < 1 || ch < 1) return null;
            var px = new byte[cw * ch * 4];
            new FormatConvertedBitmap(bmp, PixelFormats.Bgr32, null, 0).CopyPixels(new Int32Rect(cx, cy, cw, ch), px, cw * 4, 0);
            double sum = 0;
            for (int i = 0; i < px.Length; i += 4) sum += 0.0722 * px[i] + 0.7152 * px[i + 1] + 0.2126 * px[i + 2];
            double lum = sum / (px.Length / 4) / 255.0;
            if (lum < 0.20) return "your face is too dark. Add light in front of you.";
            if (lum > 0.86) return "your face is too bright: it has burned out. Turn the light down, or away from you.";
            return null;
        }

        void CheckCamerasThen(Action go, double settle)
        {
            if (!cfg.CheckCams || cfg.Podcast) { go(); return; }
            var cams = new List<string[]> { new[] { "Main camera", "snap", "teleprompter_camcheck1.jpg" } };
            if (usedCamera2 != null) cams.Add(new[] { "Second camera", "snap2", "teleprompter_camcheck2.jpg" });
            Toast(cams.Count > 1 ? "Checking the cameras..." : "Checking the camera...");
            Action<int> step = null;
            step = k =>
            {
                if (state != State.Arming) return;
                if (k >= cams.Count) { Toast(""); go(); return; }
                string jpg = System.IO.Path.Combine(System.IO.Path.GetTempPath(), cams[k][2]);
                rec.Send(cams[k][1] + " " + jpg, r1 =>
                {
                    if (state != State.Arming) return;
                    if (!r1.StartsWith("ok")) { step(k + 1); return; }          // no still: the check itself never stops a take
                    rec.Send("face " + jpg, r2 =>
                    {
                        if (state != State.Arming) return;
                        string fault = null; Int32Rect box = Int32Rect.Empty; bool noFace = false, second = k > 0;
                        try { fault = CamFault(jpg, r2.StartsWith("ok face") ? r2.Substring(7).Trim() : "", out box, out noFace); } catch { fault = null; }
                        if (second && fault == null) camCheckPassed2 = usedCamera2;
                        // at the start of a take you face the main camera, and the second one may not find a turned face:
                        // once it has passed with your face in view, a missing face there does not stop the next takes
                        if (second && noFace && camCheckPassed2 != null && camCheckPassed2 == usedCamera2) fault = null;
                        if (fault == null) { step(k + 1); return; }
                        ShowCamFault(cams[k][0], fault, jpg, box, () => step(k), () => { if (second) camCheckPassed2 = usedCamera2; step(k + 1); });
                    });
                });
            };
            if (settle <= 0) { step(0); return; }
            var st = new DispatcherTimer { Interval = TimeSpan.FromSeconds(settle) };     // a camera just opened: let its exposure settle
            st.Tick += (s0, e0) => { st.Stop(); step(0); };
            st.Start();
        }

        void ShowCamFault(string cam, string fault, string jpg, Int32Rect box, Action again, Action anyway)
        {
            if (camCheckWin != null) { var old = camCheckWin; camCheckWin = null; old.Tag = "x"; old.Close(); }
            Toast("");
            var bi = new BitmapImage(); bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = new MemoryStream(File.ReadAllBytes(jpg)); bi.EndInit();
            var pic = new Grid { Width = bi.PixelWidth, Height = bi.PixelHeight };
            pic.Children.Add(new Image { Source = bi, Stretch = Stretch.Fill });
            var cv = new Canvas();
            if (!box.IsEmpty)
            {
                var rr = new Rectangle { Width = box.Width, Height = box.Height, Stroke = Coral, StrokeThickness = Math.Max(3, bi.PixelWidth / 250) };
                Canvas.SetLeft(rr, box.X); Canvas.SetTop(rr, box.Y); cv.Children.Add(rr);
            }
            pic.Children.Add(cv);
            var uiF = new FontFamily("Segoe UI");
            var msg = new TextBlock { Text = cam + ": " + fault, FontFamily = new FontFamily("Segoe UI Semibold"), FontSize = 18, Foreground = Future, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 12, 14, 4) };
            var sub = new TextBlock { Text = "The take has not started. Fix it and press Check again, or record it as it is.", FontFamily = uiF, FontSize = 13.5, Foreground = Dim,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 0, 14, 10) };
            Func<string, Button> btn = t => new Button { Content = t, FontFamily = uiF, FontSize = 14.5, Padding = new Thickness(16, 7, 16, 7), Margin = new Thickness(0, 0, 10, 0) };
            Button bAgain = btn("Check again"), bAny = btn("Record anyway"), bCancel = btn("Cancel the take");
            bAgain.IsDefault = true; bCancel.IsCancel = true;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 14, 14) };
            row.Children.Add(bAgain); row.Children.Add(bAny); row.Children.Add(bCancel);
            var dock = new DockPanel();
            DockPanel.SetDock(row, Dock.Bottom); DockPanel.SetDock(sub, Dock.Bottom); DockPanel.SetDock(msg, Dock.Bottom);
            dock.Children.Add(row); dock.Children.Add(sub); dock.Children.Add(msg);
            dock.Children.Add(new Viewbox { Child = pic, Stretch = Stretch.Uniform, Margin = new Thickness(10, 10, 10, 0) });
            var win = new Window { Title = "Check the cameras", Width = 780, Height = 640, Topmost = true, ShowInTaskbar = false, Content = dock,
                Background = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x14)), WindowStartupLocation = WindowStartupLocation.CenterScreen };
            bAgain.Click += (s0, e0) => { win.Tag = "x"; win.Close(); Toast("Checking again..."); again(); };
            bAny.Click += (s0, e0) => { win.Tag = "x"; win.Close(); anyway(); };
            bCancel.Click += (s0, e0) => win.Close();
            win.Closed += (s0, e0) =>
            {
                if (camCheckWin == win) camCheckWin = null;
                if ((win.Tag as string) != "x" && state == State.Arming) { state = State.Idle; take = null; Toast("Take cancelled. Nothing was recorded."); }
            };
            camCheckWin = win; win.Show(); win.Activate();
        }

        void CheckCam2Framing()
        {
            if (usedCamera2 == null || state != State.Idle || cfg.Podcast) return;
            string jpg2 = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_cam2check.jpg");
            rec.Send("snap2 " + jpg2, r1 =>
            {
                if (!r1.StartsWith("ok")) return;
                rec.Send("face " + jpg2, r2 =>
                {
                    if (!r2.StartsWith("ok face")) return;
                    try
                    {
                        int h2;
                        using (var fs = File.OpenRead(jpg2)) h2 = BitmapDecoder.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0].PixelHeight;
                        int top = -1, area = 0;
                        foreach (var f in r2.Substring(7).Trim().Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var p = f.Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                            if (p.Length == 4 && p[2] * p[3] > area) { area = p[2] * p[3]; top = p[1]; }
                        }
                        if (top >= 0 && h2 > 0 && (double)top / h2 < 0.06)
                            Toast("Second camera: your head is cut off at the top of its picture. Tilt the laptop screen back or sit lower. To see it: menu, Picture, Choose the camera and check the framing.", 14);
                    }
                    catch { }
                });
            });
        }

        void SetCamera2(string n)
        {
            cfg.Camera2 = n; cam2Warned = null; SaveSoon();
            ReopenCamera();
            if (preview == null && state == State.Idle && !cfg.Podcast) TogglePreview();
            else if (preview == null) Toast(n.Length == 0 ? "Second camera off" : "Second camera: " + n);
        }

        void FillCamera2Menu(MenuItem menu)
        {
            menu.Items.Clear();
            menu.Items.Add(new MenuItem { Header = "(looking...)", IsEnabled = false });
            WithCameras(on =>
            {
                menu.Items.Clear();
                var off = new MenuItem { Header = "Off: record one camera", IsCheckable = true, IsChecked = cfg.Camera2.Length == 0 };
                off.Click += (s, e) => SetCamera2("");
                menu.Items.Add(off);
                var others = on.Where(x => x != cfg.Camera).ToList();
                foreach (string name in others)
                {
                    string n = name;
                    var mi = new MenuItem { Header = n, IsCheckable = true, IsChecked = n == cfg.Camera2 };
                    mi.Click += (s, e) => SetCamera2(n);
                    menu.Items.Add(mi);
                }
                if (cfg.Camera2.Length > 0 && !on.Contains(cfg.Camera2))
                    menu.Items.Add(new MenuItem { Header = cfg.Camera2 + "   (not connected: plug it in)", IsEnabled = false, IsCheckable = true, IsChecked = true });
                if (others.Count == 0) menu.Items.Add(new MenuItem { Header = "Only one camera is connected. Plug in another and it appears here.", IsEnabled = false });
                menu.Items.Add(new Separator());
                var lines = new MenuItem { Header = "Pick the script lines for the second camera..." };
                lines.Click += (s, e) => MarkCam2Lines();
                menu.Items.Add(lines);
                var place = new MenuItem { Header = placing2 ? "Save the strip's place under the second camera" : "Place the strip under the second camera..." };
                place.Click += (s, e) => PlaceStrip2();
                menu.Items.Add(place);
            });
        }

        // the strip's jump to the other screen
        bool onCam2, hopped, placing2; RECT hopHome;
        System.Windows.Forms.Screen OtherScreen()
        {
            var home = hopped ? System.Windows.Forms.Screen.FromRectangle(new System.Drawing.Rectangle(hopHome.L, hopHome.T, hopHome.R - hopHome.L, hopHome.B - hopHome.T)) : MyScreen();
            return System.Windows.Forms.Screen.AllScreens.FirstOrDefault(sc => sc.DeviceName != home.DeviceName);
        }
        System.Drawing.Rectangle Strip2Rect(System.Windows.Forms.Screen other)
        {
            var b = other.Bounds;
            if (cfg.Strip2 != null && cfg.Strip2.Length == 4 && b.Contains((int)cfg.Strip2[0] + 20, (int)cfg.Strip2[1] + 5))
                return new System.Drawing.Rectangle((int)cfg.Strip2[0], (int)cfg.Strip2[1], (int)cfg.Strip2[2], (int)cfg.Strip2[3]);
            // default: top of that screen, centred (a laptop's camera sits above the middle of its screen)
            int w = (int)(b.Width * 0.62), h = Math.Max(150, (int)(b.Height * 0.27));
            return new System.Drawing.Rectangle(b.X + (b.Width - w) / 2, b.Y, w, h);
        }

        void UpdateHop()
        {
            if (hwnd == IntPtr.Zero) return;
            bool want = false;
            if (!cfg.Podcast && words.Count > 0 && (state == State.Countdown || state == State.Running || state == State.Paused || state == State.Ending))
                want = state == State.Ending ? onCam2 : words[Math.Min(words.Count - 1, (int)Math.Floor(pos + 0.35))].Cam2;
            if (want != onCam2)
            {
                onCam2 = want;
                if (take != null && take.Recording)
                {
                    double at = (DateTime.Now - take.RecStart).TotalSeconds;
                    if (want) take.Cam2Spans.Add(new[] { at, -1.0 });
                    else if (take.Cam2Spans.Count > 0 && take.Cam2Spans[take.Cam2Spans.Count - 1][1] < 0) take.Cam2Spans[take.Cam2Spans.Count - 1][1] = at;
                }
            }
            bool there = onCam2 || placing2;
            if (there == hopped) return;
            if (there)
            {
                var other = OtherScreen();
                if (other == null) return;       // one screen: the strip stays, the words still say (camera 2)
                hopHome = PxRect();
                var r = Strip2Rect(other);
                hopped = true;
                SetWindowPos(hwnd, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE);
            }
            else
            {
                hopped = false;
                SetWindowPos(hwnd, IntPtr.Zero, hopHome.L, hopHome.T, hopHome.R - hopHome.L, hopHome.B - hopHome.T, SWP_NOZORDER | SWP_NOACTIVATE);
            }
            layoutDirty = true; shownY = double.NaN;
            KeepStripOnTop();
        }

        void PlaceStrip2()
        {
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            if (!placing2)
            {
                if (OtherScreen() == null) { Toast("There is only one screen. The strip jumps to a second screen when one is connected.", 8); return; }
                placing2 = true; UpdateHop();
                Toast("Drag the strip under the second camera and size it. Then open the menu: Picture > Second camera > Save the strip's place.", 30);
            }
            else
            {
                var r = PxRect(); cfg.Strip2 = new double[] { r.L, r.T, r.R - r.L, r.B - r.T };
                placing2 = false; UpdateHop(); SaveSoon();
                Toast("Saved. The strip jumps there for the second camera's lines.", 6);
            }
        }

        static readonly Regex CamMark = new Regex(@"\{\s*cam(era)?\s*(1|2|one|two)\s*\}[ \t]*", RegexOptions.IgnoreCase);

        // Tick the lines to read into the second camera. A tick writes {camera 2} at the start of that line in the script.
        void MarkCam2Lines()
        {
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            if (string.IsNullOrEmpty(scriptPath) || !File.Exists(scriptPath)) { Toast("Open a script first: menu, Script, Open", 6); return; }
            string original = File.ReadAllText(scriptPath);
            string nl = original.Contains("\r\n") ? "\r\n" : "\n";
            string[] lines = original.Replace("\r\n", "\n").Split('\n');
            var uiF = new FontFamily("Segoe UI");
            var w = new Window { Title = "Lines for the second camera", Width = 760, Height = 640, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Topmost = true, Background = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x16)), FontFamily = uiF };
            var dp = new DockPanel { Margin = new Thickness(16, 12, 16, 12) };
            var head = new TextBlock { Foreground = Future, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
                Text = "Tick the lines you will say into the second camera. When the reading gets there, the strip jumps to the other screen, under that camera, " +
                       "and the edit cuts to it for those lines. Each paragraph of the script is one line here." };
            DockPanel.SetDock(head, Dock.Top); dp.Children.Add(head);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            var save = new Button { Content = "Save", Padding = new Thickness(18, 5, 18, 5), Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "Cancel", Padding = new Thickness(14, 5, 14, 5), IsCancel = true };
            var count = new TextBlock { Foreground = Current, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            buttons.Children.Add(count); buttons.Children.Add(save); buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Bottom); dp.Children.Add(buttons);
            var list = new StackPanel();
            var boxes = new List<CheckBox>(); var idx = new List<int>();
            Action recount = () =>
            {
                int n = boxes.Count(b => b.IsChecked == true);
                count.Text = n == 0 ? "No lines for the second camera" : n + (n == 1 ? " line" : " lines") + " for the second camera";
            };
            for (int i = 0; i < lines.Length; i++)
            {
                string shown = CamMark.Replace(lines[i], "").Trim();
                if (shown.Length == 0) continue;
                var cb = new CheckBox { Margin = new Thickness(0, 5, 0, 5), IsChecked = Regex.IsMatch(lines[i], @"^\s*\{\s*cam(era)?\s*(2|two)\s*\}", RegexOptions.IgnoreCase),
                    Content = new TextBlock { Text = shown, TextWrapping = TextWrapping.Wrap, Foreground = Future, FontSize = 14.5, Margin = new Thickness(6, 0, 0, 0) } };
                cb.Checked += (s, e) => recount(); cb.Unchecked += (s, e) => recount();
                boxes.Add(cb); idx.Add(i); list.Children.Add(cb);
            }
            recount();
            dp.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            w.Content = dp;
            var before = boxes.Select(b => b.IsChecked == true).ToList();
            save.Click += (s, e) =>
            {
                bool changed = false;
                for (int k = 0; k < boxes.Count; k++)
                {
                    bool on = boxes[k].IsChecked == true;
                    if (on == before[k]) continue;
                    changed = true;
                    lines[idx[k]] = (on ? "{camera 2} " : "") + CamMark.Replace(lines[idx[k]], "").TrimStart();
                }
                if (changed)
                {
                    BackupScript(scriptPath);
                    File.WriteAllText(scriptPath, string.Join(nl, lines), new UTF8Encoding(false));
                    double at = pos;
                    LoadScriptFile(scriptPath, at);
                    int n = boxes.Count(b => b.IsChecked == true);
                    if (n > 0 && cfg.Camera2.Length == 0) Toast("Saved. Now pick the second camera: menu, Picture, Second camera.", 10);
                    else if (n > 0 && OtherScreen() == null) Toast("Saved. With one screen the strip stays put: the words show (camera 2) where to turn.", 10);
                    else Toast(n == 0 ? "Saved: no lines for the second camera" : "Saved: " + n + (n == 1 ? " line" : " lines") + " for the second camera", 6);
                }
                w.Close();
            };
            w.ShowDialog();
        }

        // Beside the second camera's file: which camera it was and when the reading was aimed at it.
        void WriteCam2Info(Take t, double length)
        {
            try
            {
                if (t.Cam2 == null || t.File == null) return;
                foreach (var sp in t.Cam2Spans) if (sp[1] < 0) sp[1] = length;
                string dir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(t.File), "cam2");
                if (!File.Exists(System.IO.Path.Combine(dir, System.IO.Path.GetFileName(t.File)))) return;
                string spans = string.Join(", ", t.Cam2Spans.Select(sp => "[" + sp[0].ToString("0.00", CultureInfo.InvariantCulture) + ", " + sp[1].ToString("0.00", CultureInfo.InvariantCulture) + "]"));
                File.WriteAllText(System.IO.Path.Combine(dir, System.IO.Path.GetFileNameWithoutExtension(t.File) + ".json"),
                    "{\"camera\": \"" + t.Cam2.Replace("\\", "/").Replace("\"", "'") + "\", \"spans\": [" + spans + "]}\n", new UTF8Encoding(false));
            }
            catch { }
        }

        void FillCameraMenu(MenuItem camMenu)
        {
            camMenu.Items.Clear();
            camMenu.Items.Add(new MenuItem { Header = "(looking...)", IsEnabled = false });
            WithCameras(on =>
            {
                camMenu.Items.Clear();
                if (on.Count == 0) camMenu.Items.Add(new MenuItem { Header = "No camera is connected", IsEnabled = false });
                foreach (string name in on)
                {
                    string n = name;
                    var mi = new MenuItem { Header = n, IsCheckable = true, IsChecked = n == cfg.Camera };
                    mi.Click += (s, e) => SetCamera(n);
                    camMenu.Items.Add(mi);
                }
                foreach (string name in MissingCameras(on))
                    camMenu.Items.Add(new MenuItem { Header = name + "   (not connected: plug it in)", IsEnabled = false });
                camMenu.Items.Add(new Separator());
                foreach (string q in new[] { "1080", "720" })
                {
                    string qq = q;
                    var mi = new MenuItem { Header = q + "p", IsCheckable = true, IsChecked = cfg.Quality == q };
                    mi.Click += (s, e) => { cfg.Quality = qq; SaveSoon(); ReopenCamera(); };
                    camMenu.Items.Add(mi);
                }
            });
        }

        void ApplyBackground()
        {
            byte a = (byte)Math.Round(255 * Math.Max(0.3, Math.Min(1, cfg.BackOpacity)));
            root.Background = new SolidColorBrush(Color.FromArgb(a, 0x10, 0x14, 0x16));
        }

        void ApplyFont()
        {
            text.FontSize = cfg.FontSize;
            text.LineHeight = Math.Round(cfg.FontSize * 1.22);
            text.TextAlignment = cfg.Center ? TextAlignment.Center : TextAlignment.Left;
            if (focusCur != null) { focusCur.FontSize = cfg.FontSize * 1.1; focusNext.FontSize = cfg.FontSize * 0.7; focusShown = -2; }
            markL.Width = 10;
            layoutDirty = true;
        }

        void SetFont(double size)
        {
            cfg.FontSize = Math.Max(20, Math.Min(140, size));
            ApplyFont(); Toast("Text " + (int)cfg.FontSize + " px"); SaveSoon();
        }

        // ---------------------------------------------------------- window placement
        // Placement is done in real screen pixels through Win32 (the process is per-monitor DPI aware), because
        // WPF units shift when the laptop screen is at 150% and the external monitor at 100%.
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
        const uint SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOSIZE = 0x1;
        System.Drawing.Rectangle startRect;

        void PlaceWindow()
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            bool onScreen = false;
            if (!double.IsNaN(cfg.Left))
                foreach (var s in screens)
                    if (s.Bounds.Contains((int)cfg.Left + 20, (int)cfg.Top + 5)) onScreen = true;
            if (onScreen) { startRect = new System.Drawing.Rectangle((int)cfg.Left, (int)cfg.Top, (int)cfg.Width, (int)cfg.Height); return; }
            // default: top of the biggest screen, centred 42% across (where the webcam sits)
            var big = screens.OrderByDescending(s => (long)s.Bounds.Width * s.Bounds.Height).First();
            int w = (int)(big.Bounds.Width * 0.30), h = (int)(big.Bounds.Height * 0.2);   // about 5 to 7 words a line
            startRect = new System.Drawing.Rectangle((int)(big.Bounds.X + big.Bounds.Width * 0.42 - w / 2.0), big.Bounds.Y, w, h);
        }

        RECT PxRect() { RECT r; GetWindowRect(hwnd, out r); return r; }
        System.Windows.Forms.Screen MyScreen() { return System.Windows.Forms.Screen.FromHandle(hwnd); }

        DispatcherTimer saveTimer;
        void SaveSoon()
        {
            if (saveTimer == null)
            {
                saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                saveTimer.Tick += (s, e) => { saveTimer.Stop(); SaveSettings(); };
            }
            saveTimer.Stop(); saveTimer.Start();
        }

        void SaveSettings()
        {
            if (WindowState == WindowState.Normal && hwnd != IntPtr.Zero)
            { var r = hopped ? hopHome : PxRect(); cfg.Left = r.L; cfg.Top = r.T; cfg.Width = r.R - r.L; cfg.Height = r.B - r.T; }
            cfg.LastScript = scriptPath; cfg.LastPos = pos;
            cfg.Save(appDir);
        }

        // ---------------------------------------------------------- native hooks
        IntPtr hwnd;
        void HookWindow()
        {
            hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd).AddHook(WndProc);
            SetWindowPos(hwnd, IntPtr.Zero, startRect.X, startRect.Y, startRect.Width, startRect.Height, SWP_NOZORDER | SWP_NOACTIVATE);
            uint nr = MOD_NOREPEAT;
            var failed = new List<string>();
            if (!RegisterHotKey(hwnd, HK_START, nr, 0x77)) failed.Add("F8");
            if (!RegisterHotKey(hwnd, HK_RESTART, nr, 0x78)) failed.Add("F9");
            if (!RegisterHotKey(hwnd, HK_STOP, nr, 0x79)) failed.Add("F10");
            if (!RegisterHotKey(hwnd, HK_MARK, nr, 0x76)) failed.Add("F7");
            if (!RegisterHotKey(hwnd, HK_FASTER, MOD_CTRL | nr, 0x26)) failed.Add("Ctrl+Up");
            if (!RegisterHotKey(hwnd, HK_SLOWER, MOD_CTRL | nr, 0x28)) failed.Add("Ctrl+Down");
            if (!RegisterHotKey(hwnd, HK_CLICK, nr, 0x7A)) failed.Add("F11");
            // Ctrl+Alt letters: work on laptops whose F keys are volume/brightness unless Fn is held
            if (!RegisterHotKey(hwnd, HK_CA_REC, MOD_CTRL | MOD_ALT | nr, 0x52)) failed.Add("Ctrl+Alt+R");
            if (!RegisterHotKey(hwnd, HK_CA_STOP, MOD_CTRL | MOD_ALT | nr, 0x53)) failed.Add("Ctrl+Alt+S");
            if (!RegisterHotKey(hwnd, HK_CA_NEW, MOD_CTRL | MOD_ALT | nr, 0x4E)) failed.Add("Ctrl+Alt+N");
            if (!RegisterHotKey(hwnd, HK_CA_MARK, MOD_CTRL | MOD_ALT | nr, 0x4D)) failed.Add("Ctrl+Alt+M");
            if (failed.Count > 0) Toast("Another app owns " + string.Join(", ", failed) + "; use them with the strip focused");
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled)
        {
            if (msg == 0x0312)   // WM_HOTKEY
            {
                switch (wp.ToInt32())
                {
                    case HK_START: StartPause(); break;
                    case HK_RESTART: Restart(); break;
                    case HK_STOP: StopTake(); break;
                    case HK_MARK: Mark(); break;
                    case HK_FASTER: Speed(+5); break;
                    case HK_SLOWER: Speed(-5); break;
                    case HK_CLICK: ToggleClickThrough(); break;
                    case HK_CA_REC: StartPause(); break;
                    case HK_CA_STOP: StopTake(); break;
                    case HK_CA_NEW: Restart(); break;
                    case HK_CA_MARK: Mark(); break;
                }
                handled = true;
            }
            else if (msg == 0x0232) { SaveSoon(); FollowBlackout(); }   // WM_EXITSIZEMOVE (follow the strip to another screen)
            else if (msg == 0x8001)                    // WM_APP+1: remote key
            {
                HandleKey(KeyInterop.KeyFromVirtualKey(wp.ToInt32()), lp != IntPtr.Zero);
                handled = true;
            }
            return IntPtr.Zero;
        }

        // Make the strip one text line taller or shorter. It grows downward, so the reading line stays under the lens.
        void StripLines(int delta)
        {
            double step = text.LineHeight > 0 ? text.LineHeight : cfg.FontSize * 1.22;
            double max = SystemParameters.VirtualScreenHeight;
            double h = Math.Max(MinHeight, Math.Min(max, ActualHeight + delta * step));
            if (Math.Abs(h - ActualHeight) < 1) { Toast(delta > 0 ? "The strip is as tall as it goes" : "The strip is as short as it goes"); return; }
            Height = h; layoutDirty = true; SaveSoon();
            Toast((delta > 0 ? "Taller" : "Shorter") + " strip (Ctrl+Down / Ctrl+Up)");
        }

        void ToggleClickThrough()
        {
            clickThrough = !clickThrough;
            int ex = GetWindowLong(hwnd, -20);
            ex = clickThrough ? (ex | 0x20 | 0x80000) : (ex & ~0x20);
            SetWindowLong(hwnd, -20, ex);
            Toast(clickThrough ? "Click-through ON (F11 to turn off)" : "Click-through off");
        }

        // ---------------------------------------------------------- script loading
        void LoadScriptFile(string path, double atPos)
        {
            try
            {
                string t = File.ReadAllText(path);
                LoadText(t, path);
                pos = Math.Max(0, Math.Min(atPos, words.Count));
                shownY = double.NaN;
                Toast("Loaded " + System.IO.Path.GetFileName(path) + ": " + words.Count + " words, about " +
                      FormatTime(words.Count * 60.0 / Math.Max(60, cfg.Wpm)) + " at " + cfg.Wpm + " wpm");
                SaveSoon();
            }
            catch (Exception ex) { Toast("Could not open: " + ex.Message); }
        }

        void LoadText(string t, string path)
        {
            if (state != State.Idle) StopTake();
            words = ScriptParser.Parse(t);
            scriptPath = path;
            pos = 0; shownY = double.NaN; shownCur = -2;
            takeCount = 0;
            BuildPhrases();
            BuildInlines();
        }

        // Scrolling text: words wrap to the strip width. Focus mode: one short phrase per line in a narrow column,
        // every line starting at the same spot under the lens, gliding up a line at a time.
        void BuildInlines()
        {
            runs.Clear();
            text.Inlines.Clear();
            var phraseEnd = new HashSet<int>(phrases.Select(ph => ph[1]));
            for (int i = 0; i < words.Count; i++)
            {
                if (words[i].PauseBefore)
                    text.Inlines.Add(new Run("‖ ") { Foreground = Coral });
                if (words[i].Cue != null)
                {
                    text.Inlines.Add(new Run("(" + words[i].Cue + ")" + (cfg.Focus ? "" : " ")) { Foreground = Coral, FontStyle = FontStyles.Italic,
                        FontWeight = FontWeights.SemiBold, FontSize = cfg.FontSize * (cfg.Focus ? 0.45 : 0.55), BaselineAlignment = BaselineAlignment.Center });
                    // focus mode: the note gets its own small line above the phrase. Beside the words it made the line
                    // wider than the strip and the last words were cut off.
                    if (cfg.Focus) text.Inlines.Add(new LineBreak());
                }
                var r = new Run(words[i].Text + " ");
                runs.Add(r); text.Inlines.Add(r);
                if (i == words.Count - 1) continue;
                if (words[i].ParaEnd)
                {
                    text.Inlines.Add(new LineBreak());
                    text.Inlines.Add(new Run(" ") { FontSize = cfg.FontSize * 0.3 });
                    text.Inlines.Add(new LineBreak());
                }
                else if (cfg.Focus && phraseEnd.Contains(i)) text.Inlines.Add(new LineBreak());
            }
            text.TextWrapping = cfg.Focus ? TextWrapping.NoWrap : TextWrapping.Wrap;
            shownY = double.NaN; shownCur = -2;
            layoutDirty = true;
        }

        void OpenScript()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Scripts (*.txt;*.md)|*.txt;*.md|All files|*.*", Title = "Open script" };
            if (!string.IsNullOrEmpty(scriptPath)) dlg.InitialDirectory = System.IO.Path.GetDirectoryName(scriptPath);
            if (dlg.ShowDialog(this) == true) LoadScriptFile(dlg.FileName, 0);
        }

        void PasteScript()
        {
            string t = Clipboard.ContainsText() ? Clipboard.GetText() : "";
            if (t.Trim().Length == 0) { Toast("Clipboard has no text"); return; }
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Teleprompter");
            Directory.CreateDirectory(dir);
            string p = System.IO.Path.Combine(dir, "pasted_" + DateTime.Now.ToString("yyyy-MM-dd_HHmm") + ".txt");
            File.WriteAllText(p, t, new UTF8Encoding(false));
            LoadScriptFile(p, 0);
        }

        void EditScript()
        {
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            string original = !string.IsNullOrEmpty(scriptPath) && File.Exists(scriptPath) ? File.ReadAllText(scriptPath) : "";
            var w = new Window { Title = "Edit script" + (scriptPath.Length > 0 ? ": " + scriptPath : ""), Width = 820, Height = 640,
                Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Topmost = true };
            var dp = new DockPanel { Margin = new Thickness(10) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            var save = new Button { Content = "Save and use", Padding = new Thickness(14, 4, 14, 4), IsDefault = false, Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "Cancel", Padding = new Thickness(14, 4, 14, 4), IsCancel = true };
            buttons.Children.Add(save); buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Bottom); dp.Children.Add(buttons);
            var box = new TextBox { Text = original, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Segoe UI"),
                FontSize = 15, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            dp.Children.Add(box);
            w.Content = dp;
            save.Click += (s, e) =>
            {
                string p = scriptPath;
                if (string.IsNullOrEmpty(p))
                {
                    string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Teleprompter");
                    Directory.CreateDirectory(dir);
                    p = System.IO.Path.Combine(dir, "script_" + DateTime.Now.ToString("yyyy-MM-dd_HHmm") + ".txt");
                }
                else BackupScript(p);
                File.WriteAllText(p, box.Text, new UTF8Encoding(false));
                double ratio = words.Count > 0 ? pos / words.Count : 0;
                LoadScriptFile(p, 0);
                pos = Math.Round(ratio * words.Count);
                w.Close();
            };
            w.ShowDialog();
        }

        static void BackupScript(string p)
        {
            try
            {
                string dir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(p), "_script_backups");
                Directory.CreateDirectory(dir);
                File.Copy(p, System.IO.Path.Combine(dir, System.IO.Path.GetFileNameWithoutExtension(p) + "_" +
                    DateTime.Now.ToString("yyyyMMdd_HHmmss") + System.IO.Path.GetExtension(p)));
            }
            catch { }
        }

        // ---------------------------------------------------------- layout of words
        void MeasureWords()
        {
            layoutDirty = false;
            double w = Math.Max(100, textArea.ActualWidth - 44);
            double left = 22;
            if (cfg.Focus)
            {   // narrow column as wide as the longest phrase, centred under the lens, lines left-aligned
                text.Width = double.NaN;
                text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                w = Math.Min(w, Math.Ceiling(text.DesiredSize.Width) + 4);
                left = Math.Max(4, (textArea.ActualWidth - w) / 2);
            }
            text.Width = w;
            Canvas.SetLeft(text, left);
            text.Measure(new Size(w, double.PositiveInfinity));
            text.Arrange(new Rect(0, 0, w, text.DesiredSize.Height));
            text.UpdateLayout();
            int n = runs.Count;
            top = new double[n]; lineFirst = new int[n]; lineNext = new int[n];
            lineH = text.LineHeight > 0 ? text.LineHeight : cfg.FontSize * 1.22;
            for (int i = 0; i < n; i++)
            {
                Rect r = runs[i].ContentStart.GetCharacterRect(LogicalDirection.Forward);
                top[i] = r.Top;
            }
            int first = 0;
            for (int i = 0; i < n; i++)
            {
                if (i > 0 && Math.Abs(top[i] - top[i - 1]) > 1) first = i;
                lineFirst[i] = first;
            }
            int next = n;
            for (int i = n - 1; i >= 0; i--)
            {
                lineNext[i] = next;
                if (lineFirst[i] == i) next = i;
            }
            shownY = double.NaN; shownCur = -2;
            double rl = ReadingY();
            markL.Margin = new Thickness(4, rl + lineH / 2 - 7, 0, 0);
            markR.Margin = new Thickness(0, rl + lineH / 2 - 7, 4, 0);
            // fade: lines above the reading line dim out toward the top edge, slight fade at the bottom
            double h = Math.Max(1, textArea.ActualHeight);
            var g = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(0, h) };
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0x30, 0, 0, 0), 0));
            g.GradientStops.Add(new GradientStop(Colors.Black, Math.Min(0.9, rl / h)));
            g.GradientStops.Add(new GradientStop(Colors.Black, 0.82));
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0x50, 0, 0, 0), 1));
            textCanvas.OpacityMask = g;
        }

        double ReadingY() { return 10 + cfg.ReadingLine * lineH - lineH * 0.15; }

        double YFor(double p)
        {
            int n = runs.Count;
            if (n == 0 || top == null) return 0;
            if (p >= n) { int last = n - 1; return top[lineFirst[last]] + lineH; }
            int i = (int)Math.Floor(Math.Max(0, p));
            int a = lineFirst[i], b = lineNext[i];
            double ya = top[a];
            double yb = b < n ? top[b] : ya + lineH;
            // in voice/manual mode the line holding the next word sits on the reading line;
            // in speed mode we glide through the line as its words are read
            if (cfg.Mode != "speed" || state != State.Running) return ya;
            double t = (p - a) / Math.Max(1, b - a);
            return ya + t * (yb - ya);
        }

        // ---------------------------------------------------------- main loop
        void Tick(object sender, EventArgs e)
        {
            double now = clock.Elapsed.TotalSeconds;
            double dt = lastTick > 0 ? Math.Min(0.1, now - lastTick) : 0.016;
            lastTick = now;

            if (layoutDirty && textArea.ActualWidth > 0) MeasureWords();
            if (hwnd != IntPtr.Zero && BlackoutWanted() != blackoutOn) ApplyBlackout();
            if (wf != null) { bool hear = state != State.Idle; if (wf.Listening != hear) wf.Listen(hear); }   // mic only during takes

            switch (state)
            {
                case State.Countdown:
                    {
                        double left = countdownEnd - now;
                        if (left <= 0) { ShowCountdown(null); state = State.Running; textStart = now; pausedTotal = 0; ResyncVoice();
                            if (take != null && take.Recording) take.TextStartsAt = (DateTime.Now - take.RecStart).TotalSeconds; }
                        else ShowCountdown(((int)Math.Ceiling(left)).ToString());
                        break;
                    }
                case State.Running:
                    if (cfg.Mode == "speed" && words.Count > 0)
                    {
                        int i = Math.Min(words.Count - 1, (int)pos);
                        var w = words[i];
                        double weight = 1 + (w.ParaEnd ? 1.2 : w.SentenceEnd ? 0.7 : w.Comma ? 0.3 : 0) + Math.Max(0, w.Norm.Length - 7) * 0.06
                            + (i + 1 < words.Count && words[i + 1].PauseBefore ? 1.5 : 0)
                            + (i + 1 < words.Count && words[i + 1].Cam2 != w.Cam2 ? 3 : 0);   // a beat to turn to the other camera
                        pos += dt * cfg.Wpm / 60.0 / weight;
                    }
                    else if (cfg.Mode == "voice" && words.Count > 0)
                    {
                        pos = predictor.Shown(now);
                        if (predictor.Heard >= words.Count) pos = words.Count;
                    }
                    if (pos >= words.Count && words.Count > 0) { pos = words.Count; BeginEnding(); }
                    break;
                case State.Ending:
                    if (now >= endingUntil) { ShowCountdown(null); FinishTake(); }
                    else if (endingUntil < 1e9)
                    {   // keep looking at the lens for a beat: the edit holds on you for a second after the last word
                        countdown.FontSize = Math.Max(28, Math.Min(textArea.ActualHeight * 0.3, 60));
                        countdown.Text = "hold • " + (int)Math.Ceiling(endingUntil - now);
                        countdown.Visibility = Visibility.Visible; ((Border)countdown.Tag).Visibility = Visibility.Visible;
                    }
                    break;
            }

            UpdateHop();

            // scroll (or, in focus mode, show the phrase holding the current word)
            if (runs.Count > 0 && top != null)
            {
                double target = YFor(pos);
                if (double.IsNaN(shownY)) shownY = target;
                double k = cfg.Mode == "speed" && state == State.Running ? 1 : 1 - Math.Exp(-dt * (cfg.Focus ? 6 : 9));
                shownY += (target - shownY) * k;
                Canvas.SetTop(text, ReadingY() - shownY);
                int cur = (int)Math.Floor(pos);
                if (cur != shownCur) Highlight(cur);
            }

            micDot.Opacity = cfg.Mode == "voice" && VoiceOn() ? 0.25 + 0.75 * micLevel : 0.12;
            micLevel *= 0.85;

            if (now - lastStatus > 0.15) { lastStatus = now; UpdateStatus(now); }
        }

        // ---------------------------------------------------------- focus mode
        TextBlock focusCur, focusNext; StackPanel focusBox;
        List<int[]> phrases = new List<int[]>();
        int focusShown = -2; State focusState;
        static readonly HashSet<string> Weak = new HashSet<string> { "a", "an", "the", "to", "of", "in", "on", "and", "or", "but", "with",
            "my", "our", "his", "her", "their", "that", "for", "at", "by", "from", "if", "when", "so", "he", "we", "i", "was", "is" };

        void BuildPhrases()
        {
            phrases.Clear();
            int max = Math.Max(8, cfg.FocusChars), start = 0, len = 0;
            for (int i = 0; i < words.Count; i++)
            {
                len += words[i].Text.Length + (i > start ? 1 : 0);
                string t = words[i].Text.TrimEnd('"', '”', '’', ')');
                bool punct = t.EndsWith(",") || t.EndsWith(".") || t.EndsWith(";") || t.EndsWith(":") || t.EndsWith("?") || t.EndsWith("!") || words[i].ParaEnd;
                bool last = i == words.Count - 1;
                bool full = !last && len + 1 + words[i + 1].Text.Length > max;
                bool nextHasCue = !last && (words[i + 1].Cue != null || words[i + 1].PauseBefore);
                if (last || punct || full || nextHasCue)
                {
                    int end = i;
                    // do not end a phrase on a small word ("the", "a", "to"): carry it to the next phrase
                    if (full && !punct && end > start && Weak.Contains(words[end].Norm)) end--;
                    phrases.Add(new[] { start, end });
                    start = end + 1; i = end;
                    len = 0;
                }
            }
            focusShown = -2;
        }

        void ApplyFocusMode()
        {
            textCanvas.Visibility = Visibility.Visible;
            markL.Visibility = markR.Visibility = Visibility.Visible;
            focusBox.Visibility = Visibility.Collapsed;
            if (words.Count > 0) BuildInlines();
            focusCur.FontSize = cfg.FontSize * 1.1;
            focusNext.FontSize = cfg.FontSize * 0.7;
            focusShown = -2;
        }

        void ToggleFocus()
        {
            cfg.Focus = !cfg.Focus; ApplyFocusMode(); SaveSoon();
            Toast(cfg.Focus ? "Focus mode: one phrase at a time under the lens (F to switch back)" : "Scrolling text");
        }

        void UpdateFocus(int cur)
        {
            if (phrases.Count == 0) { focusCur.Text = ""; focusNext.Text = ""; return; }
            cur = Math.Max(0, Math.Min(words.Count - 1, cur));
            if (cur == focusShown && state == focusState) return;
            focusShown = cur; focusState = state;
            int pi = phrases.FindIndex(ph => cur >= ph[0] && cur <= ph[1]);
            if (pi < 0) pi = phrases.Count - 1;
            var ph0 = phrases[pi];
            focusCur.Inlines.Clear();
            for (int i = ph0[0]; i <= ph0[1]; i++)
            {
                if (words[i].PauseBefore) focusCur.Inlines.Add(new Run("‖ ") { Foreground = Coral });
                if (words[i].Cue != null)
                    focusCur.Inlines.Add(new Run("(" + words[i].Cue + ") ") { Foreground = Coral, FontStyle = FontStyles.Italic, FontSize = cfg.FontSize * 0.5, BaselineAlignment = BaselineAlignment.Center });
                focusCur.Inlines.Add(new Run(words[i].Text + (i < ph0[1] ? " " : ""))
                    { Foreground = i < cur ? Spoken : (i == cur && state != State.Idle ? Current : Future) });
            }
            focusNext.Text = pi + 1 < phrases.Count ? string.Join(" ", Enumerable.Range(phrases[pi + 1][0], phrases[pi + 1][1] - phrases[pi + 1][0] + 1).Select(i => words[i].Text)) : "";
        }

        void Highlight(int cur)
        {
            int n = runs.Count;
            int from = shownCur < 0 ? 0 : Math.Max(0, Math.Min(cur, shownCur) - 1);
            int to = shownCur < 0 ? n - 1 : Math.Min(n - 1, Math.Max(cur, shownCur) + 1);
            if (Math.Abs(cur - shownCur) > 60) { from = 0; to = n - 1; }
            for (int i = from; i <= to; i++)
                runs[i].Foreground = i < cur ? Spoken : (i == cur && state != State.Idle ? Current : Future);
            shownCur = cur;
        }

        void UpdateStatus(double now)
        {
            bool recOn = take != null && take.Recording;
            recDot.Fill = recOn ? Brushes.Red : (cfg.Record ? new SolidColorBrush(Color.FromRgb(0x70, 0x30, 0x30)) : Dim);
            recDot.Opacity = recOn ? (0.55 + 0.45 * Math.Abs(Math.Sin(now * 3))) : 1;
            string stateText;
            switch (state)
            {
                case State.Arming: stateText = cfg.Podcast ? "starting mic" : "starting camera"; break;
                case State.Countdown: stateText = recOn ? "REC  countdown" : "countdown"; break;
                case State.Running: stateText = recOn ? "REC" : "reading"; break;
                case State.Paused: stateText = recOn ? "REC  paused" : "paused"; break;
                case State.Ending: stateText = "saving"; break;
                default: stateText = cfg.Record ? (cfg.Podcast ? "PODCAST  ready" : "ready to record") : "recording off"; break;
            }
            statusLeft.Text = (take != null ? "Take " + take.Number + "  " : (takeCount > 0 ? "Take " + takeCount + "  " : "")) + stateText;
            statusMode.Text = cfg.Mode == "voice" ? "VOICE" : cfg.Mode == "speed" ? "SPEED " + cfg.Wpm : "MANUAL";
            if (state == State.Idle) SetPill(mainBtn, cfg.Record ? "●  Record" : "▶  Start", Coral);
            else if (state == State.Ending) SetPill(mainBtn, "Saving...", Dim);
            else SetPill(mainBtn, "■  Stop", Brushes.White);
            againBtn.Visibility = state == State.Idle && pos == 0 ? Visibility.Collapsed : Visibility.Visible;

            double elapsed = 0;
            if (state == State.Running || state == State.Paused || state == State.Ending)
                elapsed = (state == State.Paused ? pausedAt : now) - textStart - pausedTotal;
            int n = Math.Max(1, words.Count);
            double rate = cfg.Mode == "speed" || elapsed < 8 || pos < 10 ? cfg.Wpm / 60.0 : pos / Math.Max(1, elapsed);
            double total = elapsed + (n - Math.Min(pos, n)) / Math.Max(0.5, rate);
            statusMid.Text = (elapsed > 0 ? FormatTime(elapsed) + "  /  " : "") + "~" + FormatTime(total) +
                "   " + (int)Math.Round(100 * Math.Min(pos, n) / n) + "%";
            statusMid.Foreground = cfg.TargetSeconds > 0 && total > cfg.TargetSeconds ? Coral : Dim;
            bool free = words.Count == 0 && (state == State.Running || state == State.Paused || state == State.Ending);
            if (free)
            {
                statusMid.Text = FormatTime(elapsed); statusMid.Foreground = Dim;
                freeTime.Text = (state == State.Paused ? "paused  " : recOn ? "●  " : "") + FormatTime(elapsed);
                freeTime.Foreground = recOn && state != State.Paused ? Coral : Future;
            }
            else if (words.Count == 0) statusMid.Text = "";
            if (free != (freeBox.Visibility == Visibility.Visible)) freeBox.Visibility = free ? Visibility.Visible : Visibility.Collapsed;

            if (now > toastUntil && toastBox.Visibility == Visibility.Visible) toastBox.Visibility = Visibility.Collapsed;
            bool empty = words.Count == 0 && state == State.Idle && !review.IsOpen && calibBox.Visibility != Visibility.Visible
                && ((Border)help.Tag).Visibility != Visibility.Visible;
            if (empty != (welcome.Visibility == Visibility.Visible)) { welcome.Visibility = empty ? Visibility.Visible : Visibility.Collapsed; if (empty) ShowKind(); }
        }

        static string FormatTime(double s) { s = Math.Max(0, s); return ((int)s / 60) + ":" + ((int)s % 60).ToString("00"); }

        void Toast(string msg, double seconds = 4)
        {
            if (toastBox == null) return;
            toastText.Text = msg ?? "";
            toastBox.Visibility = toastText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            toastUntil = clock.Elapsed.TotalSeconds + seconds;
        }

        void ShowCountdown(string s)
        {
            var back = (Border)countdown.Tag;
            if (s == null) { back.Visibility = Visibility.Collapsed; countdown.Visibility = Visibility.Collapsed; return; }
            countdown.FontSize = Math.Max(60, Math.Min(textArea.ActualHeight * 0.8, 160));
            countdown.Text = s; countdown.Visibility = Visibility.Visible; back.Visibility = Visibility.Visible;
        }

        // ---------------------------------------------------------- takes
        void StartPause()
        {
            double now = clock.Elapsed.TotalSeconds;
            switch (state)
            {
                case State.Idle: BeginTake(); break;
                case State.Countdown: countdownEnd = now; break;               // skip the rest of the countdown
                case State.Running: state = State.Paused; pausedAt = now; Toast("Paused (Space to go on)"); break;
                case State.Paused: pausedTotal += now - pausedAt; state = State.Running; ResyncVoice(); Toast(""); break;
            }
        }


        void Restart()
        {
            if (state == State.Arming) return;
            if (state != State.Idle)
            {
                Toast("Starting over");
                EndTakeNow(() => { pos = 0; shownY = double.NaN; BeginTake(); });
                return;
            }
            pos = 0; shownY = double.NaN;
            BeginTake();
        }

        void StopTake()
        {
            if (state == State.Idle)
            {
                if (review.IsOpen) review.Close();
                else if (calibBox.Visibility == Visibility.Visible) ToggleCalibrate();
                else if (((Border)help.Tag).Visibility == Visibility.Visible) ToggleHelp();
                return;
            }
            if (state == State.Arming || state == State.Countdown) { EndTakeNow(null); return; }
            BeginEnding();
        }

        void BeginEnding()
        {
            if (state == State.Ending) return;
            state = State.Ending;
            endingUntil = clock.Elapsed.TotalSeconds + (take != null && take.Recording ? cfg.Tail : 0);
        }

        void FinishTake() { EndTakeNow(null); }

        void BeginTake()
        {
            // no script: a free take. You just talk; the strip shows the time and Stop ends it.
            if (pos >= words.Count) pos = 0;
            review.Close();
            takeCount = NextTakeNumber();
            take = new Take { Number = takeCount };
            shownCur = -2;
            Activate();
            if (!cfg.Record) { StartCountdown(); return; }

            state = State.Arming;
            Action startRec = () =>
            {
                string dir = TakesDir();
                Directory.CreateDirectory(dir);
                bool audio = cfg.Podcast;
                string file = System.IO.Path.Combine(dir, TakeBase() + "_take_" + take.Number.ToString("00") + (audio ? ".wav" : ".mp4"));
                {   // the voice settings travel with the takes: Make Podcast and Edit Take read them from here
                    try { string vpf = VoiceProfile.PathFor(appDir, cfg.Mic); if (File.Exists(vpf)) File.Copy(vpf, System.IO.Path.Combine(dir, "voice_profile.json"), true); } catch { }
                }
                rec.Send("start " + file, reply =>
                {
                    if (take == null || state != State.Arming) { if (reply.StartsWith("ok")) rec.Send("stop", null); return; }
                    if (reply.StartsWith("ok start"))
                    {
                        string[] parts = reply.Split(new[] { ' ' }, 4);
                        take.File = parts.Length >= 4 ? parts[3] : file;
                        take.RecStart = DateTime.Now;
                        take.Recording = true;
                        take.Cam2 = usedCamera2;
                        StartCountdown();
                    }
                    else { Toast("Recording failed: " + reply.Substring(Math.Min(4, reply.Length)), 8); state = State.Idle; take = null; }
                });
            };
            if (cfg.Podcast)
            {
                if (soundWin != null) soundWin.Close();
                EnsureMic(() => { if (state == State.Arming) startRec(); },
                    err => { Toast("Microphone failed: " + err, 10); state = State.Idle; take = null; });
            }
            else if (rec.InitCamera == CamKey()) CheckCamerasThen(startRec, 0);
            else
            {
                Toast("Starting camera...");
                ClosePreview();
                EnsureCamera(() => { if (state == State.Arming) CheckCamerasThen(startRec, 1.5); },
                    err => { Toast("Camera failed: " + err, 10); state = State.Idle; take = null; });
            }
        }

        void StartCountdown()
        {
            if (cfg.Mode == "voice" && !VoiceOn() && words.Count > 0) StartVoice();
            hyp.Clear();
            state = State.Countdown;
            countdownEnd = clock.Elapsed.TotalSeconds + cfg.LeadIn;
            shownCur = -2;
        }

        void EndTakeNow(Action then)
        {
            if (camCheckWin != null) { var cw0 = camCheckWin; camCheckWin = null; cw0.Tag = "x"; cw0.Close(); }      // the take is over: so is its camera check
            var t = take;
            state = State.Idle;
            ShowCountdown(null);
            take = null;
            shownCur = -2;
            if (t == null) { if (then != null) then(); return; }
            double readPct = words.Count > 0 ? 100.0 * Math.Min(pos, words.Count) / words.Count : 0;
            if (t.Recording)
            {
                double length = (DateTime.Now - t.RecStart).TotalSeconds;
                state = State.Ending;   // block new takes until the file is closed
                endingUntil = double.MaxValue;
                rec.Send("stop", reply =>
                {
                    state = State.Idle;
                    string file = t.File;
                    WriteCam2Info(t, length);
                    if (t.Bad && file != null && File.Exists(file))
                    {
                        string bad = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file),
                            System.IO.Path.GetFileNameWithoutExtension(file) + "_BAD" + System.IO.Path.GetExtension(file));
                        try { File.Move(file, bad); file = bad; } catch { }
                    }
                    LogTake(t, file, length, readPct);
                    Toast(reply.StartsWith("ok") ? "Take " + t.Number + " saved" + (t.Bad ? " as BAD" : "") + (t.Cam2 != null ? " (two cameras)" : "") + ": " + System.IO.Path.GetFileName(file)
                                                 : "Stop failed: " + reply, 6);
                    // podcast: let go of the mic between takes. A headset whose mic stays open stays in call mode, and
                    // then nothing else plays through it (a take played back was silent). The next take reopens it.
                    if (cfg.Podcast) { rec.Send("release", null); rec.InitCamera = null; }
                    else if (t.Cam2 != null && reply.StartsWith("ok")) CheckCam2Framing();
                    if (then != null) then();
                    else if (reply.StartsWith("ok") && cfg.ReviewTakes) ShowReview(file, t.Number, length, t.Bad);
                });
            }
            else
            {
                LogTake(t, null, 0, readPct);
                if (then != null) then();
            }
        }

        void Mark()
        {
            if (take == null) { Toast("Markers go into a running take"); return; }
            double at = take.Recording ? (DateTime.Now - take.RecStart).TotalSeconds : 0;
            take.Marks.Add(at);
            Toast("Marker " + take.Marks.Count + " at " + FormatTime(at));
        }

        void MarkBad()
        {
            if (take != null) { take.Bad = !take.Bad; Toast(take.Bad ? "Take " + take.Number + " will be saved as BAD" : "Take " + take.Number + " not bad"); return; }
            // after a take: flag the last saved file
            string dir = TakesDir();
            if (!Directory.Exists(dir)) return;
            var last = new DirectoryInfo(dir).GetFiles(TakeBase() + "_take_*").Where(f => (f.Extension == ".mp4" || f.Extension == ".wav") && !f.Name.Contains("_BAD."))
                .OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
            if (last == null) { Toast("No take to mark"); return; }
            string bad = System.IO.Path.Combine(dir, System.IO.Path.GetFileNameWithoutExtension(last.Name) + "_BAD" + last.Extension);
            try { File.Move(last.FullName, bad); Toast(last.Name + " marked BAD"); AppendLog(new[] { "", System.IO.Path.GetFileName(bad), DateTime.Now.ToString("s"), "", "", "", "BAD (marked after)", "" }); }
            catch (Exception ex) { Toast("Could not rename: " + ex.Message); }
        }

        string TakesDir()
        {
            string baseDir = !string.IsNullOrEmpty(scriptPath) ? System.IO.Path.GetDirectoryName(scriptPath)
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Teleprompter");
            return System.IO.Path.Combine(baseDir, "takes");
        }

        string TakeBase()
        {
            if (words.Count == 0) return "talk";       // a free take, no script
            if (string.IsNullOrEmpty(scriptPath)) return "take";
            string n = System.IO.Path.GetFileNameWithoutExtension(scriptPath);
            if (n.Equals("script", StringComparison.OrdinalIgnoreCase))
                n = new DirectoryInfo(System.IO.Path.GetDirectoryName(scriptPath)).Name;
            return Regex.Replace(n, @"[^\w\-]+", "_");
        }

        int NextTakeNumber()
        {
            int max = 0;
            string dir = TakesDir();
            if (Directory.Exists(dir))
                foreach (var f in Directory.GetFiles(dir, TakeBase() + "_take_*"))
                {
                    var m = Regex.Match(System.IO.Path.GetFileName(f), @"_take_(\d+)");
                    int v; if (m.Success && int.TryParse(m.Groups[1].Value, out v)) max = Math.Max(max, v);
                }
            return Math.Max(max, takeCount) + 1;
        }

        void LogTake(Take t, string file, double length, double readPct)
        {
            AppendLog(new[] {
                t.Number.ToString(), file != null ? System.IO.Path.GetFileName(file) : "(not recorded)", DateTime.Now.ToString("s"),
                length > 0 ? length.ToString("0.0", CultureInfo.InvariantCulture) : "",
                t.TextStartsAt >= 0 ? t.TextStartsAt.ToString("0.0", CultureInfo.InvariantCulture) : "",
                readPct.ToString("0", CultureInfo.InvariantCulture), t.Bad ? "BAD" : "",
                string.Join(" ", t.Marks.Select(x => x.ToString("0.0", CultureInfo.InvariantCulture))) });
        }

        void AppendLog(string[] cols)
        {
            try
            {
                string dir = TakesDir(); Directory.CreateDirectory(dir);
                string p = System.IO.Path.Combine(dir, "takes_log.csv");
                bool fresh = !File.Exists(p);
                using (var w = new StreamWriter(p, true, new UTF8Encoding(false)))
                {
                    if (fresh) w.WriteLine("take,file,saved_at,video_seconds,text_starts_at_seconds,read_percent,flag,markers_seconds");
                    w.WriteLine(string.Join(",", cols.Select(c => c.Contains(",") ? "\"" + c + "\"" : c)));
                }
            }
            catch { }
        }

        // ---------------------------------------------------------- the Look window (Look.cs)
        LookWindow lookWin;
        bool lookLive;                   // Live snapshots skip the light box (it would flash the screen every 2 s)
        void OpenLook()
        {
            if (state != State.Idle) { Toast("Stop the take first"); return; }
            if (!EditorHome.Found(appDir)) { Toast("The editor is not installed: put the TakeEditor folder beside the Teleprompter folder"); return; }
            if (lookWin != null) { lookWin.Activate(); return; }
            string blender = FindBlender();
            if (blender == null) { Toast("Blender not found: set TELEPROMPTER_BLENDER"); return; }
            string tts = FindTts();
            string py = tts == null ? "" : System.IO.Path.Combine(tts, ".venv", "Scripts", "python.exe");
            // the Look window's "Camera now": a snapshot through the same camera the takes use
            Action<string, Action<string>> snap = (jpg, done) =>
            {
                if (state != State.Idle) { done("err a take is running"); return; }
                // with the light box (or takes' blackout) on, the screen looks different during a take: show it that way
                // for the snapshot, so the Look is set on the light the takes will really have
                bool asTake = (cfg.ScreenLight || cfg.BlackoutTakes) && !lookLive;
                Action shoot = () =>
                {
                    if (!asTake) { rec.Send("snap " + jpg, done); return; }
                    lookSnap = true; ApplyBlackout();
                    var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };   // auto exposure catches up
                    settle.Tick += (s2, e2) =>
                    {
                        settle.Stop();
                        rec.Send("snap " + jpg, r => { lookSnap = false; ApplyBlackout(); done(r); });
                    };
                    settle.Start();
                };
                if (rec.InitCamera == CamKey()) shoot();
                else EnsureCamera(() =>
                {   // a freshly opened camera needs a moment for its automatic exposure
                    var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                    t.Tick += (s, e) => { t.Stop(); shoot(); };
                    t.Start();
                }, err => done("err " + err));
            };
            lookWin = new LookWindow(EditorHome.Dir(appDir), TakesDir(), blender, py, tts == null ? "" : System.IO.Path.Combine(tts, "hf-cache"), snap);
            lookWin.SetStartStyle(cfg.LightStyle);
            lookWin.LiveChanged += on => { lookLive = on; };
            lookWin.Closed += (s, e) => { lookWin = null; lookLive = false; };
            lookWin.Show();
        }

        // Blender: TELEPROMPTER_BLENDER, or the portable copy in the Blender project beside this folder.
        string FindBlender()
        {
            var cands = new List<string>();
            string env = Environment.GetEnvironmentVariable("TELEPROMPTER_BLENDER");
            if (!string.IsNullOrEmpty(env)) cands.Add(env);
            cands.Add(System.IO.Path.Combine(appDir, "..", "Blender", "blender-5.2.3", "blender.exe"));
            foreach (var c in cands)
            {
                try { string full = System.IO.Path.GetFullPath(c); if (File.Exists(full)) return full; } catch { }
            }
            return null;
        }

        void OpenTakesFolder()
        {
            string dir = TakesDir(); Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", "\"" + dir + "\"");
        }

        // ---------------------------------------------------------- following
        readonly List<string> hyp = new List<string>();

        void SetMode(string mode)
        {
            cfg.Mode = mode;
            if (mode == "voice") StartVoice(); else StopVoice();
            if (mode != "speed") pos = Math.Floor(pos);
            Toast(mode == "voice" ? "Following your voice" : mode == "speed" ? "Steady speed " + cfg.Wpm + " wpm (Up/Down)" : "Manual: arrows, PgUp/PgDn, wheel, clicker");
            SaveSoon();
        }

        void Speed(int delta)
        {
            if (cfg.Mode != "speed") { SetMode("speed"); return; }
            cfg.Wpm = Math.Max(60, Math.Min(260, cfg.Wpm + delta));
            Toast(cfg.Wpm + " words a minute"); SaveSoon();
        }

        WhisperFollower wf;

        // The Whisper environment (a Python venv with torch + transformers, and the model in hf-cache).
        // Looked for in: settings TtsDir, TELEPROMPTER_TTS, then a "tts" folder here, next to this folder,
        // or in the Blender project beside it.
        string FindTts()
        {
            var cands = new List<string>();
            if (!string.IsNullOrEmpty(cfg.TtsDir)) cands.Add(cfg.TtsDir);
            string env = Environment.GetEnvironmentVariable("TELEPROMPTER_TTS");
            if (!string.IsNullOrEmpty(env)) cands.Add(env);
            cands.Add(System.IO.Path.Combine(appDir, "tts"));
            cands.Add(System.IO.Path.Combine(appDir, "..", "tts"));
            cands.Add(System.IO.Path.Combine(appDir, "..", "Blender", "tts"));
            cands.Add(System.IO.Path.Combine(appDir, "..", "..", "tts"));
            foreach (var c in cands)
            {
                try { string full = System.IO.Path.GetFullPath(c); if (File.Exists(System.IO.Path.Combine(full, ".venv", "Scripts", "python.exe"))) return full; } catch { }
            }
            return null;
        }
        bool VoiceOn() { return sr != null || wf != null; }

        void StartVoice()
        {
            if (sr != null || wf != null) return;
            // Preferred: Whisper on the GPU (much better on a far, hot camera mic). Falls back to Windows speech.
            string tts = FindTts();
            string py = tts == null ? "" : System.IO.Path.Combine(tts, ".venv", "Scripts", "python.exe");
            string helper = System.IO.Path.Combine(appDir, "whisper_follow.py");
            if (File.Exists(py) && File.Exists(helper))
            {
                try
                {
                    Toast("Loading the voice model (about 10 s)...", 15);
                    wf = new WhisperFollower(py, helper, System.IO.Path.Combine(tts, "hf-cache"));
                    wf.Device = MicCapture.Find(FollowMicName());
                    wf.Line += line => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (wf == null) return;
                        if (line.StartsWith("hyp ")) OnHeard(line.Substring(4), false);
                        else if (line.StartsWith("vad ")) predictor.Vad(line == "vad 1", clock.Elapsed.TotalSeconds);
                        else if (line.StartsWith("level ")) { double l; if (double.TryParse(line.Substring(6), NumberStyles.Float, CultureInfo.InvariantCulture, out l)) micLevel = Math.Max(micLevel, l); }
                        else if (line.StartsWith("ready")) Toast("Voice follow ready (" + line.Substring(5).Trim() + ")");
                        else if (line == "exited") { Toast("Voice model stopped; using Windows speech", 8); wf = null; StartVoice(); }
                    }));
                    wf.Start();
                    return;
                }
                catch (Exception ex) { Toast("Voice model failed (" + ex.Message + "); using Windows speech", 8); if (wf != null) wf.Stop(); wf = null; }
            }
            try
            {
                var eng = new SpeechRecognitionEngine(new CultureInfo("en-US"));
                foreach (var g in Aligner.BuildGrammars(words, 0.3)) eng.LoadGrammar(g);
                eng.SetInputToDefaultAudioDevice();
                eng.SpeechHypothesized += (s, e) => { string t = e.Result.Text; Dispatcher.BeginInvoke(new Action(() => OnHeard(t, false))); };
                eng.SpeechRecognized += (s, e) => { string t = e.Result.Text; Dispatcher.BeginInvoke(new Action(() => OnHeard(t, true))); };
                eng.AudioLevelUpdated += (s, e) => { double l = e.AudioLevel / 100.0; Dispatcher.BeginInvoke(new Action(() => { micLevel = Math.Max(micLevel, Math.Min(1, l * 2.5)); })); };
                eng.RecognizeAsync(RecognizeMode.Multiple);
                sr = eng;
            }
            catch (Exception ex)
            {
                sr = null;
                Toast("No microphone for voice follow (" + ex.Message + "); using steady speed", 8);
                cfg.Mode = "speed";
            }
        }

        void StopVoice()
        {
            if (wf != null) { var w = wf; wf = null; w.Stop(); }
            if (sr == null) return;
            var eng = sr; sr = null;
            try { eng.RecognizeAsyncCancel(); } catch { }
            ThreadPool.QueueUserWorkItem(_ => { try { Thread.Sleep(500); eng.Dispose(); } catch { } });
        }

        void OnHeard(string text, bool final)
        {
            if (cfg.Mode != "voice" || state != State.Running) return;
            var tokens = Aligner.Tokens(text);
            int p = predictor.Heard;
            int np = Aligner.Align(tokens, words, p);
            if (np > p) predictor.Confirm(np, clock.Elapsed.TotalSeconds);
        }

        string FollowMicName() { return cfg.FollowMic.Length > 0 ? cfg.FollowMic : cfg.Mic; }

        void FillFollowMicMenu(MenuItem menu)
        {
            menu.Items.Clear();
            var names = new List<string> { "" };
            names.AddRange(MicCapture.DeviceNames());
            foreach (string name in names)
            {
                string n = name;
                var mi = new MenuItem { Header = n.Length == 0 ? "Same as the recording mic" : n, IsCheckable = true, IsChecked = n == cfg.FollowMic };
                mi.Click += (s, e) =>
                {
                    cfg.FollowMic = n; SaveSoon();
                    if (wf != null) { StopVoice(); StartVoice(); }
                    Toast("Voice follow listens on: " + (FollowMicName().Length > 0 ? FollowMicName() : "Windows default mic"));
                };
                menu.Items.Add(mi);
            }
        }

        readonly Predictor predictor =new Predictor { LagComp = -0.25, MaxAhead = 2 };   // tuned on a real take
        void ResyncVoice() { predictor.Reset(words, (int)pos, clock.Elapsed.TotalSeconds); }

        void StepLines(int dir)
        {
            if (runs.Count == 0 || top == null) return;
            int i = Math.Max(0, Math.Min(runs.Count - 1, (int)pos));
            if (dir > 0) { pos = lineNext[i] >= runs.Count ? runs.Count - 1 : lineNext[i]; }
            else
            {
                int a = lineFirst[i];
                pos = a > 0 ? lineFirst[a - 1] : 0;
            }
            if (state != State.Running || cfg.Mode != "speed") shownCur = -2;
            ResyncVoice();
        }

        void StepSentence(int dir)
        {
            if (words.Count == 0) return;
            int i = Math.Max(0, Math.Min(words.Count - 1, (int)pos));
            if (dir > 0)
            {
                while (i < words.Count - 1 && !words[i].SentenceEnd) i++;
                pos = Math.Min(words.Count - 1, i + 1);
            }
            else
            {
                // to the start of this sentence, or the previous one if already at a start
                int j = i - 1;
                if (j >= 0 && words[j].SentenceEnd) j--;
                while (j >= 0 && !words[j].SentenceEnd) j--;
                pos = j + 1;
            }
            ResyncVoice();
        }

        // ---------------------------------------------------------- misc commands
        void ToggleRecord()
        {
            cfg.Record = !cfg.Record;
            if (!cfg.Record && state == State.Idle) { rec.Send("release", null); rec.InitCamera = null; }
            Toast(cfg.Record ? "Recording ON: Space records a take" : "Recording OFF: prompter only"); SaveSoon();
        }

        void ToggleMirror() { cfg.Mirror = !cfg.Mirror; mirror.ScaleX = cfg.Mirror ? -1 : 1; SaveSoon(); }

        // ---------------------------------------------------------- blackout
        // Black, click-through, never-activated windows under the strip. A bright monitor lights your face from
        // below and shows up as a hot reflection in glass behind you; black screens remove both.
        readonly List<Window> blackouts = new List<Window>();
        string blackoutScreen;
        bool blackoutOn;
        bool BlackoutWanted() { return cfg.Blackout || lookSnap || (cfg.BlackoutTakes && ((state != State.Idle && !cfg.Podcast) || lightWin != null)); }   // audio-only takes need no dark screen
        bool lookSnap;                   // the Look window is taking a snapshot: show the screen exactly as during a take

        // The setup a light scan belongs to: the camera and the screens (with the 4K monitor attached it is the office).
        string Where()
        {
            return cfg.Camera + "|" + cfg.Quality + "|" + cfg.Mic + "|" + string.Join(";", System.Windows.Forms.Screen.AllScreens.Select(sc => sc.Bounds.Width + "x" + sc.Bounds.Height).OrderBy(x => x));
        }
        void FollowBlackout() { if (blackouts.Count > 0 && !cfg.BlackoutAll && hwnd != IntPtr.Zero && MyScreen().DeviceName != blackoutScreen) ApplyBlackout(); }
        const int WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOOLWINDOW = 0x80;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        void ApplyBlackout()
        {
            foreach (var w in blackouts) w.Close();
            blackouts.Clear();
            blackoutOn = BlackoutWanted();
            if (!blackoutOn || hwnd == IntPtr.Zero) return;
            var mine = MyScreen(); blackoutScreen = mine.DeviceName;
            foreach (var s in System.Windows.Forms.Screen.AllScreens)
            {
                if (!cfg.BlackoutAll && s.DeviceName != mine.DeviceName) continue;
                var b = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Background = Brushes.Black,
                    Topmost = true, ShowInTaskbar = false, ShowActivated = false, Focusable = false, Title = "Teleprompter blackout",
                    Width = 100, Height = 100, Left = 0, Top = 0 };
                if (s.DeviceName == mine.DeviceName)
                {   // the strip's screen doubles as a soft light: a 3 x 3 grid of panels, black unless Auto light chose them
                    var g = new UniformGrid { Rows = PanelRows, Columns = PanelCols };
                    panelCells = new Rectangle[PanelRows * PanelCols];
                    for (int i = 0; i < panelCells.Length; i++) { panelCells[i] = new Rectangle { Fill = Brushes.Black }; g.Children.Add(panelCells[i]); }
                    b.Content = g;
                }
                var bounds = s.Bounds;
                b.SourceInitialized += (o, e) =>
                {
                    IntPtr h = new WindowInteropHelper(b).Handle;
                    SetWindowLong(h, -20, GetWindowLong(h, -20) | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
                    SetWindowPos(h, HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_NOACTIVATE);
                };
                b.Show();
                blackouts.Add(b);
            }
            ShowPanel(panelOverride ?? (cfg.ScreenLight ? cfg.PanelLevels : null));
            KeepStripOnTop();
        }

        // ---------------------------------------------------------- screen light panel
        // 3 columns x 9 rows: each of the old 3 x 3 sections cut into three strips, top to bottom. Height on the screen
        // decides whether a strip shows up in glasses, so thin strips let Auto light skip only the ones that reflect.
        const int PanelRows = 9, PanelCols = 3, PanelN = PanelRows * PanelCols;
        Rectangle[] panelCells;
        double[] panelOverride;          // used while Auto light measures; otherwise the saved levels
        string[] panelColorsOverride;

        void ShowPanel(double[] levels)
        {
            if (panelCells == null) return;
            if (levels != null && levels.Length != panelCells.Length) levels = null;   // a plan for the old 3 x 3 grid: dark until Auto light runs
            Color tint = Colors.White;
            try { tint = (Color)ColorConverter.ConvertFromString(cfg.PanelTint); } catch { }
            for (int i = 0; i < panelCells.Length; i++)
            {
                double v = levels != null && i < levels.Length ? Math.Max(0, Math.Min(1, levels[i])) : 0;
                Color c = tint;
                string[] cols = panelColorsOverride ?? cfg.PanelColors;
                if (cols != null && i < cols.Length && !string.IsNullOrEmpty(cols[i]))
                    try { c = (Color)ColorConverter.ConvertFromString(cols[i]); } catch { }
                panelCells[i].Fill = v <= 0 ? Brushes.Black : new SolidColorBrush(Color.FromRgb((byte)(c.R * v), (byte)(c.G * v), (byte)(c.B * v)));
            }
        }

        void KeepStripOnTop()
        {
            if (hwnd != IntPtr.Zero) SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOSIZE | 0x2 /*NOMOVE*/);
            foreach (var w in new[] { preview, lightWin })
                if (w != null) { var ph = new WindowInteropHelper(w).Handle; SetWindowPos(ph, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOSIZE | 0x2); }
        }

        // ---------------------------------------------------------- light check (K)
        Window lightWin;
        string autoSummary;
        Button autoBtn, applyBtn;
        void LightCheck()
        {
            if (state != State.Idle) { Toast("Light check is between takes"); return; }
            if (lightWin != null) { lightWin.Activate(); RunLightCheck(); return; }
            lightWin = new Window { Title = "Light check", Width = 1100, Height = 560, Topmost = true, Background = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x16)) };
            var grid = new Grid { Margin = new Thickness(12) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var pic = new Grid();
            var img = new Image { Stretch = Stretch.Uniform };
            var overlay = new Canvas();
            var box = new Viewbox { Stretch = Stretch.Uniform, Child = new Grid { Children = { img, overlay } } };
            pic.Children.Add(box);
            var right = new DockPanel { Margin = new Thickness(14, 0, 0, 0) };
            var again = new Button { Content = "Check again", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 10, 0) };
            var auto = new Button { Content = "Auto light", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 10, 0),
                ToolTip = "Scans the 27 screen strips (glare, reflections, which side of your face each one lights), then shapes the light in the chosen style. About 1.5 minutes." };
            var apply = new Button { Content = "Apply style", Padding = new Thickness(14, 5, 14, 5),
                ToolTip = "Uses the last scan and only reshapes the light for the chosen style. About 15 s." };
            var styleBox = new ComboBox { Width = 150, Margin = new Thickness(0, 0, 10, 0) };
            foreach (var st in LightStyle.All) styleBox.Items.Add(new ComboBoxItem { Content = st.Name, Tag = st.Id, ToolTip = st.About });
            styleBox.SelectedIndex = Math.Max(0, Array.FindIndex(LightStyle.All, st => st.Id == cfg.LightStyle));
            styleBox.SelectionChanged += (s, e) =>
            {
                cfg.LightStyle = (string)((ComboBoxItem)styleBox.SelectedItem).Tag; SaveSoon();
                if (lookWin != null) lookWin.SetStartStyle(cfg.LightStyle);
            };
            var sideBox = new ComboBox { Width = 170 };
            foreach (var kv in new[] { new[] { "auto", "Key: side the room lights" }, new[] { "left", "Key from your right" }, new[] { "right", "Key from your left" } })
                sideBox.Items.Add(new ComboBoxItem { Content = kv[1], Tag = kv[0] });
            sideBox.SelectedIndex = cfg.KeySide == "left" ? 1 : cfg.KeySide == "right" ? 2 : 0;
            sideBox.SelectionChanged += (s, e) => { cfg.KeySide = (string)((ComboBoxItem)sideBox.SelectedItem).Tag; SaveSoon(); };
            var pickers = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            pickers.Children.Add(new TextBlock { Text = "Style ", Foreground = Future, VerticalAlignment = VerticalAlignment.Center });
            pickers.Children.Add(styleBox); pickers.Children.Add(sideBox);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            buttons.Children.Add(again); buttons.Children.Add(auto); buttons.Children.Add(apply);
            var bottom = new StackPanel(); bottom.Children.Add(pickers); bottom.Children.Add(buttons);
            DockPanel.SetDock(bottom, Dock.Bottom);
            var text = new TextBlock { Foreground = Future, FontFamily = new FontFamily("Segoe UI"), FontSize = 15, TextWrapping = TextWrapping.Wrap, Text = "Looking through the camera..." };
            right.Children.Add(bottom);
            right.Children.Add(new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Grid.SetColumn(right, 1);
            grid.Children.Add(pic); grid.Children.Add(right);
            lightWin.Content = grid;
            lightWin.Tag = new object[] { img, overlay, text };
            again.Click += (s, e) => { if (!autoLightRunning) RunLightCheck(); };
            autoBtn = auto; applyBtn = apply;
            Action<bool> runAuto = remeasure =>
            {
                if (autoLightRunning) return;
                again.IsEnabled = auto.IsEnabled = apply.IsEnabled = false;
                AutoLight(text, () => { again.IsEnabled = auto.IsEnabled = apply.IsEnabled = true; autoSummary = text.Text; RunLightCheck(); }, remeasure);
            };
            auto.Click += (s, e) => runAuto(true);
            apply.Click += (s, e) => runAuto(false);
            lightWin.Closed += (s, e) => lightWin = null;
            lightWin.Show();
            {   // put it on another screen if there is one, so its own glow does not light you during the check
                IntPtr lh = new WindowInteropHelper(lightWin).Handle;
                var mine = MyScreen();
                var other = System.Windows.Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName != mine.DeviceName);
                if (other != null)
                {
                    RECT lr; GetWindowRect(lh, out lr);
                    int lw = lr.R - lr.L, lhh = lr.B - lr.T, wa = other.WorkingArea.Width, ha = other.WorkingArea.Height;
                    SetWindowPos(lh, IntPtr.Zero, other.WorkingArea.X + Math.Max(0, (wa - lw) / 2), other.WorkingArea.Y + Math.Max(0, (ha - lhh) / 2), 0, 0, SWP_NOZORDER | SWP_NOSIZE);
                }
            }
            RunLightCheck();
        }

        void RunLightCheck()
        {
            if (lightWin == null || autoLightRunning) return;
            var parts = (object[])lightWin.Tag;
            var img = (Image)parts[0]; var overlay = (Canvas)parts[1]; var text = (TextBlock)parts[2];
            text.Text = "Looking through the camera" + (BlackoutWanted() ? " (screen blacked out, as it will be when recording)..." : "...");
            string jpg = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_light.jpg");
            Action snap = () =>
            {
                // give auto-exposure a moment to settle after the blackout / camera start
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                t.Tick += (s, e) =>
                {
                    t.Stop();
                    rec.Send("snap " + jpg, r1 =>
                    {
                        if (!r1.StartsWith("ok")) { text.Text = "Camera snapshot failed: " + r1; return; }
                        rec.Send("face " + jpg, r2 =>
                        {
                            string faces = r2.StartsWith("ok face") ? r2.Substring(7).Trim() : "";
                            LightReport rep;
                            var stl = LightStyle.Get(cfg.LightStyle);
                            try { rep = LightCheckAnalysis.Analyze(jpg, faces, cfg.ScreenLight ? stl.KeyFill : 1.0, stl.Name); }
                            catch (Exception ex) { text.Text = "Could not analyse the picture: " + ex.Message; return; }
                            var bi = new BitmapImage(); bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = new MemoryStream(File.ReadAllBytes(jpg)); bi.EndInit();
                            img.Source = bi; img.Width = rep.W; img.Height = rep.H;
                            overlay.Width = rep.W; overlay.Height = rep.H; overlay.Children.Clear();
                            Action<Int32Rect, Brush> mark = (rc, br) =>
                            {
                                var rr = new Rectangle { Width = rc.Width, Height = rc.Height, Stroke = br, StrokeThickness = Math.Max(3, rep.W / 300) };
                                Canvas.SetLeft(rr, rc.X); Canvas.SetTop(rr, rc.Y); overlay.Children.Add(rr);
                            };
                            if (!rep.Face.IsEmpty) mark(rep.Face, Brushes.LimeGreen);
                            foreach (var h in rep.HotSpots) mark(h, Coral);
                            var sb = new StringBuilder();
                            sb.AppendLine(rep.Fix.Count == 0 ? "Lighting looks good. Ready to record." : "To improve:");
                            foreach (var f in rep.Fix) sb.AppendLine("• " + f);
                            if (rep.Good.Count > 0) { sb.AppendLine(); sb.AppendLine("Already good:"); foreach (var g in rep.Good) sb.AppendLine("• " + g); }
                            sb.AppendLine(); sb.AppendLine("Green box: your face. Orange boxes: hot spots. Change something, then press Check again, or press Auto light to light you with the screen.");
                            if (autoSummary != null) { sb.AppendLine(); sb.AppendLine("--------"); sb.AppendLine(autoSummary); autoSummary = null; }
                            text.Text = sb.ToString();
                        });
                    });
                };
                t.Start();
            };
            string key = CamKey();
            if (rec.InitCamera == key) snap();
            else EnsureCamera(snap, err => text.Text = "Camera failed: " + err);
        }

        // ---------------------------------------------------------- auto light
        // Uses the screen behind the strip as a soft key light. Locks the camera, lights each of the 3 x 3 screen
        // areas alone, keeps the ones that brighten the face without glasses glare or a reflection behind you, then
        // sets brightness, exposure and white balance. About 30 seconds; sit as you will for the take.
        volatile bool autoLightRunning;

        string SendSync(string cmd, int ms = 20000)
        {
            string res = "err timeout"; var ev = new ManualResetEvent(false);
            var sw = Stopwatch.StartNew();
            Dispatcher.Invoke(new Action(() => rec.Send(cmd, r => { res = r; ev.Set(); })));
            ev.WaitOne(ms);
            try { File.AppendAllText(System.IO.Path.Combine(appDir, "autolight.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + cmd.Split(' ')[0] + " -> " + res + " (" + sw.ElapsedMilliseconds + " ms)" + Environment.NewLine); } catch { }
            return res;
        }

        static readonly string[] AreaNames = Enumerable.Range(0, PanelN).Select(i =>
        {
            int row = i / PanelCols, col = i % PanelCols;
            return new[] { "top", "middle", "bottom" }[row / 3] + " " + (row % 3 + 1) + "/3 " + new[] { "left", "middle", "right" }[col];
        }).ToArray();

        // remeasure = true: scan the 27 screen strips first (about 1.5 min). false: reuse the saved scan and only apply the style.
        void AutoLight(TextBlock status, Action done, bool remeasure)
        {
            if (autoLightRunning || state != State.Idle) return;
            if (!remeasure && (cfg.MapD.Length != PanelN * 4 || cfg.MapWhere != Where() || cfg.MapGlare.Length != PanelN)) remeasure = true;   // another place or grid: scan again
            autoLightRunning = true;
            string jpg = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_autolight.jpg");
            Action<string> say = msg => Dispatcher.BeginInvoke(new Action(() => status.Text = msg));
            Action<double[], string[]> panel = (lv, cols) => Dispatcher.Invoke(new Action(() => { panelOverride = lv; panelColorsOverride = cols; ShowPanel(lv); }));
            var white = Enumerable.Repeat("#FFFFFF", PanelN).ToArray();
            var style = LightStyle.Get(cfg.LightStyle);
            string keySide = cfg.KeySide;
            var log = new StringBuilder();
            // The strip and these windows sit on the light panel's screen: they add their own light and cover strips.
            // Hide them while Auto light measures and shapes the light, and bring them back when it is done.
            var hidden = new List<Window>();
            string panelScreen = MyScreen().DeviceName;
            foreach (var w in new Window[] { this, lightWin, lookWin, preview })
            {
                if (w == null || !w.IsVisible) continue;
                IntPtr wh = new WindowInteropHelper(w).Handle;
                if (System.Windows.Forms.Screen.FromHandle(wh).DeviceName != panelScreen) continue;
                w.Hide(); hidden.Add(w);
            }
            new Thread(() =>
            {
                string result = null;
                try
                {
                    say((remeasure ? "Auto light (" + style.Name + "): sit as you will for the take, look at the camera and hold still. About a minute." : "Applying " + style.Name + "...") + "\n\nStarting the camera...");
                    panel(new double[PanelN], white);
                    string key = null;
                    Dispatcher.Invoke(new Action(() => key = CamKey()));
                    if (rec.InitCamera != key)
                    {
                        string r0 = SendSync("init " + key);
                        if (!r0.StartsWith("ok init")) throw new Exception("camera: " + r0);
                        rec.InitCamera = key;
                    }
                    // Manual exposure on this camera gives a black picture, so exposure stays automatic and every
                    // measurement is relative to the room. White balance is unlocked while measuring, locked at the end.
                    SendSync("camset exp=auto wb=auto");
                    Thread.Sleep(remeasure ? 2500 : 1500);

                    Int32Rect face = Int32Rect.Empty, home = Int32Rect.Empty;
                    // every snapshot finds the face again; if it moved (looking down, leaning) wait and retake
                    Func<LightMeas> shoot = null;
                    shoot = () =>
                    {
                        for (int attempt = 0; ; attempt++)
                        {
                            string r = SendSync("snap " + jpg);
                            if (!r.StartsWith("ok")) throw new Exception("snapshot: " + r);
                            var fm2 = Regex.Match(SendSync("face " + jpg), @"(\d+),(\d+),(\d+),(\d+)");
                            if (fm2.Success)
                            {
                                var f2 = new Int32Rect(int.Parse(fm2.Groups[1].Value), int.Parse(fm2.Groups[2].Value), int.Parse(fm2.Groups[3].Value), int.Parse(fm2.Groups[4].Value));
                                bool still = home.IsEmpty || (Math.Abs((f2.X + f2.Width / 2) - (home.X + home.Width / 2)) < home.Width * 0.2 &&
                                                              Math.Abs((f2.Y + f2.Height / 2) - (home.Y + home.Height / 2)) < home.Height * 0.2 &&
                                                              Math.Abs(f2.Width - home.Width) < home.Width * 0.2);
                                if (still) { face = f2; if (home.IsEmpty) home = f2; return LightCheckAnalysis.Measure(jpg, f2); }
                            }
                            if (attempt >= 6) throw new Exception("you moved or looked away too often. Sit as for the take, look at the camera and hold still, then run it again.");
                            say("Hold still and look at the camera...");
                            Thread.Sleep(1200);
                        }
                    };
                    Func<LightMeas, double[]> rel = q => { double room = LightCheckAnalysis.RoomLevel(q, face); return q.Zone.Select(v => v / room).ToArray(); };
                    var m0 = shoot();
                    int glareLimit = Math.Max(20, face.Width * face.Height / 4 / 4 / 150);
                    double[] baseZ = rel(m0), d, glareMap; bool[] usable;

                    if (remeasure)
                    {
                        log.AppendLine("Screen black: " + LightPlanner.Describe(baseZ, 0) + " (left/right as seen in the picture).");
                        d = new double[PanelN * 4]; usable = new bool[PanelN]; glareMap = new double[PanelN];
                        LightMeas mb = null; double[] zb = null;
                        for (int i = 0; i < PanelN; i++)
                        {
                            say(string.Format("Auto light: testing screen strip {0} of {1} ({2})...", i + 1, PanelN, AreaNames[i]));
                            // a fresh black reference every third strip cancels the camera's drift (every strip took too long)
                            if (i % 3 == 0) { panel(new double[PanelN], white); Thread.Sleep(1000); mb = shoot(); zb = rel(mb); }
                            var lv = new double[PanelN]; lv[i] = 1; panel(lv, white);
                            Thread.Sleep(1200);
                            var mi = shoot();
                            var zi = rel(mi);
                            for (int j = 0; j < 4; j++) d[i * 4 + j] = Math.Max(0, zi[j] - zb[j]);   // light only adds; negatives are noise
                            double refl = LightCheckAnalysis.Reflection(mb, mi, face);
                            int glare = mi.Glare - mb.Glare;
                            glareMap[i] = Math.Max(0, glare);
                            double lift = (d[i * 4] + d[i * 4 + 1]) / 2 / Math.Max(0.01, (baseZ[0] + baseZ[1]) / 2);
                            // A mirror reflection (the screen in a window or picture glass behind you) is a spot that jumps
                            // far more than your face does. In a dark room, nearby things (a chair, a varnished door frame)
                            // simply catch spill light; they brighten less than the face, so that is not a reflection.
                            double faceInc = (d[i * 4] + d[i * 4 + 1]) / 2;
                            bool reflects = refl >= 0.35 && refl >= faceInc;
                            usable[i] = lift > 0.03 && !reflects && glare < glareLimit;
                            log.AppendLine(string.Format("  {0,-19} face left +{1:0}%  right +{2:0}%  top +{3:0}%  bottom +{4:0}%  reflection {5:0.00} (face +{8:0.00})  glare {6} -> {7}",
                                AreaNames[i], 100 * d[i * 4] / Math.Max(0.01, baseZ[0]), 100 * d[i * 4 + 1] / Math.Max(0.01, baseZ[1]),
                                100 * d[i * 4 + 2] / Math.Max(0.01, baseZ[2]), 100 * d[i * 4 + 3] / Math.Max(0.01, baseZ[3]), refl, glare,
                                usable[i] ? "use" : (reflects ? "skip (reflection)" : glare >= glareLimit ? "skip (glasses glare)" : "skip (too little)"), faceInc));
                        }
                        // keep the scan's reasons with the command log, so a review can see why areas were skipped
                        try { File.AppendAllText(System.IO.Path.Combine(appDir, "autolight.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " SCAN glare limit " + glareLimit + Environment.NewLine + log + Environment.NewLine); } catch { }
                        if (!usable.Any(u => u)) throw new Exception("no screen area lights your face without glare or a reflection. Keep the screen black and add a lamp behind the monitor instead.\n\n" + log);
                        double[] fd = d, fb = baseZ, fg = glareMap; bool[] fu = usable; int fl = glareLimit;
                        Dispatcher.Invoke(new Action(() => { cfg.MapBase = (double[])fb.Clone(); cfg.MapD = fd; cfg.MapUsable = fu; cfg.MapGlare = fg; cfg.MapGlareLimit = fl; cfg.MapWhere = Where(); SaveSoon(); }));
                    }
                    else { d = cfg.MapD; usable = cfg.MapUsable; glareMap = cfg.MapGlare; }

                    // key side: as asked, or the side the room already lights (so the light looks motivated)
                    int keyZone = keySide == "left" ? 0 : keySide == "right" ? 1 : (baseZ[0] >= baseZ[1] ? 0 : 1);

                    // plan, apply, measure, correct the model with what the camera actually saw, plan again
                    string[] tints = null; double[] plan = null, z = null, predicted = null;
                    double budget = glareLimit;
                    for (int round = 0; round < 6; round++)
                    {
                        say(string.Format("{0}: shaping the light (round {1})...", style.Name, round + 1));
                        plan = LightPlanner.Plan(baseZ, d, usable, style, keyZone, out tints, glareMap, budget);
                        var eff = plan.Select((v, i) => v * LightPlanner.Lum(tints[i])).ToArray();
                        predicted = LightPlanner.Predict(baseZ, d, eff);
                        panel(plan, tints); Thread.Sleep(1400);
                        var m = shoot(); z = rel(m);
                        int gotGlare = m.Glare - m0.Glare;
                        log.AppendLine(string.Format("Round {0}: lens glare {1} (limit {2}).", round + 1, gotGlare, glareLimit));
                        if (gotGlare >= glareLimit && round < 5)
                        {   // the strips together still flare the glasses: drop the one adding the most glare, tighten the budget
                            var lit = Enumerable.Range(0, PanelN).Where(i => usable[i] && plan[i] > 0.01).ToList();
                            if (lit.Count > 0)
                            {
                                int worst = lit.OrderByDescending(i => plan[i] * (glareMap[i] + 1)).First();
                                usable = (bool[])usable.Clone(); usable[worst] = false;
                                log.AppendLine("Dropped " + AreaNames[worst] + ": glare on your glasses with the others on.");
                            }
                            budget *= 0.7;
                            continue;
                        }
                        // the model is linear; nudge the black-screen baseline by the miss so the next plan lands closer
                        double err = 0;
                        for (int j = 0; j < 4; j++) { err += Math.Abs(Math.Log(Math.Max(0.01, z[j]) / Math.Max(0.01, predicted[j]))); baseZ[j] += (z[j] - predicted[j]) * 0.8; }
                        if (err < 0.12) break;
                    }

                    try { File.AppendAllText(System.IO.Path.Combine(appDir, "autolight.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " PLAN" + Environment.NewLine +
                        string.Join(Environment.NewLine, log.ToString().Split('\n').Where(l => l.StartsWith("Round") || l.StartsWith("Dropped")).Select(l => l.TrimEnd())) + Environment.NewLine +
                        "  levels " + string.Join(" ", plan.Select(v => (v * 100).ToString("0"))) + Environment.NewLine); } catch { }

                    // white balance for the style's skin tone
                    Func<LightMeas, double> rb = q => q.FaceR / Math.Max(1, q.FaceB);
                    double bestWb = -1, bestErr = double.MaxValue, gotRb = 0;
                    foreach (double cand in new double[] { 3400, 4000, 4600, 5200, 5800, 6400 })
                    {
                        say(string.Format("{0}: colour, trying white balance {1:0} K...", style.Name, cand));
                        SendSync(string.Format(CultureInfo.InvariantCulture, "camset wb={0}", cand)); Thread.Sleep(1100);
                        var mw = shoot(); double e2 = Math.Abs(rb(mw) - style.SkinRB);
                        if (e2 < bestErr) { bestErr = e2; bestWb = cand; gotRb = rb(mw); }
                    }
                    SendSync(string.Format(CultureInfo.InvariantCulture, "camset wb={0}", bestWb)); Thread.Sleep(900);
                    var mf = shoot();

                    double[] fplan = plan; string[] ftints = tints; double fwb = bestWb;
                    Dispatcher.Invoke(new Action(() =>
                    {
                        cfg.ScreenLight = true; cfg.PanelLevels = fplan; cfg.PanelColors = ftints;
                        cfg.CamExposure = "auto"; cfg.CamWhiteBalance = fwb.ToString(CultureInfo.InvariantCulture);
                        SaveSoon();
                    }));
                    var sb = new StringBuilder();
                    sb.AppendLine(string.Format("{0} done: {1}.", style.Name, style.About));
                    sb.AppendLine(string.Format("Got {0}.", LightPlanner.Describe(z, keyZone)));
                    sb.AppendLine(string.Format("Aimed for key:fill {0:0.0}:1, top:bottom {1:0.00}, face {2:0.00}x the room. Key from {3}.",
                        style.KeyFill, style.TopBottom, style.FaceRoom, keyZone == 0 ? "your right (picture-left)" : "your left (picture-right)"));
                    sb.AppendLine(string.Format("Face {0:0}/255. Skin red/blue {1:0.00} (style aims for {2:0.00}); white balance locked at {3:0} K.", mf.FaceY, gotRb, style.SkinRB, fwb));
                    double gotKF = z[keyZone] / Math.Max(0.01, z[1 - keyZone]);
                    bool allOff = fplan.All(v => v <= 0.01);
                    if (allOff)
                        sb.AppendLine(string.Format("The screen stays dark: the room already gives this look ({0}) and your face is lit well enough.", LightPlanner.Describe(baseZ, keyZone)));
                    else if (Enumerable.Range(0, PanelN).Where(i => fplan[i] > 0.01).All(i => d[i * 4 + keyZone] < d[i * 4 + 1 - keyZone]))
                        sb.AppendLine(string.Format("The room light on {0} is the key; the screen lifts your face and fills the shadow side softly.", keyZone == 0 ? "your right" : "your left"));
                    if (style.KeyFill > 1.3 && gotKF < style.KeyFill * 0.8)
                        sb.AppendLine(string.Format("Contrast is {0:0.0}:1 of the style's {1:0.0}:1. Something lights your shadow side ({2}): the screen can only add light. Black out or turn away anything bright on {3} (a laptop screen, a window, a lamp), or make the key light on {4} stronger, then press Apply style.{5}",
                            gotKF, style.KeyFill, keyZone == 0 ? "your left" : "your right", keyZone == 0 ? "your left" : "your right", keyZone == 0 ? "your right" : "your left",
                            cfg.BlackoutAll ? "" : " Menu > Black out all screens blacks out the laptop during takes."));
                    sb.AppendLine("Screen areas:");
                    for (int i = 0; i < PanelN; i++)
                        sb.AppendLine(string.Format("  {0,-19} {1}", AreaNames[i], !usable[i] ? "off (glare / reflection / no effect)" : fplan[i] <= 0.01 ? "off" : string.Format("{0:0}%  {1}", fplan[i] * 100, ftints[i])));
                    if (log.Length > 0) { sb.AppendLine(); sb.Append(log); }
                    result = sb.ToString();
                }
                catch (Exception ex)
                {
                    result = "Auto light stopped: " + ex.Message;
                    SendSync("camset exp=auto wb=" + cfg.CamWhiteBalance);
                }
                finally
                {
                    autoLightRunning = false;
                    string text = result;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        panelOverride = null; panelColorsOverride = null; ShowPanel(cfg.ScreenLight ? cfg.PanelLevels : null); status.Text = text;
                        foreach (var w in hidden) { try { w.Show(); } catch { } }
                        KeepStripOnTop();
                        if (done != null) done();
                    }));
                }
            }) { IsBackground = true }.Start();
        }

        void ToggleScreenLight()
        {
            if (!cfg.ScreenLight && cfg.PanelLevels.All(v => v <= 0)) { Toast("Run Auto light first (K, then Auto light)"); return; }
            cfg.ScreenLight = !cfg.ScreenLight; ShowPanel(cfg.ScreenLight ? cfg.PanelLevels : null); SaveSoon();
            Toast(cfg.ScreenLight ? "Screen light on for takes" : "Screen light off (screen stays black during takes)");
        }

        void ResetCamera()
        {
            cfg.CamExposure = "auto"; cfg.CamWhiteBalance = "auto"; SaveSoon();
            if (rec.InitCamera != null) rec.Send("camset exp=auto wb=auto", null);
            Toast("Camera back to automatic exposure and white balance");
        }

        void ToggleBlackout()
        {
            cfg.Blackout = !cfg.Blackout; ApplyBlackout(); SaveSoon();
            Toast(cfg.Blackout ? "Screen black until you press L again" : (cfg.BlackoutTakes ? "Blackout only during takes" : "Blackout off"));
        }

        void ToggleHelp()
        {
            var b = (Border)help.Tag;
            b.Visibility = b.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }

        void ToggleCalibrate()
        {
            if (calibBox.Visibility == Visibility.Visible) { calibBox.Visibility = Visibility.Collapsed; SaveSettings(); Toast("Position saved"); return; }
            // snap to the top edge of the screen the strip is on
            var r = PxRect();
            SetWindowPos(hwnd, IntPtr.Zero, r.L, MyScreen().Bounds.Y, 0, 0, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE);
            calibBox.Visibility = Visibility.Visible;
        }

        void TogglePreview()
        {
            if (preview != null) { ClosePreview(); return; }
            if (state != State.Idle) { Toast("Preview is off during a take (keep your eyes up)"); return; }
            preview = new Window { Title = "Camera and framing", Width = 540, Height = 430, Topmost = true, WindowStyle = WindowStyle.ToolWindow,
                Background = Brushes.Black, ShowInTaskbar = false };
            previewImg = new Image { Stretch = Stretch.Uniform };
            previewImg2 = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(4, 0, 0, 0) };
            var g = new Grid(); g.Children.Add(previewImg);
            var pics = new Grid();
            pics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
            var g2 = new Grid(); g2.Children.Add(previewImg2);
            g2.Children.Add(new TextBlock { Text = "Second camera", Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)), Padding = new Thickness(6, 2, 6, 2),
                FontSize = 12, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 4, 0, 0) });
            Grid.SetColumn(g2, 1); pics.Children.Add(g); pics.Children.Add(g2);
            Action showCam2 = () =>
            {
                bool two = usedCamera2 != null;
                if (two == (pics.ColumnDefinitions[1].Width.Value > 0)) return;
                pics.ColumnDefinitions[1].Width = two ? new GridLength(0.75, GridUnitType.Star) : new GridLength(0);
                if (preview != null)
                {
                    preview.Width = two ? 900 : 540;
                    // the wider window must not hang off the screen's edge
                    IntPtr ph2 = new WindowInteropHelper(preview).Handle; RECT pr2; GetWindowRect(ph2, out pr2);
                    var wa = System.Windows.Forms.Screen.FromHandle(ph2).WorkingArea;
                    if (pr2.R > wa.Right) SetWindowPos(ph2, IntPtr.Zero, Math.Max(wa.Left, pr2.L - (pr2.R - wa.Right)), pr2.T, 0, 0, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE);
                }
                if (!two) previewImg2.Source = null;
            };
            var label = new TextBlock { Text = "Starting camera...", Foreground = Dim, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            g.Children.Add(label);
            previewLabel = label;
            // the camera is chosen here, beside its picture: pick one and the picture changes
            var uiF = new FontFamily("Segoe UI");
            var camBox = new ComboBox { MinWidth = 250, Margin = new Thickness(8, 0, 8, 0), FontFamily = uiF, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Which camera records your takes" };
            var qBox = new ComboBox { Width = 78, FontFamily = uiF, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Picture size of the takes" };
            foreach (string q in new[] { "1080", "720" }) qBox.Items.Add(new ComboBoxItem { Content = q + "p", Tag = q, IsSelected = cfg.Quality == q });
            var camHint = new TextBlock { FontFamily = uiF, FontSize = 12.5, Foreground = Current, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 10, 7) };
            var camRow = new DockPanel { Margin = new Thickness(10, 7, 10, 6), LastChildFill = false };
            camRow.Children.Add(new TextBlock { Text = "Camera", FontFamily = new FontFamily("Segoe UI Semibold"), FontSize = 13.5, Foreground = Future, VerticalAlignment = VerticalAlignment.Center });
            camRow.Children.Add(camBox); camRow.Children.Add(qBox);
            var cam2Box = new ComboBox { MinWidth = 250, Margin = new Thickness(8, 0, 8, 0), FontFamily = uiF, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "A second camera recorded with every take, for cuts to another angle" };
            var cam2Row = new DockPanel { Margin = new Thickness(10, 0, 10, 6), LastChildFill = false };
            cam2Row.Children.Add(new TextBlock { Text = "Second camera", FontFamily = new FontFamily("Segoe UI Semibold"), FontSize = 13.5, Foreground = Future, VerticalAlignment = VerticalAlignment.Center });
            cam2Row.Children.Add(cam2Box);
            var top = new StackPanel { Background = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x16)) };
            top.Children.Add(camRow); top.Children.Add(cam2Row); top.Children.Add(camHint);
            var root = new DockPanel(); DockPanel.SetDock(top, Dock.Top); root.Children.Add(top); root.Children.Add(pics);
            preview.Content = root;
            bool filling = false; string shown = null;
            Action fillCams = () => WithCameras(on =>
            {
                if (preview == null) return;
                var gone = MissingCameras(on);
                // a camera was plugged in or pulled out: move to the one that should be showing
                string want = on.Contains(cfg.Camera) ? cfg.Camera : (on.Count > 0 ? on[0] : null);
                if (want != null && usedCamera != null && usedCamera != want && state == State.Idle) ReopenCamera();
                string sig = string.Join("|", on) + "#" + string.Join("|", gone) + "#" + cfg.Camera + "#" + cfg.Camera2;
                if (sig == shown) return;
                // the second camera was plugged in or pulled out: open the cameras again
                if (shown != null && cfg.Camera2.Length > 0 && on.Contains(cfg.Camera2) != (usedCamera2 != null) && state == State.Idle) ReopenCamera();
                shown = sig; filling = true; camBox.Items.Clear();
                cam2Box.Items.Clear();
                cam2Box.Items.Add(new ComboBoxItem { Content = "None: record one camera", Tag = "", IsSelected = cfg.Camera2.Length == 0 });
                foreach (string n in on) if (n != cfg.Camera) cam2Box.Items.Add(new ComboBoxItem { Content = n, Tag = n, IsSelected = n == cfg.Camera2 });
                if (cfg.Camera2.Length > 0 && !on.Contains(cfg.Camera2)) cam2Box.Items.Add(new ComboBoxItem { Content = cfg.Camera2 + "   (not connected)", Tag = cfg.Camera2, IsEnabled = false, IsSelected = true });
                cam2Row.Visibility = on.Count > 1 || cfg.Camera2.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                foreach (string n in on) camBox.Items.Add(new ComboBoxItem { Content = n, Tag = n, IsSelected = n == cfg.Camera });
                foreach (string n in gone) camBox.Items.Add(new ComboBoxItem { Content = n + "   (not connected)", Tag = n, IsEnabled = false, IsSelected = n == cfg.Camera });
                filling = false;
                camHint.Text = on.Count == 0 ? "No camera is connected. Plug one in and it appears here."
                    : !on.Contains(cfg.Camera) ? "\"" + cfg.Camera + "\" is not connected, so this is " + on[0] + ". Plug it in and the picture switches to it."
                    : gone.Count > 0 ? gone[0] + " is not connected. Plug it in and you can pick it here."
                    : on.Count == 1 ? "This is the only camera connected. Plug in another and it appears in this list."
                    : cfg.Camera2.Length > 0 && on.Contains(cfg.Camera2) ? "Both cameras record every take. Tick the lines to say into the second one: menu, Script, Pick the lines for the second camera."
                    : "Pick a camera and the picture below changes to it. A second camera records the same take from another angle.";
            });
            camBox.SelectionChanged += (s, e) =>
            {
                var it = camBox.SelectedItem as ComboBoxItem;
                if (filling || it == null || (string)it.Tag == cfg.Camera) return;
                SetCamera((string)it.Tag);
            };
            cam2Box.SelectionChanged += (s, e) =>
            {
                var it = cam2Box.SelectedItem as ComboBoxItem;
                if (filling || it == null || (string)it.Tag == cfg.Camera2) return;
                SetCamera2((string)it.Tag);
            };
            qBox.SelectionChanged += (s, e) =>
            {
                var it = qBox.SelectedItem as ComboBoxItem;
                if (it == null || (string)it.Tag == cfg.Quality) return;
                cfg.Quality = (string)it.Tag; SaveSoon(); ReopenCamera();
            };
            camListTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            camListTimer.Tick += (s, e) => { if (!camBox.IsDropDownOpen && state == State.Idle) fillCams(); };
            camListTimer.Start(); fillCams();
            preview.Closed += (s, e) => { if (previewTimer != null) previewTimer.Stop(); camListTimer.Stop(); previewLabel = null; preview = null; };
            preview.Show();
            {   // beside the strip, on the same screen
                var r = PxRect(); var area = MyScreen().WorkingArea;
                IntPtr ph = new WindowInteropHelper(preview).Handle;
                RECT pr; GetWindowRect(ph, out pr);
                int pw = pr.R - pr.L;
                int x = r.R + 10 + pw <= area.Right ? r.R + 10 : r.L - pw - 10;
                SetWindowPos(ph, IntPtr.Zero, x, r.T, 0, 0, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE);
            }
            string jpg = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_frame.jpg");
            string jpg2 = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "teleprompter_frame2.jpg");
            Action snap = null;
            snap = () =>
            {
                if (preview == null || state != State.Idle) return;
                rec.Send("snap " + jpg, reply =>
                {
                    if (preview == null) return;
                    if (reply.StartsWith("ok"))
                    {
                        try
                        {
                            var bi = new BitmapImage();
                            bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = new MemoryStream(File.ReadAllBytes(jpg)); bi.EndInit();
                            previewImg.Source = bi; label.Text = "";
                        }
                        catch { }
                    }
                    else label.Text = reply;
                    showCam2();
                    if (usedCamera2 == null) { previewTimer.Start(); return; }
                    rec.Send("snap2 " + jpg2, reply2 =>
                    {
                        if (preview == null) return;
                        if (reply2.StartsWith("ok"))
                        {
                            try
                            {
                                var bi2 = new BitmapImage();
                                bi2.BeginInit(); bi2.CacheOption = BitmapCacheOption.OnLoad; bi2.StreamSource = new MemoryStream(File.ReadAllBytes(jpg2)); bi2.EndInit();
                                previewImg2.Source = bi2;
                            }
                            catch { }
                        }
                        previewTimer.Start();
                    });
                });
            };
            previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            previewTimer.Tick += (s, e) => { previewTimer.Stop(); snap(); };
            string key = CamKey();
            if (rec.InitCamera == key) snap();
            else EnsureCamera(snap, err => label.Text = "Camera failed: " + err);
        }

        void ClosePreview() { if (preview != null) { var p = preview; preview = null; p.Close(); } }

        // ---------------------------------------------------------- keys
        void OnKey(object sender, KeyEventArgs e)
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            Key k = e.Key == Key.System ? e.SystemKey : e.Key;
            if (HandleKey(k, ctrl)) e.Handled = true;
        }

        // Also reachable from other programs: PostMessage(hwnd, WM_APP+1, virtualKey, ctrl ? 1 : 0)
        // (a Stream Deck, foot pedal or script can drive the prompter this way).
        bool HandleKey(Key k, bool ctrl)
        {
            bool handled = true;
            if (ctrl)
            {
                if (k == Key.V) PasteScript();
                else if (k == Key.Q) Close();
                else if (k == Key.OemPlus || k == Key.Add) SetFont(cfg.FontSize + 4);
                else if (k == Key.OemMinus || k == Key.Subtract) SetFont(cfg.FontSize - 4);
                else if (k == Key.Down) StripLines(1);
                else if (k == Key.Up) StripLines(-1);
                else handled = false;
                return handled;
            }
            if (calibBox.Visibility == Visibility.Visible && (k == Key.Enter || k == Key.C)) { ToggleCalibrate(); return true; }
            switch (k)
            {
                case Key.Space: StartPause(); break;
                case Key.Home: Restart(); break;
                case Key.Escape: case Key.End: StopTake(); break;
                case Key.B: MarkBad(); break;
                case Key.M: Mark(); break;
                case Key.V: SetMode(cfg.Mode == "voice" ? "speed" : cfg.Mode == "speed" ? "manual" : "voice"); break;
                case Key.Up: if (cfg.Mode == "speed" && state == State.Running) Speed(5); else StepLines(-1); break;
                case Key.Down: if (cfg.Mode == "speed" && state == State.Running) Speed(-5); else StepLines(1); break;
                case Key.PageUp: case Key.Left: StepSentence(-1); break;
                case Key.PageDown: case Key.Right: StepSentence(1); break;
                case Key.OemPlus: case Key.Add: SetFont(cfg.FontSize + 4); break;
                case Key.OemMinus: case Key.Subtract: SetFont(cfg.FontSize - 4); break;
                case Key.R: ToggleRecord(); break;
                case Key.P: TogglePreview(); break;
                case Key.O: OpenScript(); break;
                case Key.E: EditScript(); break;
                case Key.C: ToggleCalibrate(); break;
                case Key.X: ToggleMirror(); break;
                case Key.F: ToggleFocus(); break;
                case Key.L: ToggleBlackout(); break;
                case Key.K: LightCheck(); break;
                case Key.S: if (lightWin != null && applyBtn != null && applyBtn.IsEnabled) applyBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); else handled = false; break;
                case Key.A: if (lightWin != null && autoBtn != null && autoBtn.IsEnabled) autoBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); else handled = false; break;
                case Key.T: OpenTakesFolder(); break;
                case Key.G: OpenLook(); break;
                case Key.D: TogglePodcast(); break;
                case Key.N: OpenSoundCheck(); break;
                case Key.F1: case Key.OemQuestion: ToggleHelp(); break;
                case Key.H: WindowState = WindowState.Minimized; break;
                case Key.F5: StartPause(); break;   // some clickers send F5 to start a show
                default: handled = false; break;
            }
            return handled;
        }

        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) { SetFont(cfg.FontSize + (e.Delta > 0 ? 2 : -2)); e.Handled = true; return; }
            base.OnPreviewMouseWheel(e);
        }

        // ---------------------------------------------------------- shutdown
        void Shutdown()
        {
            CompositionTarget.Rendering -= Tick;
            if (take != null && take.Recording) { rec.Send("stop", null); WriteCam2Info(take, (DateTime.Now - take.RecStart).TotalSeconds); LogTake(take, take.File, (DateTime.Now - take.RecStart).TotalSeconds, 0); }
            take = null;
            ClosePreview();
            foreach (var w in blackouts) w.Close();
            blackouts.Clear();
            SaveSettings();
            StopVoice();
            if (hwnd != IntPtr.Zero) for (int i = 1; i <= 11; i++) UnregisterHotKey(hwnd, i);
            rec.Quit();
        }
    }

    public static class App
    {
        public static void Run(string appDir, string scriptArg)
        {
            var app = new Application();
            app.DispatcherUnhandledException += (s, e) =>
            {
                try { File.AppendAllText(System.IO.Path.Combine(appDir, "error.log"), DateTime.Now.ToString("s") + " " + e.Exception + "\r\n"); } catch { }
                MessageBox.Show(e.Exception.Message + "\n\nDetails in error.log", "Teleprompter", MessageBoxButton.OK, MessageBoxImage.Warning);
                e.Handled = true;
            };
            app.Run(new PrompterWindow(appDir, scriptArg));
        }
    }
}
