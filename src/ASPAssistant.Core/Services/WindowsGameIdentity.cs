using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ASPAssistant.Core.Services;

// Only module-relative root slots are bounded by the loaded image; objects have their own validation.
internal readonly record struct LoadedGameImage(long Base, int Size)
{
    internal long Slot(int offset)
    {
        if (Base <= 0 || offset < 0 || (long)offset + sizeof(long) > Size || Base > long.MaxValue - offset)
            throw new InvalidDataException("The requested root is outside the loaded game module.");
        return Base + offset;
    }
}

internal static class WindowsGameIdentity
{
    private const string OfficialPublisher = "Shanghai Hypergryph Network Technology Co., Ltd.";

    internal static bool IsOfficialX64Client(string path)
    {
        if (!Path.GetFileName(path).Equals("Arknights.exe", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            // Hold this file against replacement across the architecture and signer checks.
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var pe = new PEReader(file);
            if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || !HasTrustedSignature(path)) return false;
            using var signer = X509Certificate.CreateFromSignedFile(path);
            using var certificate = new X509Certificate2(signer);
            return string.Equals(certificate.GetNameInfo(X509NameType.SimpleName, false),
                OfficialPublisher, StringComparison.OrdinalIgnoreCase);
        }
        catch (BadImageFormatException) { return false; }
        catch (CryptographicException) { return false; }
    }

    // Windows verifies the embedded Authenticode signature, including timestamp policy.
    // No UI and no network retrieval. No fixed file version, size or certificate thumbprint.
    private static bool HasTrustedSignature(string path)
    {
        var verify = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        var name = Marshal.StringToCoTaskMemUni(path);
        var info = IntPtr.Zero;
        try
        {
            var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = name };
            info = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
            Marshal.StructureToPtr(file, info, false);
            var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UI = 2 /* NONE */,
                Choice = 1 /* FILE */, File = info, Flags = 0x1000 /* CACHE_ONLY_URL_RETRIEVAL */ };
            return WinVerifyTrust(new IntPtr(-1), ref verify, ref data) == 0;
        }
        finally { Marshal.FreeHGlobal(info); Marshal.FreeCoTaskMem(name); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile { public uint Size; public IntPtr Path, File, KnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr Policy, Client;
        public uint UI, Revocation, Choice;
        public IntPtr File;
        public uint Action;
        public IntPtr State, Url;
        public uint Flags, Context;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
}
