namespace AutomatRpa.Setup
{
    using System;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Security;

    /// <summary>The secrets typed in the wizard (RF-011, RNF-003): kept as <see cref="SecureString"/>, compared and
    /// written to the CLI's standard input without a managed string, and cleared once the configuration ran. They never
    /// reach an engine variable, a command line, an environment variable or the log.</summary>
    internal static class Secrets
    {
        /// <summary>Whether the two secrets are equal, in a time that does not depend on where they differ.</summary>
        public static bool Equal(SecureString a, SecureString b)
        {
            var left = IntPtr.Zero;
            var right = IntPtr.Zero;
            try
            {
                left = Marshal.SecureStringToGlobalAllocUnicode(a);
                right = Marshal.SecureStringToGlobalAllocUnicode(b);
                var difference = a.Length ^ b.Length;
                var length = Math.Min(a.Length, b.Length);
                for (var i = 0; i < length; i++)
                {
                    difference |= Marshal.ReadInt16(left, i * 2) ^ Marshal.ReadInt16(right, i * 2);
                }

                return difference == 0;
            }
            finally
            {
                Free(left);
                Free(right);
            }
        }

        /// <summary>Writes <paramref name="secret"/> and a line break to <paramref name="input"/>, a character at a
        /// time, so that no string holds it.</summary>
        public static void WriteLine(TextWriter input, SecureString secret)
        {
            var pointer = IntPtr.Zero;
            try
            {
                pointer = Marshal.SecureStringToGlobalAllocUnicode(secret);
                for (var i = 0; i < secret.Length; i++)
                {
                    input.Write((char)Marshal.ReadInt16(pointer, i * 2));
                }

                input.Write('\n');
            }
            finally
            {
                Free(pointer);
            }
        }

        /// <summary>A secure copy of <paramref name="text"/>, for the enrollment code read from the CLI.</summary>
        public static SecureString From(string text)
        {
            var secret = new SecureString();
            foreach (var c in text)
            {
                secret.AppendChar(c);
            }

            secret.MakeReadOnly();
            return secret;
        }

        private static void Free(IntPtr pointer)
        {
            if (pointer != IntPtr.Zero)
            {
                Marshal.ZeroFreeGlobalAllocUnicode(pointer);
            }
        }
    }
}
