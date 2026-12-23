using BigBrother.Security;
using frontend.Services;
using System.Security.Cryptography;

internal static class ReleaseKeyTests
{
    public static void Run(string root)
    {
        var install = Directory.CreateDirectory(Path.Combine(root, "key-upgrade")).FullName;
        var payload = Directory.CreateDirectory(Path.Combine(root, "key-payload")).FullName;
        var backup = Path.Combine(root, "key-backup");
        const string name = "release-public.pem";
        using var signer = RSA.Create(3072);
        string pem = signer.ExportSubjectPublicKeyInfoPem();
        using var next = RSA.Create(3072);
        byte[] index = "release"u8.ToArray();
        string Sign(RSA key) => Convert.ToBase64String(key.SignData(index, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        string signatures = Sign(next) + "." + Sign(signer);
        ReleaseSignature.VerifySignatures(signer, index, signatures);
        ReleaseSignature.VerifySignatures(next, index, signatures);
        try
        {
            ReleaseSignature.VerifySignatures(signer, index, Sign(next));
            throw new Exception("An unrelated release key was trusted.");
        }
        catch (IOException) { }

        void Reject(string? configured)
        {
            try { using var ignored = ReleaseSignature.LoadTrustedKey(configured, install); }
            catch (IOException) { return; }
            throw new Exception("Accepted an invalid or missing release key.");
        }

        Reject(null);
        Directory.CreateDirectory(Path.Combine(payload, "GUI"));
        var names = new[] { "client-version.txt", "BigBrother Client Daemon.exe", "GUI/BigBrother Client.exe", name };
        foreach (var entry in names)
            File.WriteAllText(Path.Combine(payload, entry), entry == name ? pem : "4.0.0");
        File.WriteAllLines(Path.Combine(payload, UpdatePayload.InventoryName),
            names.Select(entry => UpdateSnapshot.Hash(Path.Combine(payload, entry)) + "\t" + entry));
        var prior = UpdateSnapshot.Capture(install, backup, (_, _) => "");
        var update = UpdatePayload.Read(payload, "4.0.0");
        update.RecordAddedPaths(prior);
        update.Install(install, prior);
        using (var installed = ReleaseSignature.LoadTrustedKey(null, install))
        {
            if (installed.ExportSubjectPublicKeyInfoPem() != pem)
                throw new Exception("The updated installation lost its release key.");
        }

        using var weak = RSA.Create(2048);
        Reject(weak.ExportSubjectPublicKeyInfoPem());
        Reject(signer.ExportPkcs8PrivateKeyPem());
        Reject("");
        Reject(pem + "\n" + pem);

        File.WriteAllText(Path.Combine(install, name), "bad file");
        Reject(null);
        using var fromRegistry = ReleaseSignature.LoadTrustedKey(pem, install);
        if (fromRegistry.ExportSubjectPublicKeyInfoPem() != pem)
            throw new Exception("Machine release key override ignored.");
        prior.Restore(install, backup, (_, _, _) => {});
        if (File.Exists(Path.Combine(install, name)))
            throw new Exception("Rollback retained an added release key.");
        Console.WriteLine("PASS: installed release key, machine override, key validation and update rollback.");
    }
}
