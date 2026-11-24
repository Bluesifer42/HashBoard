using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace HashBoard.Native;

/// <summary>
/// Windows' own protection for small secrets (DPAPI). The data opens only for the same Windows account on the
/// same PC, so a copied file is useless anywhere else. That is why it is NOT used for the backup file itself:
/// a reinstall or a new account cannot open it. It only keeps the saved passphrase safe on this PC.
/// </summary>
internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr memory);

    const uint UiForbidden = 0x1;

    public static byte[] Protect(byte[] data) => Call(data, protect: true);
    public static byte[] Unprotect(byte[] data) => Call(data, protect: false);

    static byte[] Call(byte[] data, bool protect)
    {
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { cbData = data.Length, pbData = pin.AddrOfPinnedObject() };
            DataBlob output;
            bool ok = protect
                ? CryptProtectData(ref input, "HashBoard", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok) throw new CryptographicException($"Windows refused the request (error {Marshal.GetLastWin32Error()}).");
            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, result.Length);
                return result;
            }
            finally { LocalFree(output.pbData); }
        }
        finally { pin.Free(); }
    }
}
