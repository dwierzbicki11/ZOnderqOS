using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using Cosmos.Kernel.System;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    public sealed class QuickNotesApp : Application
    {
        private static readonly Color[] NoteColors = new Color[]
        {
            Color.FromArgb(254, 240, 138), // 0: Classic Yellow
            Color.FromArgb(187, 247, 208), // 1: Mint Green
            Color.FromArgb(186, 230, 253), // 2: Sky Blue
            Color.FromArgb(254, 205, 211)  // 3: Rose Pink
        };

        private static readonly Color NoteDarkBorder = Color.FromArgb(180, 160, 60);
        private static readonly Color TextColor = Color.FromArgb(30, 30, 30);
        private static readonly Color HeaderBg = Color.FromArgb(245, 225, 110);

        private readonly string notesDirectory;
        private readonly string notesFilePath;
        private int activeColorIndex = 0;
        private readonly List<string> lines = new List<string>(16);
        private int cursorRow = 0;
        private readonly Action closeCallback;
        private string statusMessage = "Autosave enabled";
        private long lastSaveTicks = 0;
        private long lastEditTicks = 0;
        private bool isDirty = false;
        private const long AutoSaveDelaySeconds = 2;

        public QuickNotesApp(int x, int y, Action onClose) : base("Quick Notes")
        {
            closeCallback = onClose;
            notesDirectory = ResolveNotesDirectory();
            notesFilePath = notesDirectory + "/notes.txt";
            Window = new Window(x, y, 340, 280, "Quick Notes");
            Window.CloseAction = Close;

            LoadNotes();
        }

        private static string ResolveNotesDirectory()
        {
            string user = global::ZonderqOS.SecurityContext.CurrentUser;
            if (string.IsNullOrEmpty(user) || user == "root" || !global::ZonderqOS.SecurityContext.IsAuthenticated)
                return "/root";
            return "/home/" + user;
        }

        public override void Close()
        {
            if (isDirty && global::ZonderqOS.SecurityContext.IsAuthenticated)
                SaveNotes();
            isDirty = false;
            lines.Clear();
            cursorRow = 0;
            statusMessage = string.Empty;
            base.Close();
            closeCallback?.Invoke();
        }

        public override void Update()
        {
            base.Update();
            if (!isDirty)
                return;

            long freq = System.Diagnostics.Stopwatch.Frequency > 0
                ? System.Diagnostics.Stopwatch.Frequency : 1000000L;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now - lastEditTicks >= AutoSaveDelaySeconds * freq)
            {
                SaveNotes();
            }
        }

        private void MarkDirty()
        {
            isDirty = true;
            lastEditTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            statusMessage = "Editing (unsaved changes)...";
        }

        private void LoadNotes()
        {
            lines.Clear();
            if (global::ZonderqOS.SecurityContext.IsAuthenticated &&
                global::ZonderqOS.PermissionManager.CanRead(notesFilePath, global::ZonderqOS.SecurityContext.CurrentUser) &&
                File.Exists(notesFilePath))
            {
                try
                {
                    string[] saved = File.ReadAllLines(notesFilePath);
                    for (int i = 0; i < saved.Length && i < 12; i++)
                    {
                        lines.Add(saved[i]);
                    }
                }
                catch { }
            }

            if (lines.Count == 0)
            {
                lines.Add("* New note");
                lines.Add("System updated!");
                lines.Add("Click here and type...");
            }

            cursorRow = lines.Count - 1;
        }

        private void SaveNotes()
        {
            if (!global::ZonderqOS.SecurityContext.IsAuthenticated)
            {
                statusMessage = "Access not authorized";
                isDirty = false;
                return;
            }

            string user = global::ZonderqOS.SecurityContext.CurrentUser;
            try
            {
                if (!Directory.Exists(notesDirectory))
                {
                    Directory.CreateDirectory(notesDirectory);
                    if (!string.IsNullOrEmpty(user) && user != "root")
                        global::ZonderqOS.PermissionManager.SetPermission(notesDirectory, user, 700);
                }

                if (!global::ZonderqOS.PermissionManager.CanCreate(notesFilePath, user))
                {
                    statusMessage = "Permission denied";
                    isDirty = false;
                    return;
                }

                bool existed = File.Exists(notesFilePath);
                File.WriteAllLines(notesFilePath, lines.ToArray());
                if (!existed)
                    global::ZonderqOS.PermissionManager.SetPermission(notesFilePath, user, 600);
                isDirty = false;
                lastSaveTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                statusMessage = "Saved " + DateTime.Now.ToString("HH:mm:ss");
            }
            catch
            {
                statusMessage = "Save error";
            }
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            base.HandleKeyboard(key);
            if (key == null) return;

            if (key.Key == ConsoleKeyEx.Escape)
            {
                Close();
                return;
            }

            if (key.Key == ConsoleKeyEx.Enter)
            {
                if (lines.Count < 11)
                {
                    lines.Add("");
                    cursorRow = lines.Count - 1;
                    MarkDirty();
                }
                return;
            }

            if (key.Key == ConsoleKeyEx.Backspace)
            {
                if (cursorRow >= 0 && cursorRow < lines.Count)
                {
                    string cur = lines[cursorRow];
                    if (cur.Length > 0)
                    {
                        lines[cursorRow] = cur.Substring(0, cur.Length - 1);
                    }
                    else if (lines.Count > 1)
                    {
                        lines.RemoveAt(cursorRow);
                        cursorRow = Math.Max(0, lines.Count - 1);
                    }
                    MarkDirty();
                }
                return;
            }

            if (key.Key == ConsoleKeyEx.UpArrow)
            {
                if (cursorRow > 0) cursorRow--;
                return;
            }

            if (key.Key == ConsoleKeyEx.DownArrow)
            {
                if (cursorRow < lines.Count - 1) cursorRow++;
                return;
            }

            // Printable character
            if (key.KeyChar >= 32 && key.KeyChar <= 126)
            {
                if (cursorRow >= 0 && cursorRow < lines.Count)
                {
                    if (lines[cursorRow].Length < 38)
                    {
                        lines[cursorRow] += key.KeyChar;
                        MarkDirty();
                    }
                }
            }
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            base.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked, rightClicked, rightWasClicked);

            if (!Window.Visible || Window.IsMinimized) return;

            if (leftClicked && !leftWasClicked)
            {
                int wx = Window.X;
                int wy = Window.Y + 38;

                // Color selector pills (wx + 10, wy + 6, 4 pills of 18x18)
                for (int c = 0; c < NoteColors.Length; c++)
                {
                    int px = wx + 10 + c * 24;
                    int py = wy + 6;
                    if (Hit(mouseX, mouseY, px, py, 18, 18))
                    {
                        activeColorIndex = c;
                        return;
                    }
                }

                // [WYCZYŚĆ] button (wx + 180, wy + 4, 65, 20)
                if (Hit(mouseX, mouseY, wx + 180, wy + 4, 65, 20))
                {
                    lines.Clear();
                    lines.Add("");
                    cursorRow = 0;
                    SaveNotes();
                    return;
                }

                // [ZAPISZ] button (wx + 252, wy + 4, 75, 20)
                if (Hit(mouseX, mouseY, wx + 252, wy + 4, 75, 20))
                {
                    SaveNotes();
                    return;
                }

                // Click line to set cursorRow
                int textStartY = wy + 36;
                for (int i = 0; i < lines.Count; i++)
                {
                    int ly = textStartY + i * 18;
                    if (Hit(mouseX, mouseY, wx + 10, ly, Window.Width - 20, 18))
                    {
                        cursorRow = i;
                        return;
                    }
                }
            }
        }

        private static bool Hit(int mx, int my, int x, int y, int w, int h)
        {
            return mx >= x && mx < x + w && my >= y && my < y + h;
        }

        public override void Render(Canvas canvas)
        {
            if (!Window.Visible || Window.IsMinimized) return;

            Window.Render(canvas);

            int wx = Window.X;
            int wy = Window.Y + 38;
            int ww = Window.Width;
            int wh = Window.Height - 38;

            Color noteBg = NoteColors[activeColorIndex];
            Color noteBorder = Color.FromArgb(
                Math.Max(0, noteBg.R - 40),
                Math.Max(0, noteBg.G - 40),
                Math.Max(0, noteBg.B - 40));

            // Note Background
            canvas.DrawFilledRectangle(noteBg, wx, wy, ww, wh);

            // Top Note Toolbar
            canvas.DrawFilledRectangle(noteBorder, wx, wy, ww, 28);
            
            // Color picker pills (rounded)
            for (int c = 0; c < NoteColors.Length; c++)
            {
                int px = wx + 10 + c * 24;
                int py = wy + 5;
                UiPainter.RoundedPanel(canvas, px, py, 18, 18, 5, NoteColors[c],
                    c == activeColorIndex ? TextColor : noteBorder);
            }

            // Buttons
            UiPainter.RoundedPanel(canvas, wx + 180, wy + 4, 65, 20, UiMetrics.ButtonRadius, noteBg, noteBorder);
            ModernFontAtlas.DrawTextCentered(canvas, "CLEAR", wx + 180, wy + 7, 65, ModernFontSize.Small, TextColor, noteBg);

            UiPainter.RoundedPanel(canvas, wx + 252, wy + 4, 75, 20, UiMetrics.ButtonRadius, SystemTheme.Accent, SystemTheme.AccentBorder);
            ModernFontAtlas.DrawTextCentered(canvas, "SAVE", wx + 252, wy + 7, 75, ModernFontSize.Small, Color.White, SystemTheme.Accent);

            // Note lines & text
            int textY = wy + 36;
            for (int i = 0; i < lines.Count; i++)
            {
                // Ruled line
                canvas.DrawLine(noteBorder, wx + 8, textY + 16, wx + ww - 8, textY + 16);

                string lineText = lines[i];
                SmallTextRenderer.Draw(canvas, lineText, wx + 12, textY, TextColor);
                if (i == cursorRow)
                {
                    int cursorX = wx + 12 + SmallTextRenderer.Width(lineText) + 4;
                    SmallTextRenderer.DrawSingleChar(canvas, '|', cursorX, textY, TextColor);
                }
                textY += 18;
            }

            // Footer info
            SmallTextRenderer.DrawClipped(canvas, statusMessage, wx + 12, wy + wh - 18, ww - 170, Color.FromArgb(100, 100, 100));
            SmallTextRenderer.Draw(canvas, "File: ", wx + ww - 150, wy + wh - 18, Color.FromArgb(100, 100, 100));
            SmallTextRenderer.DrawClipped(canvas, notesFilePath, wx + ww - 114, wy + wh - 18, 106, Color.FromArgb(100, 100, 100));
        }
    }
}
