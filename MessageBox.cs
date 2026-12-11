using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DriveCloner
{
    // Every "MessageBox.Show" in the app lands here (this class is in the app's own namespace, so it is found
    // before System.Windows.Forms.MessageBox). The text of the app is English, but Windows draws the buttons of
    // a message box in the system's language, so on a Hebrew Windows the box said "אישור" under an English
    // sentence. A hook on this thread renames the buttons to English the moment the box appears.
    internal static class MessageBox
    {
        public static DialogResult Show(string text)
        { return Run(MessageBoxButtons.OK, () => System.Windows.Forms.MessageBox.Show(text)); }

        public static DialogResult Show(string text, string caption)
        { return Run(MessageBoxButtons.OK, () => System.Windows.Forms.MessageBox.Show(text, caption)); }

        public static DialogResult Show(string text, string caption, MessageBoxButtons buttons)
        { return Run(buttons, () => System.Windows.Forms.MessageBox.Show(text, caption, buttons)); }

        public static DialogResult Show(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
        { return Run(buttons, () => System.Windows.Forms.MessageBox.Show(text, caption, buttons, icon)); }

        public static DialogResult Show(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon, MessageBoxDefaultButton def)
        { return Run(buttons, () => System.Windows.Forms.MessageBox.Show(text, caption, buttons, icon, def)); }

        public static DialogResult Show(IWin32Window owner, string text)
        { return Run(MessageBoxButtons.OK, () => System.Windows.Forms.MessageBox.Show(owner, text)); }

        public static DialogResult Show(IWin32Window owner, string text, string caption)
        { return Run(MessageBoxButtons.OK, () => System.Windows.Forms.MessageBox.Show(owner, text, caption)); }

        public static DialogResult Show(IWin32Window owner, string text, string caption, MessageBoxButtons buttons)
        { return Run(buttons, () => System.Windows.Forms.MessageBox.Show(owner, text, caption, buttons)); }

        public static DialogResult Show(IWin32Window owner, string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
        { return Run(buttons, () => System.Windows.Forms.MessageBox.Show(owner, text, caption, buttons, icon)); }

        public static DialogResult Show(IWin32Window owner, string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon, MessageBoxDefaultButton def)
        { return Run(buttons, () => System.Windows.Forms.MessageBox.Show(owner, text, caption, buttons, icon, def)); }

        // ---- the hook ----

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc fn, IntPtr hMod, uint threadId);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr dlg, int id);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetWindowText(IntPtr hwnd, string text);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

        private const int WH_CBT = 5, HCBT_ACTIVATE = 5;

        [ThreadStatic] private static IntPtr hook;
        [ThreadStatic] private static MessageBoxButtons pending;
        private static readonly HookProc proc = OnCbt;   // kept alive for as long as the app runs

        private static DialogResult Run(MessageBoxButtons buttons, Func<DialogResult> show)
        {
            bool hooked = false;
            if (hook == IntPtr.Zero)
            {
                try
                {
                    pending = buttons;
                    hook = SetWindowsHookEx(WH_CBT, proc, IntPtr.Zero, GetCurrentThreadId());
                    hooked = hook != IntPtr.Zero;
                }
                catch (Exception) { hook = IntPtr.Zero; }   // no user32 (test harness): the box just keeps the system's words
            }
            try { return show(); }
            finally { if (hooked) Unhook(); }
        }

        private static void Unhook()
        {
            if (hook == IntPtr.Zero) return;
            try { UnhookWindowsHookEx(hook); } catch (Exception) { }
            hook = IntPtr.Zero;
        }

        private static IntPtr OnCbt(int code, IntPtr wParam, IntPtr lParam)
        {
            IntPtr me = hook;
            if (code == HCBT_ACTIVATE)
            {
                System.Text.StringBuilder cls = new System.Text.StringBuilder(32);
                GetClassName(wParam, cls, cls.Capacity);
                if (cls.ToString() == "#32770")   // the message box itself (the first dialog this call activates)
                {
                    Name(wParam, 1, "OK");
                    // A box with only OK gives that button the Cancel id, so Esc closes it.
                    Name(wParam, 2, pending == MessageBoxButtons.OK ? "OK" : "Cancel");
                    Name(wParam, 3, "&Abort");
                    Name(wParam, 4, "&Retry");
                    Name(wParam, 5, "&Ignore");
                    Name(wParam, 6, "&Yes");
                    Name(wParam, 7, "&No");
                    Name(wParam, 10, "&Try Again");
                    Name(wParam, 11, "&Continue");
                    Unhook();   // done: later dialogs (a file picker opened after it) are left alone
                }
            }
            return CallNextHookEx(me, code, wParam, lParam);
        }

        private static void Name(IntPtr dlg, int id, string text)
        {
            IntPtr b = GetDlgItem(dlg, id);
            if (b != IntPtr.Zero) SetWindowText(b, text);
        }
    }
}
