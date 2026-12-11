using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace frontend.Services;

internal static class LogClipboard
{
    private const uint MoveableZeroed = 0x0042;
    private const uint UnicodeText = 13;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr memory);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

    internal static void WriteText(IntPtr owner, string text)
    {
        nuint bytes = ((nuint)text.Length + 1) * sizeof(char);
        IntPtr memory = GlobalAlloc(MoveableZeroed, bytes);
        if (memory == IntPtr.Zero) throw new Win32Exception();
        try
        {
            IntPtr target = GlobalLock(memory);
            if (target == IntPtr.Zero) throw new Win32Exception();
            try { Marshal.Copy(text.ToCharArray(), 0, target, text.Length); }
            finally { GlobalUnlock(memory); }

            var waiting = Stopwatch.StartNew();
            while (!OpenClipboard(owner))
            {
                if (waiting.Elapsed >= TimeSpan.FromMilliseconds(1800)) throw new Win32Exception();
                Thread.Sleep(20);
            }
            try
            {
                if (!EmptyClipboard() || SetClipboardData(UnicodeText, memory) == IntPtr.Zero)
                    throw new Win32Exception();
                memory = IntPtr.Zero; // Windows owns the published block.
            }
            finally { CloseClipboard(); }
        }
        finally { if (memory != IntPtr.Zero) GlobalFree(memory); }
    }
}
