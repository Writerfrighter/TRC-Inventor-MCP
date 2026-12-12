// Keyboard hook on Inventor's UI thread, so the card's keys (Enter, arrows, Tab, 1-9, Esc)
// and the part-search key work while you're in the model, without the card taking focus.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace ShaperAddIn
{
    sealed class KeyHook : IDisposable
    {
        delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern IntPtr GetFocus();
        [DllImport("user32.dll")] static extern short GetKeyState(int vk);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);

        readonly HookProc _proc;   // kept alive: the hook holds only a native pointer to it
        readonly IntPtr _hook;
        readonly IntPtr _main;
        readonly HashSet<Keys> _swallowUp = new();

        // Return true when handled (the key then never reaches Inventor).
        public Func<Keys, bool, bool> OnKey;

        public KeyHook(IntPtr inventorMainWindow)
        {
            _main = inventorMainWindow;
            _proc = Proc;
            _hook = SetWindowsHookEx(2 /* WH_KEYBOARD */, _proc, IntPtr.Zero, GetCurrentThreadId());
        }

        public static bool Shift => GetKeyState(0x10) < 0;
        public static bool Ctrl => GetKeyState(0x11) < 0;

        bool InModel()
        {
            if (GetForegroundWindow() != _main) return false;          // our popups, dialogs
            var sb = new StringBuilder(64);
            GetClassName(GetFocus(), sb, 64);
            string cls = sb.ToString().ToUpperInvariant();
            return !cls.Contains("EDIT") && !cls.Contains("COMBO");     // typing somewhere
        }

        IntPtr Proc(int code, IntPtr w, IntPtr l)
        {
            if (code == 0 && OnKey != null)
            {
                var key = (Keys)(int)w;
                bool up = ((long)l & 0x80000000L) != 0;
                if (up)
                {
                    if (_swallowUp.Remove(key)) return (IntPtr)1;
                }
                else
                {
                    bool handled = false;
                    try { handled = InModel() && OnKey(key, Shift); }
                    catch (Exception e) { Log.Write("key: " + e); }
                    if (handled) { _swallowUp.Add(key); return (IntPtr)1; }
                }
            }
            return CallNextHookEx(_hook, code, w, l);
        }

        public void Dispose() => UnhookWindowsHookEx(_hook);
    }
}
