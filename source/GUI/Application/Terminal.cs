using System;
using System.Diagnostics;
using ZonderqOS.SystemCore;

namespace ZonderqOS.GUI.Apps
{
    public class TerminalApp : Application
    {
        private readonly Action closeCallback;
        private readonly TerminalBox terminalBox;
        private string currentPath;
        private Action<string> nanoLauncher;
        private HtopMonitor htop;
        private long htopRefreshAt;

        public TerminalApp(int x, int y, Action onClose) : base("Terminal CLI")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 900, 560, "ZOnderqOS Terminal");
            Window.CloseAction = Close;

            currentPath = global::ZonderqOS.UserProfileManager.CurrentHome;
            if (string.IsNullOrEmpty(currentPath))
                currentPath = "/";

            terminalBox = new TerminalBox(8, 42, 884, 508);
            terminalBox.IsFocused = true;
            UpdatePrompt();

            terminalBox.PrintLine("ZOnderqOS Terminal - Gen3");
            terminalBox.PrintLine("Type 'help' to list available commands. Press Tab to autocomplete.");
            terminalBox.PrintLine("");

            Window.AddChild(terminalBox);
            UpdateLayout();
        }

        public void SetNanoLauncher(Action<string> launcher)
        {
            nanoLauncher = launcher;
            CommandIO.NanoLauncher = launcher;
        }

        private void UpdateLayout()
        {
            int contentWidth = Math.Max(260, Window.Width - 16);
            int contentHeight = Math.Max(160, Window.Height - 50);

            terminalBox.X = Window.X + 8;
            terminalBox.Y = Window.Y + 42;
            terminalBox.Width = contentWidth;
            terminalBox.Height = contentHeight;
            terminalBox.FontScale = Window.IsMaximized ? 1.0f : 0.8125f;
        }

        public override void Update()
        {
            UpdateLayout();
            if (htop != null && Stopwatch.GetTimestamp() >= htopRefreshAt)
            {
                htop.Refresh();
                terminalBox.ShowMonitor(htop.Lines, htop.Scroll);
                htopRefreshAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            }
        }

        private void StartHtop()
        {
            htop = new HtopMonitor();
            htopRefreshAt = 0;
            terminalBox.Prompt = "htop > ";
        }

        public override void HandleMouse(int mouseX, int mouseY, bool isClicked, bool wasClicked)
        {
            terminalBox.HandleMouse(mouseX, mouseY, isClicked, wasClicked);
            base.HandleMouse(mouseX, mouseY, isClicked, wasClicked);
        }

        private int scrollRemainder;

        public override void HandleScroll(int mouseX, int mouseY, int delta)
        {
            int lines = ScrollInput.ToSteps(delta, 3, ref scrollRemainder);
            if (lines == 0)
                return;
            if (htop != null)
            {
                htop.Scroll = Math.Max(0, Math.Min(Math.Max(0, htop.Lines.Count - 1), htop.Scroll + lines));
                htopRefreshAt = 0;
                return;
            }
            terminalBox.ScrollLines(lines);
        }

        private void UpdatePrompt()
        {
            string user = EnvironmentManager.Get("USER") ?? "root";
            string host = EnvironmentManager.Get("HOSTNAME") ?? "ZOnderqOS";
            terminalBox.Prompt = user + "@" + host + ":" + currentPath + "$ ";
        }

        private void PrintCommandOutput(string output)
        {
            terminalBox.PrintCommandOutput(output);
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            if (htop != null)
            {
                if (key.Key == ConsoleKeyEx.Q || key.Key == ConsoleKeyEx.Escape)
                {
                    htop = null;
                    terminalBox.ClearOutput();
                    UpdatePrompt();
                    return;
                }
                if (key.Key == ConsoleKeyEx.C)
                {
                    htop.SortByCpu = true;
                }
                if (key.Key == ConsoleKeyEx.P)
                {
                    htop.SortByCpu = false;
                }
                if (key.Key == ConsoleKeyEx.UpArrow)
                {
                    htop.Scroll = Math.Max(0, htop.Scroll - 1);
                }
                if (key.Key == ConsoleKeyEx.DownArrow)
                {
                    htop.Scroll = Math.Min(Math.Max(0, htop.Lines.Count - 1), htop.Scroll + 1);
                }
                htopRefreshAt = 0;
                return;
            }
            if (key.Key == ConsoleKeyEx.Tab)
            {
                CompleteInput();
                return;
            }

            terminalBox.HandleKey(key);
            if (key.Key != ConsoleKeyEx.Enter)
                return;

            string command = terminalBox.Text.Trim();
            terminalBox.PrintLine(terminalBox.Prompt + MaskSensitiveCommand(command));
            terminalBox.ClearInput();

            if (string.IsNullOrEmpty(command))
                return;

            if (!global::ZonderqOS.SensitiveCommandPolicy.ContainsPasswordBearingCommand(command))
                global::ZonderqOS.ShellHistory.Add(command);

            Action previousHtopLauncher = CommandIO.HtopLauncher;
            CommandIO.HtopLauncher = StartHtop;
            CommandIO.StartRedirection();
            CommandIO.BeginGraphicalCommand();
            try
            {
                Command.Run(command, ref currentPath);
            }
            catch (Exception ex)
            {
                terminalBox.PrintLine("Kernel error: " + ex.Message);
            }
            finally
            {
                CommandIO.HtopLauncher = previousHtopLauncher;
                CommandIO.EndGraphicalCommand();
                string output = CommandIO.EndRedirection();
                PrintCommandOutput(output);
                if (htop == null)
                {
                    UpdatePrompt();
                }
            }
        }

        private void CompleteInput()
        {
            ShellCompletionResult result = ShellCompletion.Complete(
                terminalBox.Text,
                terminalBox.Text.Length,
                currentPath);

            if (result.Changed)
            {
                terminalBox.SetInput(result.Text);
                return;
            }

            if (result.Matches.Length > 1)
            {
                terminalBox.PrintLine(string.Join("  ", result.Matches));
            }
        }

        private static string MaskSensitiveCommand(string command)
        {
            if (string.IsNullOrEmpty(command))
                return string.Empty;

            // Do not try to preserve only parts of compound lines. A password may appear in
            // a later ';', '&&' or pipeline segment, so hide the whole entered line whenever
            // it contains a password-bearing account command.
            return global::ZonderqOS.SensitiveCommandPolicy.ContainsPasswordBearingCommand(command)
                ? "[sensitive command hidden]"
                : command;
        }

        public override void Close()
        {
            if (CommandIO.NanoLauncher == nanoLauncher)
                CommandIO.NanoLauncher = null;

            htop = null;
            terminalBox?.ClearForClose();
            base.Close();
            closeCallback?.Invoke();
        }
    }
}
