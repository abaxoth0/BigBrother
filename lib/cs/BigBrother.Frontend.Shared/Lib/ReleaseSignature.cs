using Microsoft.Win32;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BigBrother.Security;

public static class ReleaseSignature
{
    private const int MaxKeyBytes = 8192;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegGetValue(nint key, string subkey, string name,
        uint flags, out uint type, [Out] byte[] data, ref int size);

    public static RSA OpenTrustedKey(string? installDirectory = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new IOException("Windows machine release key required.");

        const uint readString = 0x00000002, use64BitView = 0x00010000, noExpansion = 0x10000000;
        const int notFound = 2;
        var bytes = new byte[MaxKeyBytes * 2];
        int length = bytes.Length;
        int result = RegGetValue((nint)RegistryHive.LocalMachine, @"SOFTWARE\BigBrother\Updates", "ReleasePublicKey",
            readString | use64BitView | noExpansion, out _, bytes, ref length);
        if (result != 0 && result != notFound)
            throw new IOException("Cannot read the machine release key.", new Win32Exception(result));
        string? configured = result == notFound ? null : Encoding.Unicode.GetString(bytes, 0, length).TrimEnd('\0');
        return LoadTrustedKey(configured, installDirectory ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")));
    }

    internal static RSA LoadTrustedKey(string? configured, string installDirectory)
    {
        if (configured == null)
        {
            var file = new FileInfo(Path.Combine(installDirectory, "release-public.pem"));
            if (!file.Exists || file.Length > MaxKeyBytes || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The installed release key is missing or invalid. Repair the BigBrother installation.");
            configured = File.ReadAllText(file.FullName);
        }

        var pem = configured.AsSpan().Trim();
        if (!PemEncoding.TryFind(pem, out var fields) || !pem[fields.Label].SequenceEqual("PUBLIC KEY") ||
            pem[fields.Location].Length != pem.Length)
            throw new IOException("Invalid release public key PEM.");
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            if (rsa.KeySize is < 3072 or > 8192)
                throw new IOException("Expected a 3072- to 8192-bit RSA release key.");
            return rsa;
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }

    public static void Verify(RSA key, string version, string file, long size, string digest, string? signature)
    {
        if (key.KeySize is < 3072 or > 8192 ||
            (file != $"BigBrother-{version}-Client-Update.exe" && file != $"BigBrother-{version}-Client-Setup.exe"))
            throw new IOException("Missing or invalid BigBrother release signature.");
        var message = Encoding.UTF8.GetBytes(string.Join("\n", "BigBrother release v1", version, file,
            size.ToString(CultureInfo.InvariantCulture), digest, ""));
        VerifySignatures(key, message, signature);
    }

    public static void VerifySignatures(RSA key, byte[] message, string? signatures)
    {
        if (key.KeySize is < 3072 or > 8192 || string.IsNullOrEmpty(signatures) || signatures.Length > 4096)
            throw new IOException("Missing or invalid BigBrother release signature.");
        var parts = signatures.Split('.');
        if (parts.Length > 4 || parts.Any(string.IsNullOrEmpty))
            throw new IOException("Invalid BigBrother signature list.");
        bool trusted = false;
        foreach (var part in parts)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(part); }
            catch (FormatException e) { throw new IOException("Invalid BigBrother release signature encoding.", e); }
            if (bytes.Length is < 384 or > 1024) throw new IOException("Unexpected release signature size.");
            if (bytes.Length == key.KeySize / 8 && key.VerifyData(message, bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                trusted = true;
        }
        if (!trusted) throw new IOException("The update is not signed by the trusted BigBrother release key.");
    }
}
