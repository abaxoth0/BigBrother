using Microsoft.Win32;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BigBrother.Security;

public static class ReleaseSignature
{
    public static RSA OpenTrustedKey()
    {
        if (!OperatingSystem.IsWindows())
            throw new IOException("Windows machine release key required.");
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var settings = machine.OpenSubKey(@"SOFTWARE\BigBrother\Updates");
        if (settings?.GetValue("ReleasePublicKey") is not string pem)
            throw new IOException("Provision the trusted BigBrother release public key on this machine.");
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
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
        if (key.KeySize < 3072 || string.IsNullOrEmpty(signature) || signature.Length > 2048 ||
            (file != $"BigBrother-{version}-Client-Update.exe" && file != $"BigBrother-{version}-Client-Setup.exe"))
            throw new IOException("Missing or invalid BigBrother release signature.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(signature); }
        catch (FormatException e) { throw new IOException("Invalid BigBrother release signature encoding.", e); }
        var message = Encoding.UTF8.GetBytes(string.Join("\n", "BigBrother release v1", version, file,
            size.ToString(CultureInfo.InvariantCulture), digest, ""));
        if (!key.VerifyData(message, bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new IOException("The update is not signed by the trusted BigBrother release key.");
    }
}
