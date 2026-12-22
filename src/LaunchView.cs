// Copyright 2026 Paolo Bonaccorsi (somehippie), https://github.com/somehippie/privacy-curtain
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace ClaudeCurtain
{
    /// <summary>
    /// The launcher's dialog, in the curtain's design language (the ground, type scale and tones of the curtain
    /// and of "While you were away"): how long the curtain stays up, as a large figure over a row of choices
    /// (No limit, then 1, 2, 4, 8 and 12 hours) and the time it will close; a choice of Claude Code Remote Control (Off, Session or Server; it
    /// was an on/off switch for server mode), with lines on what the choice does and why it starts where it
    /// does; and the two buttons. No limit is the default so plainly that the other choices wait behind one
    /// button, "Set a time limit", in the row they fill once shown, so the window never changes size. Under the
    /// modes, "Update Claude Code first" (on unless the launcher says otherwise) runs claude update before
    /// Session or Server; it is greyed out on Off. curtain-launch.ps1 writes what it knows into a small file and runs
    /// "ClaudeCurtain.exe --ask-launch &lt;file&gt;"; the answer comes back in the same file, with exit code 0 to
    /// raise the curtain and Cancelled otherwise. Everything works from the keyboard: the arrow keys move along
    /// the choices, 0 is No limit and 1, 2, 4 or 8 pick those hours, showing the row (left and right pick the mode while it has
    /// the focus), Tab moves, Space presses the focused button, ticks the box or moves to the next
    /// mode, Enter raises, Esc cancels. The focused part is always ringed. The window has no frame; it can be
    /// dragged by its ground.
    /// </summary>
    internal sealed class LaunchView : Form
    {
        public const int Cancelled = 20;   // the exit code when the dialog is closed without raising the curtain
        public const int NoLimit = 0;      // Hours for a curtain with no timer
        internal static readonly Color Ground = Color.FromArgb(14, 14, 13);
        internal static readonly int[] Presets = { NoLimit, 1, 2, 4, 8, 12 };

        /// <summary>What the launcher starts before the curtain goes up. Session and Server update Claude Code first while UpdateFirst is on.</summary>
        internal enum RemoteMode { Off, Session, Server }
        private static readonly string[] ModeNames = { "Off", "Session", "Server" };
        private static readonly string[] ModeLines =
        {
            "Starts no Remote Control.",
            "Opens one session to drive from your phone. If it ends, you can't start another.",
            "Starts server mode, so you can start new sessions here from your phone.",
        };
        internal const string ExpandText = "Set a time limit";
        internal const string UpdateText = "Update Claude Code first";
        private static readonly Color Dim = Color.FromArgb(92, 89, 84);   // a part greyed out: there, but not for now

        internal int Hours;               // one of Presets; NoLimit (0) for no timer
        internal RemoteMode Mode;         // the Remote Control choice
        internal bool UpdateFirst;        // run claude update before Session or Server starts
        internal bool TimesShown;         // the row of choices shows; until then, "Set a time limit" stands in its place
        internal readonly bool RemoteAvailable;
        private readonly string note;

        private enum Part { None, Hours, Chip, Expand, Mode, Update, Cancel, Raise }
        private Part focus = Part.Hours, hover = Part.None, pressed = Part.None;
        private int hoverChip = -1, pressedChip = -1;

        // The layout, in window pixels (Arrange).
        private float st4, st6, st65;
        private CurtainPainter.Face fLabel, fHero, fBody, fNote, fButton, fChip;
        private readonly List<CurtainPainter.Face> faces = new List<CurtainPainter.Face>();
        private float track, pad, contentW, labelBase, heroBase, closesBase, modeLabelBase, noteBase, notePitch, tickGap;
        private RectangleF heroBox, expandBox, modeBox, updateBox, checkBox, cancelBox, raiseBox;
        private readonly RectangleF[] chipBoxes = new RectangleF[Presets.Length];
        private readonly RectangleF[] modeBoxes = new RectangleF[3];
        private RectangleF rule;
        private readonly List<string>[] noteLines = { new List<string>(), new List<string>(), new List<string>() };   // per mode
        private const int MaxNoteLines = 4;
        private string closes = "";
        private readonly Timer minute = new Timer();

        public LaunchView(int hours, string remote, string note, Size testScreen, bool updateFirst = true)
        {
            Hours = Snap(hours);
            TimesShown = Hours != NoLimit;
            RemoteAvailable = !string.Equals(remote, "unavailable", StringComparison.OrdinalIgnoreCase);
            Mode = RemoteAvailable ? ParseMode(remote) : RemoteMode.Off;
            UpdateFirst = updateFirst;
            this.note = (note ?? "").Trim();

            Rectangle bounds = new Rectangle(0, 0, 1920, 1080), work = bounds;
            try { bounds = Screen.PrimaryScreen.Bounds; work = Screen.PrimaryScreen.WorkingArea; } catch { }
            if (testScreen.Width > 0 && testScreen.Height > 0) { bounds = new Rectangle(Point.Empty, testScreen); work = bounds; }

            Text = "Privacy Curtain";
            AccessibleName = "Raise the privacy curtain";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            TopMost = true;
            KeyPreview = true;
            BackColor = Ground;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            try { Icon = Icon.ExtractAssociatedIcon(Options.ExePath); } catch { }

            Arrange(bounds.Height);
            // Across the middle; down, on the golden section (a little above the middle), like the curtain.
            Location = new Point(work.X + (work.Width - Width) / 2,
                                 work.Y + (int)Math.Round((work.Height - Height) / (1 + CurtainPainter.Phi)));
            UpdateCloses();
            Describe();

            minute.Interval = 1000;
            minute.Tick += delegate { if (UpdateCloses()) Invalidate(); };
            minute.Start();
            MouseWheel += (s, e) => { if (heroBox.Contains(e.Location) || focus == Part.Hours) Step(e.Delta > 0 ? 1 : -1); };
        }

        private bool quiet;   // tests only: shown without taking the focus
        protected override bool ShowWithoutActivation { get { return quiet; } }

        /// <summary>
        /// Tests only: one key as the dialog would take it (a digit, + or - for the next or previous choice, s for the next mode as Space gives it,
        /// o / e / v for Off / sEssion / serVer, t for "Set a time limit", u to tick or untick "Update Claude Code first", r to raise, x to cancel).
        /// </summary>
        internal void Feed(char ch)
        {
            if (ch >= '0' && ch <= '9') TypeDigit(ch - '0');
            else if (ch == '+') Step(1);
            else if (ch == '-') Step(-1);
            else if (ch == 's') NextMode(1, true);
            else if (ch == 'o') SetMode(RemoteMode.Off);
            else if (ch == 'e') SetMode(RemoteMode.Session);
            else if (ch == 'v') SetMode(RemoteMode.Server);
            else if (ch == 't') ShowTimes();
            else if (ch == 'u') ToggleUpdate();
            else if (ch == 'r') Raise();
            else if (ch == 'x') CancelDialog();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ClassStyle |= 0x00020000;   // CS_DROPSHADOW: a soft shadow, as a frameless window has no frame to show its edge
                return p;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                minute.Dispose();
                foreach (CurtainPainter.Face f in faces) f.Font.Dispose();
                faces.Clear();
            }
            base.Dispose(disposing);
        }

        // ------------------------------------------------------------------ what the launcher reads back

        /// <summary>Reads the launcher's request, shows the dialog (or draws it into --render-preview's file), answers.</summary>
        public static int Run(Options o)
        {
            int hours = NoLimit;
            string remote = "off", text = "";
            bool update = true;
            try
            {
                foreach (string raw in File.ReadAllLines(o.LaunchFile, Encoding.UTF8))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw.Substring(0, eq).Trim().ToLowerInvariant(), value = raw.Substring(eq + 1).Trim();
                    if (key == "hours")
                    {
                        double h;
                        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out h)) hours = (int)Math.Round(h);
                    }
                    else if (key == "remote") remote = value;
                    else if (key == "note") text = value;
                    else if (key == "update") update = ParseOnOff(value, true);
                }
            }
            catch { return ExitCode.Error; }
            Size testScreen = SummaryView.ParseScreen(o.TestScreen);
            if (testScreen.Width < 0) return ExitCode.Usage;

            Application.EnableVisualStyles();
            using (LaunchView view = new LaunchView(hours, remote, text, testScreen, update))
            {
                if (!string.IsNullOrEmpty(o.PreviewFile)) { view.RenderTo(o.PreviewFile); return ExitCode.Ok; }
                if (!string.IsNullOrEmpty(o.TestKeys))
                {
                    // Tests only: off screen and without the focus, the given keys are fed to the dialog itself (never
                    // typed into whatever window is in front), and it gives up after 10 s rather than wait forever.
                    view.quiet = true;
                    view.Location = new Point(-32000, -32000);
                    Timer feed = new Timer { Interval = Math.Max(1, o.TestKeysAfter * 1000) };
                    feed.Tick += delegate { feed.Stop(); foreach (char ch in o.TestKeys) view.Feed(ch); };
                    Timer limit = new Timer { Interval = 10000 };
                    limit.Tick += delegate { limit.Stop(); view.CancelDialog(); };
                    view.Shown += delegate { feed.Start(); limit.Start(); };
                }
                else view.Shown += delegate { view.Activate(); };
                Application.Run(view);
                if (view.DialogResult != DialogResult.OK) return Cancelled;
                int chosen = view.Hours;
                File.WriteAllLines(o.LaunchFile, new[]
                {
                    "hours=" + chosen.ToString(CultureInfo.InvariantCulture),
                    "remote=" + ModeWord(view.Mode),
                    "update=" + (view.UpdateFirst ? "on" : "off"),
                }, new UTF8Encoding(false));
                return ExitCode.Ok;
            }
        }

        /// <summary>The launcher's on or off: off, 0, false or no is off; on, 1, true or yes is on; anything else is the default.</summary>
        internal static bool ParseOnOff(string word, bool fallback)
        {
            switch ((word ?? "").Trim().ToLowerInvariant())
            {
                case "off": case "0": case "false": case "no": return false;
                case "on": case "1": case "true": case "yes": return true;
                default: return fallback;
            }
        }

        /// <summary>The dialog for a sample launch, as an image (the README's picture).</summary>
        internal static void RenderSample(string file, int w, int h)
        {
            using (LaunchView view = new LaunchView(NoLimit, "server", "", new Size(w, h)))
                view.RenderTo(file);
        }

        /// <summary>
        /// The launcher's word for a mode: off, session or server. "on", from older launchers, is
        /// server mode, as the switch was; anything unknown is off.
        /// </summary>
        internal static RemoteMode ParseMode(string word)
        {
            switch ((word ?? "").Trim().ToLowerInvariant())
            {
                case "server": case "on": return RemoteMode.Server;
                case "session": return RemoteMode.Session;
                default: return RemoteMode.Off;
            }
        }

        internal static string ModeWord(RemoteMode m)
        {
            return m == RemoteMode.Server ? "server" : m == RemoteMode.Session ? "session" : "off";
        }

        internal void RenderTo(string file)
        {
            using (Bitmap b = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(b)) PaintContent(g);
                b.Save(file, ImageFormat.Png);
            }
        }

        // ------------------------------------------------------------------ layout

        private CurtainPainter.Face Face(string family, float px)
        {
            CurtainPainter.Face f = CurtainPainter.MakeFace(family, px);
            faces.Add(f);
            return f;
        }

        /// <summary>Positions everything from the screen's height, on the curtain's type scale, and sizes the window.</summary>
        private void Arrange(int screenHeight)
        {
            CurtainPainter.PickFamilies();
            // The curtain's unit, a little under: this is read up close. It was 0.8 until the text read thin on a
            // 1440p screen; now 0.9, with the labels, chips and buttons in SemiBold, the figure in
            // SemiLight and the notes a tone lighter.
            float su = Math.Max(48f, screenHeight / 9f) * 0.9f;
            float c = su * CurtainPainter.ClockPerUnit;
            Func<double, float> st = k => (float)(c / Math.Pow(CurtainPainter.Phi, k));
            st4 = st(4); st6 = st(6); st65 = st(6.5);
            fLabel = Face(CurtainPainter.famStrong, st(6));
            fHero = Face(CurtainPainter.famSemi, st(2.5));
            fBody = Face(CurtainPainter.famRegular, st(5.5));
            fNote = Face(CurtainPainter.famRegular, st(6));
            fButton = Face(CurtainPainter.famStrong, st(5.5));
            fChip = Face(CurtainPainter.famStrong, st(6));
            track = fLabel.Font.Size * 0.14f;
            pad = (float)Math.Round(st(3.5));
            contentW = (float)Math.Round(su * 3.4f);
            float x = pad;

            using (Bitmap probe = new Bitmap(1, 1))
            using (Graphics m = Graphics.FromImage(probe))
            {
                m.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                labelBase = pad + fLabel.CapHeight;

                // The figure (the hours and their unit, or "No limit") and when the curtain will close.
                heroBase = (float)Math.Round(labelBase + st(4.5) + fHero.CapHeight);
                float figureW = Math.Max(CurtainPainter.Measure(m, "12", fHero.Font, 0) + st(6) + CurtainPainter.Measure(m, "HOURS", fLabel.Font, track),
                                         CurtainPainter.Measure(m, ChipText(NoLimit, true), fHero.Font, 0));
                heroBox = new RectangleF(x, heroBase - fHero.CapHeight, Math.Min(contentW, figureW), fHero.CapHeight);
                closesBase = (float)Math.Round(heroBase + st(4.5) + fBody.CapHeight);

                // The choices, one row across: each as wide as its words need, the room left shared out evenly.
                float chipTop = (float)Math.Round(closesBase + st(4.5));
                float chipH = (float)Math.Round(st(4.4));
                float gap = (float)Math.Round(st(6.5));
                float[] need = new float[Presets.Length];
                float needAll = 0;
                for (int i = 0; i < Presets.Length; i++) { need[i] = CurtainPainter.Measure(m, ChipText(Presets[i], false), fChip.Font, 0) + chipH; needAll += need[i]; }
                float spare = Math.Max(0, contentW - gap * (Presets.Length - 1) - needAll) / Presets.Length;
                float cx = x;
                for (int i = 0; i < Presets.Length; i++)
                {
                    float w = i == Presets.Length - 1 ? x + contentW - cx : (float)Math.Floor(need[i] + spare);
                    chipBoxes[i] = new RectangleF(cx, chipTop, w, chipH);
                    cx += w + gap;
                }
                // Until they are asked for, one button stands in their row, shaped like a chip.
                expandBox = new RectangleF(x, chipTop, Math.Min(contentW, (float)Math.Ceiling(CurtainPainter.Measure(m, ExpandText, fChip.Font, 0) + 2 * chipH)), chipH);

                // The accent rule, as on the curtain, between the time and the rest.
                float ruleY = (float)Math.Round(chipTop + chipH + st(4));
                rule = new RectangleF(x, ruleY, (float)Math.Round(c / (CurtainPainter.Phi * CurtainPainter.Phi * CurtainPainter.Phi)), Math.Max(1f, (float)Math.Round(su / 70f)));

                // Remote Control: its heading, the three modes as one segmented control across, the update box
                // under them, and the lines under that (what the chosen mode does, then the launcher's note). The
                // window is sized for the longest of the three, so it never jumps when the mode changes.
                modeLabelBase = (float)Math.Round(ruleY + rule.Height + st(4) + fLabel.CapHeight);
                float modeTop = (float)Math.Round(modeLabelBase + st(5));
                modeBox = new RectangleF(x, modeTop, contentW, chipH);
                float segW = (float)Math.Floor(contentW / 3f);
                for (int i = 0; i < 3; i++)
                    modeBoxes[i] = new RectangleF(x + i * segW, modeTop, i == 2 ? contentW - 2 * segW : segW, chipH);
                float side = (float)Math.Round(fChip.CapHeight * 1.75f);
                float updateTop = (float)Math.Round(modeTop + chipH + st(5));
                tickGap = (float)Math.Round(st(6.5));
                checkBox = new RectangleF(x, updateTop, side, side);
                updateBox = new RectangleF(x, updateTop, side + tickGap + (float)Math.Ceiling(CurtainPainter.Measure(m, UpdateText, fChip.Font, 0)), side);
                notePitch = (float)Math.Round(fNote.Font.Size * 1.45f);
                noteBase = (float)Math.Round(updateTop + side + st(5) + fNote.CapHeight);
                int most = 0;
                for (int i = 0; i < 3; i++)
                {
                    List<string> lines = noteLines[i];
                    lines.Clear();
                    string text = RemoteAvailable ? (ModeLines[i] + " " + note).Trim() : note;
                    foreach (string line in Wrap(m, text, fNote.Font, contentW)) lines.Add(line);
                    if (lines.Count > MaxNoteLines)
                    {
                        lines.RemoveRange(MaxNoteLines, lines.Count - MaxNoteLines);
                        lines[MaxNoteLines - 1] = lines[MaxNoteLines - 1].TrimEnd('.', ' ') + "…";
                    }
                    most = Math.Max(most, lines.Count);
                }
                float below = most > 0 ? noteBase + (most - 1) * notePitch + fNote.Font.Size * 0.3f : updateTop + side;

                // The buttons, at the right.
                float bh = (float)Math.Round(st(4));
                float bpad = (float)Math.Round(st(4.5));
                float raiseW = (float)Math.Round(CurtainPainter.Measure(m, "Raise curtain", fButton.Font, 0) + 2 * bpad);
                float cancelW = (float)Math.Round(CurtainPainter.Measure(m, "Cancel", fButton.Font, 0) + 2 * bpad);
                float btop = (float)Math.Round(below + st(3.5));
                raiseBox = new RectangleF(x + contentW - raiseW, btop, raiseW, bh);
                cancelBox = new RectangleF(raiseBox.X - (float)Math.Round(st(6)) - cancelW, btop, cancelW, bh);

                ClientSize = new Size((int)Math.Ceiling(contentW + 2 * pad), (int)Math.Ceiling(btop + bh + pad));
            }
        }

        /// <summary>Words into lines no wider than width.</summary>
        private static IEnumerable<string> Wrap(Graphics m, string text, Font font, float width)
        {
            if (string.IsNullOrEmpty(text)) yield break;
            string line = "";
            foreach (string word in text.Split(' '))
            {
                if (word.Length == 0) continue;
                string tryLine = line.Length == 0 ? word : line + " " + word;
                if (line.Length > 0 && CurtainPainter.Measure(m, tryLine, font, 0) > width) { yield return line; line = word; }
                else line = tryLine;
            }
            if (line.Length > 0) yield return line;
        }

        // ------------------------------------------------------------------ state

        /// <summary>A choice's words: "No limit" or "4 h" on its chip; "No limit" as the large figure.</summary>
        internal static string ChipText(int hours, bool figure)
        {
            return hours == NoLimit ? "No limit" : hours.ToString(CultureInfo.InvariantCulture) + (figure ? "" : " h");
        }

        /// <summary>The choice for a number of hours: 0, or anything past the longest choice, is No limit; otherwise the longest choice not over it.</summary>
        internal static int Snap(int hours)
        {
            if (hours <= 0 || hours > Presets[Presets.Length - 1]) return NoLimit;
            int pick = Presets[1];
            foreach (int p in Presets) if (p != NoLimit && p <= hours) pick = p;
            return pick;
        }

        /// <summary>Refreshes the "Closes at" line; true when it changed.</summary>
        private bool UpdateCloses()
        {
            string text;
            if (Hours == NoLimit) text = "Stays up until you unlock it";
            else
            {
                DateTime now = DateTime.Now, at = now.AddHours(Hours);
                string day = at.Date == now.Date ? "today" : at.Date == now.Date.AddDays(1) ? "tomorrow" : at.ToString("dddd", CultureInfo.CurrentCulture);
                text = "Closes at " + at.ToString("t", CultureInfo.CurrentCulture) + " " + day;
            }
            bool changed = text != closes;
            closes = text;
            return changed;
        }

        private void Describe()
        {
            AccessibleDescription = (Hours == NoLimit ? "No limit. " : Hours + (Hours == 1 ? " hour. " : " hours. ")) + closes + ". " +
                                    (RemoteAvailable ? "Remote Control: " + ModeNames[(int)Mode] + ". " + ModeLines[(int)Mode] + " " : "") +
                                    (UpdateEnabled ? UpdateText + ": " + (UpdateFirst ? "on. " : "off. ") : "") + note;
        }

        /// <summary>Whether the update box does anything: only when Session or Server will start.</summary>
        internal bool UpdateEnabled { get { return RemoteAvailable && Mode != RemoteMode.Off; } }

        private void Changed()
        {
            UpdateCloses();
            Describe();
            Invalidate();
        }

        /// <summary>A digit typed: 0 is No limit, and 1, 2, 4 or 8 pick those hours; any other does nothing.</summary>
        internal void TypeDigit(int d)
        {
            if (Array.IndexOf(Presets, d) >= 0) Pick(d);
        }

        /// <summary>The next choice along (by 1) or back (by -1), stopping at the ends.</summary>
        internal void Step(int by)
        {
            int at = Math.Max(0, Array.IndexOf(Presets, Hours)) + by;
            Pick(Presets[Math.Max(0, Math.Min(Presets.Length - 1, at))]);
        }

        internal void Pick(int hours)
        {
            Hours = Snap(hours);
            if (Hours != NoLimit) TimesShown = true;   // a time limit is always shown among its choices
            focus = Part.Hours;
            Changed();
        }

        /// <summary>"Set a time limit": the row of choices takes the button's place, and the hours take the focus.</summary>
        internal void ShowTimes()
        {
            TimesShown = true;
            focus = Part.Hours;
            Changed();
        }

        /// <summary>Ticks or unticks "Update Claude Code first"; nothing while it is greyed out.</summary>
        internal void ToggleUpdate()
        {
            if (!UpdateEnabled) return;
            UpdateFirst = !UpdateFirst;
            focus = Part.Update;
            Changed();
        }

        internal void SetMode(RemoteMode m)
        {
            if (!RemoteAvailable) return;
            Mode = m;
            focus = Part.Mode;
            Changed();
        }

        /// <summary>The next mode along (by 1) or back (by -1), stopping at the ends, or round again with wrap (Space).</summary>
        internal void NextMode(int by, bool wrap = false)
        {
            int m = (int)Mode + by;
            m = wrap ? (m % 3 + 3) % 3 : Math.Max(0, Math.Min(2, m));
            SetMode((RemoteMode)m);
        }

        private void Raise()
        {
            DialogResult = DialogResult.OK;
            Close();
        }

        internal void CancelDialog()
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }

        // ------------------------------------------------------------------ keyboard

        private Part[] Order()
        {
            List<Part> order = new List<Part> { Part.Hours };
            if (!TimesShown) order.Add(Part.Expand);
            if (RemoteAvailable) order.Add(Part.Mode);
            if (UpdateEnabled) order.Add(Part.Update);
            order.Add(Part.Cancel);
            order.Add(Part.Raise);
            return order.ToArray();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            bool shift = (keyData & Keys.Shift) != 0;
            switch (key)
            {
                case Keys.Tab:
                {
                    Part[] order = Order();
                    int at = Math.Max(0, Array.IndexOf(order, focus));
                    focus = order[(at + (shift ? order.Length - 1 : 1)) % order.Length];
                    Invalidate();
                    return true;
                }
                case Keys.Enter:
                    if (focus == Part.Cancel) CancelDialog();
                    else if (focus == Part.Expand) ShowTimes();
                    else Raise();
                    return true;
                case Keys.Escape:
                    CancelDialog();
                    return true;
                case Keys.Right: if (focus == Part.Mode) NextMode(1); else Step(1); return true;
                case Keys.Left: if (focus == Part.Mode) NextMode(-1); else Step(-1); return true;
                case Keys.Up: Step(1); return true;
                case Keys.Down: Step(-1); return true;
                case Keys.Home: Pick(Presets[0]); return true;
                case Keys.End: Pick(Presets[Presets.Length - 1]); return true;
                case Keys.Space:
                    if (focus == Part.Mode) NextMode(1, true);
                    else if (focus == Part.Expand) ShowTimes();
                    else if (focus == Part.Update) ToggleUpdate();
                    else if (focus == Part.Cancel) CancelDialog();
                    else if (focus == Part.Raise) Raise();
                    return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            if (e.KeyChar >= '0' && e.KeyChar <= '9') { TypeDigit(e.KeyChar - '0'); e.Handled = true; }
            base.OnKeyPress(e);
        }

        // ------------------------------------------------------------------ mouse

        private Part HitTest(PointF p, out int chip)
        {
            chip = -1;
            if (TimesShown) { for (int i = 0; i < chipBoxes.Length; i++) if (chipBoxes[i].Contains(p)) { chip = i; return Part.Chip; } }
            else if (expandBox.Contains(p)) return Part.Expand;
            if (RemoteAvailable)
                for (int i = 0; i < modeBoxes.Length; i++) if (modeBoxes[i].Contains(p)) { chip = i; return Part.Mode; }
            if (UpdateEnabled && updateBox.Contains(p)) return Part.Update;
            if (cancelBox.Contains(p)) return Part.Cancel;
            if (raiseBox.Contains(p)) return Part.Raise;
            if (heroBox.Contains(p)) return Part.Hours;
            return Part.None;
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            const int WM_NCHITTEST = 0x84, HTCLIENT = 1, HTCAPTION = 2;
            if (m.Msg == WM_NCHITTEST && (int)m.Result == HTCLIENT)
            {
                // The ground drags the window; everything that does something stays a click.
                long lp = m.LParam.ToInt64();
                Point screen = new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
                int chip;
                if (HitTest(PointToClient(screen), out chip) == Part.None) m.Result = (IntPtr)HTCAPTION;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int chip;
            Part p = HitTest(e.Location, out chip);
            if (p != hover || chip != hoverChip) { hover = p; hoverChip = chip; Invalidate(); }
            Cursor = p == Part.None || p == Part.Hours ? Cursors.Default : Cursors.Hand;
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hover = Part.None; hoverChip = -1;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { pressed = HitTest(e.Location, out pressedChip); Invalidate(); }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            int chip;
            Part p = HitTest(e.Location, out chip);
            Part was = pressed;
            int wasChip = pressedChip;
            pressed = Part.None; pressedChip = -1;
            Invalidate();
            if (e.Button == MouseButtons.Left && p == was && chip == wasChip)
            {
                switch (p)
                {
                    case Part.Chip: Pick(Presets[chip]); break;
                    case Part.Expand: ShowTimes(); break;
                    case Part.Mode: SetMode((RemoteMode)chip); break;
                    case Part.Update: ToggleUpdate(); break;
                    case Part.Cancel: CancelDialog(); break;
                    case Part.Raise: Raise(); break;
                    case Part.Hours: focus = Part.Hours; Invalidate(); break;
                }
            }
            base.OnMouseUp(e);
        }

        // ------------------------------------------------------------------ painting

        protected override void OnPaint(PaintEventArgs e)
        {
            try { PaintContent(e.Graphics); }
            catch (Exception ex) { Log.WriteOnce("launch-paint", "launch dialog paint failed: " + ex.Message); }
        }

        internal void PaintContent(Graphics g)
        {
            g.Clear(Ground);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using (Pen border = new Pen(CurtainPainter.RuleColor, 1f))
                g.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);

            Put(g, "RAISE THE CURTAIN", fLabel, CurtainPainter.Tertiary, pad, labelBase, track);

            // The figure: the hours in the clock's tone with their unit after them, or "No limit"; a line under it
            // while the choices have the focus.
            string figure = ChipText(Hours, true);
            float figureW = Wide(g, figure, fHero, 0);
            float ink = InkLeft(figure, fHero);
            Put(g, figure, fHero, CurtainPainter.Time, pad - ink, heroBase, 0);
            if (Hours != NoLimit)
                Put(g, Hours == 1 ? "HOUR" : "HOURS", fLabel, CurtainPainter.Tertiary, pad - ink + figureW + st6, heroBase, track);
            if (focus == Part.Hours)
                Fill(g, CurtainPainter.Secondary, new RectangleF(pad, (float)Math.Round(heroBase + st65), Math.Max(figureW - ink, st4), 2));

            Put(g, closes, fBody, CurtainPainter.Secondary, pad, closesBase, 0);

            if (!TimesShown)
            {
                // "Set a time limit", outlined like a chip that is not chosen.
                bool lit = hover == Part.Expand;
                using (GraphicsPath path = Round(expandBox, expandBox.Height / 2f))
                using (Pen p = new Pen(lit ? CurtainPainter.Tertiary : CurtainPainter.RuleColor, 1f))
                    g.DrawPath(p, path);
                Centered(g, ExpandText, fChip, lit ? CurtainPainter.Primary : CurtainPainter.Secondary, expandBox);
                if (focus == Part.Expand) Ring(g, expandBox, expandBox.Height / 2f);
            }
            for (int i = 0; TimesShown && i < Presets.Length; i++)
            {
                RectangleF r = chipBoxes[i];
                bool on = Hours == Presets[i];
                bool lit = hover == Part.Chip && hoverChip == i;
                using (GraphicsPath path = Round(r, r.Height / 2f))
                {
                    if (on) using (SolidBrush b = new SolidBrush(CurtainPainter.Primary)) g.FillPath(b, path);
                    else using (Pen p = new Pen(lit ? CurtainPainter.Tertiary : CurtainPainter.RuleColor, 1f)) g.DrawPath(p, path);
                }
                string t = ChipText(Presets[i], false);
                float tw = Wide(g, t, fChip, 0);
                Put(g, t, fChip, on ? Ground : lit ? CurtainPainter.Primary : CurtainPainter.Secondary,
                     r.X + (r.Width - tw) / 2f, r.Y + r.Height / 2f + fChip.CapHeight / 2f, 0);
            }

            Fill(g, CurtainPainter.Accent, rule);

            // Remote Control: one outlined track with the chosen mode filled light; greyed out without Claude Code.
            Put(g, "REMOTE CONTROL", fLabel, CurtainPainter.Tertiary, pad, modeLabelBase, track);
            {
                RectangleF r = modeBox;
                using (GraphicsPath path = Round(r, r.Height / 2f))
                using (Pen p = new Pen(CurtainPainter.RuleColor, 1f))
                    g.DrawPath(p, path);
                for (int i = 0; i < modeBoxes.Length; i++)
                {
                    RectangleF seg = RectangleF.Inflate(modeBoxes[i], -3, -3);
                    bool on = RemoteAvailable && (int)Mode == i;
                    bool lit = RemoteAvailable && hover == Part.Mode && hoverChip == i;
                    using (GraphicsPath path = Round(seg, seg.Height / 2f))
                    {
                        if (on) using (SolidBrush b = new SolidBrush(lit ? CurtainPainter.Hero : CurtainPainter.Primary)) g.FillPath(b, path);
                        else if (lit) using (Pen p = new Pen(CurtainPainter.Tertiary, 1f)) g.DrawPath(p, path);
                    }
                    Color segInk = !RemoteAvailable ? CurtainPainter.RuleColor : on ? Ground : lit ? CurtainPainter.Primary : CurtainPainter.Secondary;
                    Centered(g, ModeNames[i], fChip, segInk, modeBoxes[i]);
                }
                if (focus == Part.Mode) Ring(g, r, r.Height / 2f);

                // "Update Claude Code first": a filled box with a tick when on, an outline when off; greyed out
                // while it does nothing (Off, or no Claude Code).
                bool can = UpdateEnabled, litU = can && hover == Part.Update;
                using (GraphicsPath path = Round(checkBox, Math.Max(2f, checkBox.Height * 0.2f)))
                {
                    if (UpdateFirst)
                        using (SolidBrush b = new SolidBrush(!can ? CurtainPainter.RuleColor : litU ? CurtainPainter.Hero : CurtainPainter.Primary)) g.FillPath(b, path);
                    else
                        using (Pen p = new Pen(!can ? CurtainPainter.RuleColor : litU ? CurtainPainter.Primary : CurtainPainter.Tertiary, 1.5f)) g.DrawPath(p, path);
                }
                if (UpdateFirst)
                {
                    float s = checkBox.Width, bx = checkBox.X, by = checkBox.Y;
                    using (Pen tick = new Pen(can ? Ground : Dim, Math.Max(1.5f, s * 0.13f)))
                    {
                        tick.StartCap = LineCap.Round; tick.EndCap = LineCap.Round; tick.LineJoin = LineJoin.Round;
                        g.DrawLines(tick, new[] { new PointF(bx + s * 0.25f, by + s * 0.52f), new PointF(bx + s * 0.43f, by + s * 0.70f), new PointF(bx + s * 0.76f, by + s * 0.32f) });
                    }
                }
                Put(g, UpdateText, fChip, !can ? Dim : litU ? CurtainPainter.Primary : CurtainPainter.Secondary,
                    checkBox.Right + tickGap, checkBox.Y + checkBox.Height / 2f + fChip.CapHeight / 2f, 0);
                if (focus == Part.Update) Ring(g, updateBox, 6);

                List<string> lines = noteLines[(int)Mode];
                for (int i = 0; i < lines.Count; i++)
                    Put(g, lines[i], fNote, CurtainPainter.Secondary, pad, noteBase + i * notePitch, 0);
            }

            // The buttons: Cancel outlined, Raise filled light.
            using (GraphicsPath path = Round(cancelBox, 6))
            using (Pen p = new Pen(hover == Part.Cancel ? CurtainPainter.Tertiary : CurtainPainter.RuleColor, 1f))
                g.DrawPath(p, path);
            Centered(g, "Cancel", fButton, hover == Part.Cancel ? CurtainPainter.Primary : CurtainPainter.Secondary, cancelBox);
            if (focus == Part.Cancel) Ring(g, cancelBox, 6);
            using (GraphicsPath path = Round(raiseBox, 6))
            using (SolidBrush b = new SolidBrush(hover == Part.Raise ? CurtainPainter.Hero : CurtainPainter.Primary))
                g.FillPath(b, path);
            Centered(g, "Raise curtain", fButton, Ground, raiseBox);
            if (focus == Part.Raise) Ring(g, raiseBox, 6);
        }

        /// <summary>The focus ring: a 2-pixel line around the part, a few pixels out.</summary>
        private static void Ring(Graphics g, RectangleF r, float radius)
        {
            RectangleF o = RectangleF.Inflate(r, 4, 4);
            using (GraphicsPath path = Round(o, radius + 4))
            using (Pen p = new Pen(CurtainPainter.Secondary, 2f))
                g.DrawPath(p, path);
        }

        private static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = Math.Max(1f, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        private static void Fill(Graphics g, Color color, RectangleF r)
        {
            using (SolidBrush b = new SolidBrush(color)) g.FillRectangle(b, r);
        }

        private static void Put(Graphics g, string text, CurtainPainter.Face f, Color color, float x, float baseline, float tracking)
        {
            CurtainPainter.DrawText(g, text, f.Font, color, (float)Math.Round(x), (float)Math.Round(baseline - f.Ascent), tracking, 0);
        }

        private static float Wide(Graphics g, string text, CurtainPainter.Face f, float tracking)
        {
            return CurtainPainter.Measure(g, text, f.Font, tracking);
        }

        private static float InkLeft(string text, CurtainPainter.Face f)
        {
            using (GraphicsPath p = new GraphicsPath())
            {
                p.AddString(text, f.Font.FontFamily, (int)f.Font.Style, f.Font.Size, PointF.Empty, StringFormat.GenericTypographic);
                RectangleF b = p.GetBounds();
                return b.Width > 0 ? b.Left : 0;
            }
        }

        private static void Centered(Graphics g, string text, CurtainPainter.Face f, Color color, RectangleF r)
        {
            float tw = Wide(g, text, f, 0);
            Put(g, text, f, color, r.X + (r.Width - tw) / 2f, r.Y + r.Height / 2f + f.CapHeight / 2f, 0);
        }

        // ------------------------------------------------------------------ checks (self-test)

        /// <summary>The parts' boxes as they stand (the choices, or the button in their place), for the self-test to check that nothing overlaps and all fits.</summary>
        internal IEnumerable<RectangleF> Parts()
        {
            yield return heroBox;
            if (TimesShown) foreach (RectangleF r in chipBoxes) yield return r;
            else yield return expandBox;
            yield return modeBox; yield return updateBox; yield return cancelBox; yield return raiseBox;
        }
    }
}
