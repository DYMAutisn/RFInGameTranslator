using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

// Windows DPAPI, current-user scope; no UI and no disk access by this class.
// The caller owns and must clear its plaintext byte arrays when no longer needed.
public static class ProfileCrypto
{
    private const int CryptprotectUiForbidden = 0x1;
    private const int MaxInputLength = 16 * 1024 * 1024;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static byte[] Encrypt(byte[] plaintext) { return Transform(plaintext, false); }
    public static byte[] Decrypt(byte[] ciphertext) { return Transform(ciphertext, true); }

    private static byte[] Transform(byte[] data, bool decrypt)
    {
        if (data == null) throw new ArgumentNullException("data");
        if (data.Length > MaxInputLength + (decrypt ? 65536 : 0)) throw new ArgumentException("Data exceeds the supported size limit.", "data");
        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            throw new PlatformNotSupportedException("Windows DPAPI is required; no plaintext fallback is available.");

        DataBlob input = new DataBlob();
        DataBlob output = new DataBlob();
        try
        {
            input.Size = data.Length;
            // Allocate even for empty input, avoiding a null pointer passed to native code.
            input.Data = Marshal.AllocHGlobal(Math.Max(1, data.Length));
            if (data.Length != 0) Marshal.Copy(data, 0, input.Data, data.Length);
            bool ok = decrypt
                ? CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptprotectUiForbidden, out output)
                : CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptprotectUiForbidden, out output);
            if (!ok)
            {
                int error = Marshal.GetLastWin32Error();
                throw new CryptographicException("Windows DPAPI operation failed.", new Win32Exception(error));
            }
            if (output.Size < 0 || output.Size > MaxInputLength + 65536 || (output.Size > 0 && output.Data == IntPtr.Zero))
                throw new CryptographicException("Windows DPAPI returned invalid output.");
            byte[] result = new byte[output.Size];
            if (output.Size != 0) Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            if (input.Data != IntPtr.Zero)
            {
                ZeroMemory(input.Data, input.Size);
                Marshal.FreeHGlobal(input.Data);
            }
            if (output.Data != IntPtr.Zero)
            {
                // Unprotect output contains plaintext; wipe both paths before LocalFree.
                if (output.Size > 0 && output.Size <= MaxInputLength + 65536) ZeroMemory(output.Data, output.Size);
                LocalFree(output.Data);
            }
        }
    }

    private static void ZeroMemory(IntPtr address, int length)
    {
        // Marshal.WriteByte works on old Unity/Mono versions without relying on newer APIs.
        for (int i = 0; i < length; i++) Marshal.WriteByte(address, i, 0);
    }
}
