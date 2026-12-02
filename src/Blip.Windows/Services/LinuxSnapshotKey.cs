using System.Diagnostics;
using System.Security.Cryptography;

namespace Blip.Windows.Services;

/// <summary>Encrypt the optional Linux snapshot with a random key in the desktop Secret Service.</summary>
internal sealed class LinuxSnapshotKey
{
    private const int NonceSize = 12, TagSize = 16, KeySize = 32;
    private readonly object _gate = new();
    private byte[]? _key;

    public byte[] Protect(byte[] plain)
    {
        var blob = new byte[NonceSize + TagSize + plain.Length];
        var nonce = blob.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(Key(create: true), TagSize);
        aes.Encrypt(nonce, plain, blob.AsSpan(NonceSize + TagSize), blob.AsSpan(NonceSize, TagSize));
        return blob;
    }

    public byte[] Unprotect(byte[] blob)
    {
        if (blob.Length < NonceSize + TagSize) throw new CryptographicException("Invalid snapshot");
        var plain = new byte[blob.Length - NonceSize - TagSize];
        using var aes = new AesGcm(Key(create: false), TagSize);
        aes.Decrypt(blob.AsSpan(0, NonceSize), blob.AsSpan(NonceSize + TagSize), blob.AsSpan(NonceSize, TagSize), plain);
        return plain;
    }

    private byte[] Key(bool create)
    {
        lock (_gate)
        {
            if (_key is not null) return _key;
            // Two desktop instances starting together must agree on the first key.
            using var mutex = new Mutex(false, "Blip.SnapshotKey.v1");
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("Keyring busy");
            }
            catch (AbandonedMutexException) { /* the previous process exited holding the mutex */ }
            try
            {
                var (code, value, error) = SecretTool(null);
                if (code == 0)
                {
                    var key = Convert.FromBase64String(value.Trim());
                    if (key.Length != KeySize) throw new CryptographicException("Invalid snapshot key");
                    return _key = key;
                }
                if (!create || code != 1 || error.Length != 0) throw new IOException("Keyring unavailable");
                var fresh = RandomNumberGenerator.GetBytes(KeySize);
                if (SecretTool(Convert.ToBase64String(fresh)).Code != 0) throw new IOException("Keyring unavailable");
                return _key = fresh;
            }
            finally { mutex.ReleaseMutex(); }
        }
    }

    private static (int Code, string Value, string Error) SecretTool(string? secret)
    {
        var start = new ProcessStartInfo("/usr/bin/secret-tool")
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(secret is null ? "lookup" : "store");
        if (secret is not null) start.ArgumentList.Add("--label=Blip message cache");
        start.ArgumentList.Add("application");
        start.ArgumentList.Add("blip-desktop-snapshot-v1");
        using var process = Process.Start(start) ?? throw new IOException("Keyring unavailable");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (secret is not null) process.StandardInput.Write(secret);
        process.StandardInput.Close();
        if (!process.WaitForExit(3000))
        {
            process.Kill();
            throw new IOException("Keyring timed out");
        }
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}
