using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Redline.Core.Updates;

public sealed record PackageCheck(bool Ok, string Reason, string? Version = null)
{
    public static PackageCheck Fail(string reason) => new(false, reason);
}

/// <summary>
/// A signed list of the helper's files. The release build signs it with a private key only GitHub's release job holds;
/// the helper (running as SYSTEM) installs an update only if the signature checks out with the public key built into it,
/// every file matches, there are no extra files, nothing points outside the folder, and the version is newer.
/// </summary>
public static class HelperPackage
{
    public const string ManifestName = "helper-manifest.json";
    public const string SignatureName = "helper-manifest.sig";

    sealed record Manifest(string Version, Dictionary<string, string> Files);

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    // ---- release side ----

    /// <summary>Writes the manifest (every file's SHA-256) and its signature into <paramref name="folder"/>.</summary>
    public static void Sign(string folder, string version, string privateKeyPem)
    {
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))
            .Where(r => r is not (ManifestName or SignatureName))
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToDictionary(r => r, r => Hash(Path.Combine(folder, r)));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Manifest(version, files), Json);
        File.WriteAllBytes(Path.Combine(folder, ManifestName), bytes);
        File.WriteAllBytes(Path.Combine(folder, SignatureName), SignBytes(bytes, privateKeyPem));
    }

    public static byte[] SignBytes(byte[] data, string privateKeyPem)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(privateKeyPem);
        return key.SignData(data, HashAlgorithmName.SHA256);
    }

    // ---- install side ----

    public static PackageCheck Verify(string folder, string publicKeyPem, string installedVersion)
    {
        var (m, error) = ReadSigned(folder, publicKeyPem);
        if (m is null) return PackageCheck.Fail(error!);
        if (SemVer.Compare(m.Version, installedVersion) <= 0)
            return PackageCheck.Fail($"version {m.Version} is not newer than the installed {installedVersion}");

        foreach (var (rel, hash) in m.Files)
        {
            if (Resolve(folder, rel) is not { } path) return PackageCheck.Fail($"unsafe path in manifest: {rel}");
            if (!File.Exists(path)) return PackageCheck.Fail($"missing file: {rel}");
            if (!string.Equals(Hash(path), hash, StringComparison.OrdinalIgnoreCase)) return PackageCheck.Fail($"{rel} doesn't match the signed list");
        }
        var listed = new HashSet<string>(m.Files.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(folder, f).Replace('\\', '/');
            if (rel is ManifestName or SignatureName) continue;
            if (!listed.Contains(rel)) return PackageCheck.Fail($"{rel} is not in the signed list");
        }
        return new PackageCheck(true, "ok", m.Version);
    }

    /// <summary>
    /// Copies only the signed files (plus manifest and signature) into <paramref name="dest"/> and verifies them again
    /// there. Callers pass a folder only administrators can write, so nothing can change between check and install.
    /// </summary>
    public static PackageCheck CopyVerified(string source, string dest, string publicKeyPem, string installedVersion)
    {
        var first = Verify(source, publicKeyPem, installedVersion);
        if (!first.Ok) return first;
        var (m, _) = ReadSigned(source, publicKeyPem);
        if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
        Directory.CreateDirectory(dest);
        foreach (var rel in m!.Files.Keys.Append(ManifestName).Append(SignatureName))
        {
            var to = Resolve(dest, rel)!;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(Resolve(source, rel)!, to, overwrite: true);
        }
        return Verify(dest, publicKeyPem, installedVersion);
    }

    static (Manifest?, string?) ReadSigned(string folder, string publicKeyPem)
    {
        var mPath = Path.Combine(folder, ManifestName);
        var sPath = Path.Combine(folder, SignatureName);
        if (!File.Exists(mPath) || !File.Exists(sPath)) return (null, "no signed manifest in this package");
        var bytes = File.ReadAllBytes(mPath);
        using (var key = ECDsa.Create())
        {
            key.ImportFromPem(publicKeyPem);
            if (!key.VerifyData(bytes, File.ReadAllBytes(sPath), HashAlgorithmName.SHA256))
                return (null, "the signature doesn't match Redline's release key");
        }
        try
        {
            var m = JsonSerializer.Deserialize<Manifest>(bytes, Json);
            return m is { Version.Length: > 0, Files: not null } ? (m, null) : (null, "manifest is incomplete");
        }
        catch (JsonException) { return (null, "manifest can't be read"); }
    }

    /// <summary>Full path for a manifest entry, or null if it is absolute or escapes the folder.</summary>
    static string? Resolve(string folder, string rel)
    {
        if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel) || rel.Contains(':')) return null;
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? full : null;
    }

    static string Hash(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }
}

/// <summary>Version order: 1.0.0-beta.2 &lt; 1.0.0-beta.10 &lt; 1.0.0 &lt; 1.0.1. Build metadata (+…) is ignored.</summary>
public static class SemVer
{
    public static int Compare(string a, string b)
    {
        static (int[] Core, string[]? Pre) Parse(string v)
        {
            v = v.Split('+')[0];
            var dash = v.IndexOf('-');
            var core = (dash < 0 ? v : v[..dash]).Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
            return (core, dash < 0 ? null : v[(dash + 1)..].Split('.'));
        }
        var (ca, pa) = Parse(a);
        var (cb, pb) = Parse(b);
        for (var i = 0; i < Math.Max(ca.Length, cb.Length); i++)
        {
            var c = (i < ca.Length ? ca[i] : 0).CompareTo(i < cb.Length ? cb[i] : 0);
            if (c != 0) return c;
        }
        if (pa is null || pb is null) return pa is null ? (pb is null ? 0 : 1) : -1;
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            if (i >= pa.Length) return -1;
            if (i >= pb.Length) return 1;
            var na = int.TryParse(pa[i], out var x); var nb = int.TryParse(pb[i], out var y);
            var c = na && nb ? x.CompareTo(y) : na ? -1 : nb ? 1 : string.CompareOrdinal(pa[i], pb[i]);
            if (c != 0) return c;
        }
        return 0;
    }
}
