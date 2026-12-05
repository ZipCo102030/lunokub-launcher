using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Lunokub;

internal static class CatalogCredential
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    public static string? Read()
    {
        if (Environment.GetEnvironmentVariable("LUNOKUB_CURSEFORGE_API_KEY")?.Trim() is { Length: > 0 } key)
            return key;

        const string fileName = "curseforge.dpapi";
        return ReadProtected(Path.Combine(new SettingsStore().DataDirectory, fileName))
            ?? ReadProtected(Path.Combine(AppContext.BaseDirectory, fileName));
    }

    private static string? ReadProtected(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 4096)
                return null;
            byte[] encrypted = Convert.FromHexString(File.ReadAllText(path).Trim());
            var handle = GCHandle.Alloc(encrypted, GCHandleType.Pinned);
            try
            {
                var input = new Blob { Length = encrypted.Length, Data = handle.AddrOfPinnedObject() };
                const uint prohibitDialogs = 1;
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, prohibitDialogs, out var output))
                    return null;
                try
                {
                    if (output.Length is <= 0 or > 1024)
                        return null;
                    byte[] clear = new byte[output.Length];
                    try
                    {
                        Marshal.Copy(output.Data, clear, 0, clear.Length);
                        string key = Encoding.Unicode.GetString(clear).TrimEnd('\0').Trim();
                        return key.Length > 0 ? key : null;
                    }
                    finally
                    {
                        Array.Clear(clear);
                    }
                }
                finally
                {
                    for (int i = 0; i < output.Length; i++)
                        Marshal.WriteByte(output.Data, i, 0);
                    LocalFree(output.Data);
                }
            }
            finally
            {
                handle.Free();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }
}
