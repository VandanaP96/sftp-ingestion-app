using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Asks how FILE_LIST pattern changes are used (2026-12-24).
    ///
    /// When the patterns of one or more clients in FILE_LIST.xlsx differ from the last run, one window
    /// lists every changed client - the patterns removed and added - with two choices each:
    ///   * Only new files (preselected) - the new patterns apply to month folders from this month on;
    ///     files already normalized in earlier months stay as they are (the 2026-12-15 behaviour);
    ///   * All files - the new patterns apply to every month: files already normalized are judged
    ///     again (a file that no longer matches is removed from organized / quarantine while nobody has
    ///     acted on its row) and source files that now match are normalized.
    ///
    /// The window is only shown when a person started the exe (not a scheduled task or a service). An
    /// unattended run, a window closed with Cancel and a window left unanswered until it times out all
    /// use "Only new files" - nothing already normalized is changed without someone choosing it.
    /// Run the exe by hand with --review-pattern-changes to change such a decision later.
    /// Every decision is logged and written to pattern_changes_*.csv.
    /// </summary>
    internal static class PatternChangeDialog
    {
        public static bool CanShowWindow()
        {
            try
            {
                return Environment.UserInteractive && Process.GetCurrentProcess().SessionId != 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Sets ApplyToAllFiles / DecidedBy on every change (called from ApplyPatternHistory).</summary>
        public static void Decide(Config cfg, Logger log, List<PatternChange> changes)
        {
            foreach (PatternChange c in changes)
                c.ApplyToAllFiles = false;

            int newOnes = changes.Count(c => !c.IsReview);
            string defaultText = "default 'only new files'";

            if (!cfg.PatternChangePrompt)
            {
                SetDecidedBy(changes, "patternChangePrompt=false - " + defaultText);
            }
            else if (!CanShowWindow())
            {
                SetDecidedBy(changes, "unattended run, no window could be shown - " + defaultText
                                      + "; run the exe by hand with --review-pattern-changes to change it");
            }
            else
            {
                log.Log("PATTERN CHANGE : " + newOnes + " client(s) with changed FILE_LIST patterns"
                        + (changes.Count > newOnes ? " (+" + (changes.Count - newOnes) + " earlier decision(s) to review)" : "")
                        + " - waiting for the answer in the 'FILE_LIST pattern changes' window (it closes by itself after "
                        + FormatSeconds(cfg.PatternChangePromptTimeoutSeconds) + ").");

                bool timedOut;
                List<bool> answers = Show(changes, cfg.PatternChangePromptTimeoutSeconds, out timedOut);
                string who = Environment.UserDomainName + "\\" + Environment.UserName;

                if (answers != null)
                {
                    for (int i = 0; i < changes.Count; i++)
                    {
                        changes[i].ApplyToAllFiles = answers[i];
                        changes[i].DecidedBy = "chosen in the window by " + who;
                    }
                }
                else
                {
                    SetDecidedBy(changes, (timedOut ? "window not answered in time" : "window cancelled") + " - " + defaultText);
                }
            }

            WriteReport(cfg, log, changes);
        }

        private static void SetDecidedBy(List<PatternChange> changes, string text)
        {
            foreach (PatternChange c in changes)
                c.DecidedBy = text;
        }

        /// <summary>The answers (true = all files) in the order given, or null when not answered with Apply.</summary>
        public static List<bool> Show(List<PatternChange> changes, int timeoutSeconds, out bool timedOut)
        {
            List<bool> answers = null;
            bool to = false;
            Exception error = null;

            Thread t = new Thread(() =>
            {
                try
                {
                    Application.EnableVisualStyles();
                    using (PatternChangeForm form = new PatternChangeForm(changes, timeoutSeconds))
                    {
                        DialogResult r = form.ShowDialog();
                        to = form.TimedOut;
                        if (r == DialogResult.OK) answers = form.Answers();
                    }
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });

            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            t.Join();

            if (error != null) throw error;

            timedOut = to;
            return answers;
        }

        /// <summary>--pattern-change-demo: shows the window with made-up changes; nothing is saved.</summary>
        public static int Demo()
        {
            List<PatternChange> changes = SampleChanges();
            Console.WriteLine("Pattern-change window demo - made-up clients, nothing is saved or changed.");

            bool timedOut;
            List<bool> answers = Show(changes, 600, out timedOut);

            if (answers == null)
            {
                Console.WriteLine(timedOut ? "Not answered in time -> every client: only new files." : "Cancelled -> every client: only new files.");
                return 0;
            }

            for (int i = 0; i < changes.Count; i++)
                Console.WriteLine("  " + changes[i].System + " | " + changes[i].ClientName + " -> "
                                  + (answers[i] ? "ALL files" : "only new files (from " + changes[i].Month + ")"));
            return 0;
        }

        /// <summary>--pattern-change-preview &lt;png&gt;: draws the demo window into a picture (documentation).</summary>
        public static int Preview(string pngPath)
        {
            Exception error = null;

            Thread t = new Thread(() =>
            {
                try
                {
                    Application.EnableVisualStyles();
                    List<PatternChange> changes = SampleChanges();
                    changes[1].ApplyToAllFiles = true;   // show one "All files" answer

                    using (PatternChangeForm form = new PatternChangeForm(changes, 600))
                    {
                        form.StartPosition = FormStartPosition.Manual;
                        form.Location = new Point(-4000, -4000);
                        form.ShowInTaskbar = false;
                        form.Show();
                        Application.DoEvents();
                        form.SetPreviewCountdown(587);
                        Application.DoEvents();

                        using (Bitmap bmp = new Bitmap(form.Width, form.Height))
                        {
                            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                            bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
                        }
                        form.Close();
                    }
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });

            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();

            if (error != null)
            {
                Console.WriteLine("Preview failed: " + error.Message);
                return 1;
            }

            Console.WriteLine("Preview written to " + pngPath);
            return 0;
        }

        private static List<PatternChange> SampleChanges()
        {
            string month = DateTime.Now.ToString("yyyy_MM", CultureInfo.InvariantCulture);

            return new List<PatternChange>
            {
                new PatternChange
                {
                    Key = "MCD1|DEMO CLINIC", System = "MCD1", ClientName = "DEMO CLINIC", Month = month,
                    OldRows = new List<string[]> { new[] { "DEMONB", "New Business", "DEMO_placement_MMDDYYYY.XLSX" },
                                                   new[] { "DEMOWD", "Withdrawal", "DEMO_recall_MMDDYYYY.txt" } },
                    NewRows = new List<string[]> { new[] { "DEMONB", "New Business", "DEMO-PROFILE-Turnovers_*.xlsx" },
                                                   new[] { "DEMOWD", "Withdrawal", "DEMO_recall_MMDDYYYY.txt" } }
                },
                new PatternChange
                {
                    Key = "MCD2|SAMPLE HOSPITAL", System = "MCD2", ClientName = "SAMPLE HOSPITAL", Month = month,
                    OldRows = new List<string[]> { new[] { "SAMPNB", "New Business", "SAMPLE_NB_YYYYMMDD.csv" } },
                    NewRows = new List<string[]> { new[] { "SAMPNB", "New Business", "SAMPLE_NB_YYYYMMDD.csv" },
                                                   new[] { "SAMPINV", "Inventory", "SAMPLE_INV_YYYYMMDD.csv" } }
                },
                new PatternChange
                {
                    Key = "MCD3|EXAMPLE MEDICAL GROUP", System = "MCD3", ClientName = "EXAMPLE MEDICAL GROUP", Month = "2026_11",
                    IsReview = true,
                    OldRows = new List<string[]> { new[] { "EXMNB", "New Business", "EXM-MMYY-COLLECT.txt" } },
                    NewRows = new List<string[]> { new[] { "EXMNB", "New Business", "EXM_COLLECT_MMDDYYYY.txt" } }
                }
            };
        }

        private static void WriteReport(Config cfg, Logger log, List<PatternChange> changes)
        {
            string path = Path.Combine(
                PlacementReconciler.ReportFolder(cfg),
                "pattern_changes_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".csv");

            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("System,Client,Row,Enable,FileType,Pattern,Decision,DecidedBy");

                foreach (PatternChange c in changes)
                {
                    string decision = c.ApplyToAllFiles ? "All files" : "Only new files (from " + c.Month + ")";
                    foreach (string[] r in c.Removed)
                        sb.AppendLine(string.Join(",", Csv(c.System), Csv(c.ClientName), "removed", Csv(r[0]), Csv(r[1]), Csv(r[2]), Csv(decision), Csv(c.DecidedBy)));
                    foreach (string[] r in c.Added)
                        sb.AppendLine(string.Join(",", Csv(c.System), Csv(c.ClientName), "added", Csv(r[0]), Csv(r[1]), Csv(r[2]), Csv(decision), Csv(c.DecidedBy)));
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                log.Log("PATTERN CHANGE : decisions written to " + path);
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not write " + path + " : " + ex.Message);
            }
        }

        internal static string FormatSeconds(int seconds)
        {
            return (seconds / 60) + ":" + (seconds % 60).ToString("00", CultureInfo.InvariantCulture) + " min";
        }

        private static string Csv(string s)
        {
            s = s ?? "";
            return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
    }

    /// <summary>The window itself (code only, no designer file).</summary>
    internal sealed class PatternChangeForm : Form
    {
        private readonly List<PatternChange> _changes;
        private readonly List<RadioButton> _allFiles = new List<RadioButton>();
        private readonly List<RadioButton> _newOnly = new List<RadioButton>();
        private readonly List<Panel> _cards = new List<Panel>();
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private readonly Label _countdown = new Label();
        private readonly FlowLayoutPanel _list = new FlowLayoutPanel();
        private int _remaining;
        private bool _stopped;

        public bool TimedOut { get; private set; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private static readonly Font Body = new Font("Segoe UI", 9f);
        private static readonly Font Bold = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        private static readonly Font Title = new Font("Segoe UI", 12f, FontStyle.Bold);
        private static readonly Font Mono = new Font("Consolas", 9f);

        public PatternChangeForm(List<PatternChange> changes, int timeoutSeconds)
        {
            _changes = changes;
            _remaining = Math.Max(30, timeoutSeconds);

            Text = "ShareNormalizer - FILE_LIST pattern changes";
            Font = Body;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1000, 680);
            MinimumSize = new Size(760, 480);
            TopMost = true;
            BackColor = Color.White;
            ShowIcon = false;
            MaximizeBox = true;
            MinimizeBox = false;

            int newOnes = changes.Count(c => !c.IsReview);
            string month = changes.Select(c => c.Month).FirstOrDefault(m => !string.IsNullOrEmpty(m)) ?? "";

            // ---- header ----
            Panel header = new Panel { Dock = DockStyle.Top, Height = 112, Padding = new Padding(16, 12, 16, 4), BackColor = Color.FromArgb(242, 246, 250) };
            Label title = new Label
            {
                Text = newOnes > 0
                    ? "FILE_LIST.xlsx has new file patterns for " + newOnes + " client" + (newOnes == 1 ? "" : "s")
                    : "Review earlier pattern-change decisions",
                Font = Title, AutoSize = true, Location = new Point(16, 12)
            };
            Label intro = new Label
            {
                Text = "Choose, per client, how the new patterns are used.\r\n"
                     + "Only new files (recommended): month folders from " + month + " on use the new patterns; files already normalized stay as they are.\r\n"
                     + "All files: every month uses the new patterns. Files already normalized are checked again - a file that no longer matches is\r\n"
                     + "removed from organized / quarantine (only rows nobody has acted on) and source files that now match are normalized.",
                AutoSize = false, Location = new Point(16, 40), Size = new Size(940, 66)
            };
            header.Controls.Add(intro);
            header.Controls.Add(title);

            // ---- "set every client" bar ----
            Panel bar = new Panel { Dock = DockStyle.Top, Height = 42, Padding = new Padding(16, 8, 16, 4) };
            Label setAll = new Label { Text = "Set every client to:", AutoSize = true, Location = new Point(16, 13) };
            Button allNew = new Button { Text = "Only new files", Location = new Point(150, 8), Size = new Size(120, 27) };
            Button allAll = new Button { Text = "All files", Location = new Point(278, 8), Size = new Size(120, 27) };
            allNew.Click += (s, e) => { StopCountdown(); foreach (RadioButton r in _newOnly) r.Checked = true; };
            allAll.Click += (s, e) => { StopCountdown(); foreach (RadioButton r in _allFiles) r.Checked = true; };
            bar.Controls.Add(setAll);
            bar.Controls.Add(allNew);
            bar.Controls.Add(allAll);

            // ---- footer ----
            Panel footer = new Panel { Dock = DockStyle.Bottom, Height = 56, BackColor = Color.FromArgb(242, 246, 250) };
            _countdown.AutoSize = false;
            _countdown.Location = new Point(16, 10);
            _countdown.Size = new Size(640, 36);
            _countdown.ForeColor = Color.FromArgb(120, 70, 0);
            Button apply = new Button { Text = "Apply", Size = new Size(110, 30), Anchor = AnchorStyles.Right | AnchorStyles.Bottom };
            Button cancel = new Button { Text = "Cancel", Size = new Size(110, 30), Anchor = AnchorStyles.Right | AnchorStyles.Bottom };
            apply.Click += (s, e) => { DialogResult = DialogResult.OK; Close(); };
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            footer.Controls.Add(_countdown);
            footer.Controls.Add(apply);
            footer.Controls.Add(cancel);
            footer.Resize += (s, e) =>
            {
                apply.Location = new Point(footer.Width - 240, 13);
                cancel.Location = new Point(footer.Width - 124, 13);
            };
            AcceptButton = apply;
            CancelButton = cancel;

            // ---- client cards ----
            _list.Dock = DockStyle.Fill;
            _list.FlowDirection = FlowDirection.TopDown;
            _list.WrapContents = false;
            _list.AutoScroll = true;
            _list.Padding = new Padding(12, 4, 12, 8);

            foreach (PatternChange c in changes)
                _list.Controls.Add(BuildCard(c));

            _list.Resize += (s, e) => SizeCards();

            Controls.Add(_list);
            Controls.Add(footer);
            Controls.Add(bar);
            Controls.Add(header);

            _timer.Interval = 1000;
            _timer.Tick += (s, e) =>
            {
                _remaining--;
                UpdateCountdown();
                if (_remaining <= 0)
                {
                    _timer.Stop();
                    TimedOut = true;
                    DialogResult = DialogResult.Cancel;
                    Close();
                }
            };

            // Windows applies the "start hidden / minimized" flag a program was launched with to its FIRST
            // window - which would make this question invisible. Show it explicitly, normal and in front.
            Load += (s, e) => BeginInvoke((Action)(() =>
            {
                ShowWindow(Handle, 9 /* SW_RESTORE */);
                ShowWindow(Handle, 5 /* SW_SHOW */);
                BringToFront();
                Activate();
                SizeCards();
                if (!_stopped) _timer.Start();
            }));
            Shown += (s, e) => { SizeCards(); Activate(); if (!_stopped) _timer.Start(); };
            UpdateCountdown();
        }

        public List<bool> Answers()
        {
            return _allFiles.Select(r => r.Checked).ToList();
        }

        internal void SetPreviewCountdown(int seconds)
        {
            _remaining = seconds;
            UpdateCountdown();
            SizeCards();
        }

        private Panel BuildCard(PatternChange c)
        {
            Panel card = new Panel { BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 6, 0, 6), BackColor = Color.White };
            int y = 8;

            Label name = new Label
            {
                Text = c.System + "  |  " + c.ClientName + (c.IsReview ? "     (decided earlier: new patterns from " + c.Month + " on)" : ""),
                Font = Bold, AutoSize = true, Location = new Point(10, y)
            };
            card.Controls.Add(name);
            y += 26;

            foreach (string[] r in c.Removed)
            {
                card.Controls.Add(new Label { Text = "-  was:  " + PatternChange.Describe(r), Font = Mono, ForeColor = Color.FromArgb(170, 20, 20), AutoSize = true, Location = new Point(18, y) });
                y += 19;
            }
            foreach (string[] r in c.Added)
            {
                card.Controls.Add(new Label { Text = "+  now:  " + PatternChange.Describe(r), Font = Mono, ForeColor = Color.FromArgb(0, 120, 40), AutoSize = true, Location = new Point(18, y) });
                y += 19;
            }
            if (c.Unchanged > 0)
            {
                card.Controls.Add(new Label { Text = "   (" + c.Unchanged + " unchanged pattern" + (c.Unchanged == 1 ? "" : "s") + " not shown)", ForeColor = Color.Gray, AutoSize = true, Location = new Point(18, y) });
                y += 19;
            }

            y += 4;
            RadioButton newOnly = new RadioButton
            {
                Text = "Only new files - from " + c.Month + " on (files already normalized stay as they are)",
                AutoSize = true, Location = new Point(18, y), Checked = !c.ApplyToAllFiles
            };
            y += 24;
            RadioButton all = new RadioButton
            {
                Text = "All files - also check every earlier month again",
                AutoSize = true, Location = new Point(18, y), Checked = c.ApplyToAllFiles
            };
            y += 30;

            newOnly.Click += (s, e) => StopCountdown();
            all.Click += (s, e) => StopCountdown();
            card.Controls.Add(newOnly);
            card.Controls.Add(all);
            _newOnly.Add(newOnly);
            _allFiles.Add(all);

            card.Height = y;
            _cards.Add(card);
            return card;
        }

        private void SizeCards()
        {
            int w = Math.Max(400, _list.ClientSize.Width - _list.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 4);
            foreach (Panel p in _cards) p.Width = w;
        }

        private void StopCountdown()
        {
            _stopped = true;
            _timer.Stop();
            _countdown.Text = "Countdown stopped. Click Apply when you are ready (Cancel = only new files for every client).";
        }

        private void UpdateCountdown()
        {
            _countdown.Text = "This window closes by itself in " + (_remaining / 60) + ":" + (_remaining % 60).ToString("00", CultureInfo.InvariantCulture)
                            + " - anything not answered then uses 'Only new files'.\r\nCancel = only new files for every client.";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
