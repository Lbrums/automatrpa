namespace AutomatRpa.Setup
{
    using System;
    using System.ComponentModel;
    using System.Runtime.InteropServices;
    using System.Threading;

    /// <summary>The window an unattended setup gives the engine: Burn 7 refuses to apply without one (ADR-014). A
    /// message-only window of the system's STATIC class, made with user32 alone, so it exists on Server Core, which has
    /// no WPF. Its thread pumps messages until the setup ends.</summary>
    internal sealed class HiddenWindow : IDisposable
    {
        private static readonly IntPtr MessageOnly = new IntPtr(-3);

        private HiddenWindow(IntPtr handle)
        {
            this.Handle = handle;
        }

        /// <summary>The window's handle.</summary>
        public IntPtr Handle { get; private set; }

        /// <summary>Makes the window on the calling thread.</summary>
        public static HiddenWindow Create()
        {
            var handle = CreateWindowEx(0, "STATIC", "AutomatRPA setup", 0, 0, 0, 0, 0, MessageOnly, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (handle == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return new HiddenWindow(handle);
        }

        /// <summary>Dispatches the thread's messages until <paramref name="done"/> is set.</summary>
        public static void Pump(WaitHandle done)
        {
            while (!done.WaitOne(50))
            {
                while (PeekMessage(out var message, IntPtr.Zero, 0, 0, 1))
                {
                    TranslateMessage(ref message);
                    DispatchMessage(ref message);
                }
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (this.Handle != IntPtr.Zero)
            {
                DestroyWindow(this.Handle);
                this.Handle = IntPtr.Zero;
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style, int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekMessage(out Message message, IntPtr window, uint first, uint last, uint remove);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TranslateMessage(ref Message message);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref Message message);

        [StructLayout(LayoutKind.Sequential)]
        private struct Message
        {
            public IntPtr Window;
            public uint Id;
            public IntPtr WParam;
            public IntPtr LParam;
            public uint Time;
            public int X;
            public int Y;
        }
    }
}
