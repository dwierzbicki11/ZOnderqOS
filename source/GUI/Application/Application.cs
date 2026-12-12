using Cosmos.Kernel.System.Graphics;

namespace ZonderqOS.GUI.Apps
{
    public abstract class Application
    {
        public string Name { get; protected set; }
        public Window Window { get; protected set; }
        public bool IsRunning { get; private set; } = true;

        protected Application(string name)
        {
            Name = name;
        }

        public virtual void Update() { }

        public virtual bool NeedsContinuousRedraw => false;

        public virtual void HandleKeyboard(KeyEvent key) { }

        /// <summary>
        /// Mouse wheel / touchpad scroll over this window. <paramref name="delta"/> is in
        /// 1/120 notch units (<see cref="ZonderqOS.GUI.ScrollInput.UnitsPerNotch"/> = one
        /// wheel click), positive scrolls down. Delivered to the window under the
        /// pointer, not only the focused one. Default: ignored.
        /// </summary>
        public virtual void HandleScroll(int mouseX, int mouseY, int delta) { }

        public virtual void HandleMouse(int mouseX, int mouseY, bool isClicked, bool wasClicked)
        {
            Window?.HandleMouse(mouseX, mouseY, isClicked, wasClicked);
        }

        public virtual void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked);
        }

        public virtual void Render(Canvas canvas)
        {
            if (Window != null && Window.Visible && IsRunning)
                Window.Render(canvas);
        }

        public virtual void Close()
        {
            if (!IsRunning)
                return;

            IsRunning = false;
            if (Window != null)
            {
                Window.Visible = false;
                Window.ClearChildren();
                Window.CloseAction = null;
            }
        }
    }
}
