using System.Security.Cryptography;
using Redline.Core.Tests.Fakes;
using Redline.Core.Updates;
using Xunit;

namespace Redline.Core.Tests.Updates;

public class HelperPackageTests
{
    static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    static string Public => Key.ExportSubjectPublicKeyInfoPem();
    static string Private => Key.ExportPkcs8PrivateKeyPem();

    static string MakePackage(TempDir dir, string version = "1.1.0")
    {
        var p = Directory.CreateDirectory(Path.Combine(dir.Path, "helper")).FullName;
        File.WriteAllText(Path.Combine(p, "Redline.Helper.exe"), "helper binary");
        Directory.CreateDirectory(Path.Combine(p, "runtimes"));
        File.WriteAllText(Path.Combine(p, "runtimes", "native.dll"), "native");
        HelperPackage.Sign(p, version, Private);
        return p;
    }

    [Fact]
    public void SignedPackage_Verifies()
    {
        using var dir = new TempDir();
        var r = HelperPackage.Verify(MakePackage(dir), Public, installedVersion: "1.0.1");
        Assert.True(r.Ok, r.Reason);
        Assert.Equal("1.1.0", r.Version);
    }

    [Fact]
    public void ChangedFile_Rejected()
    {
        using var dir = new TempDir();
        var p = MakePackage(dir);
        File.WriteAllText(Path.Combine(p, "Redline.Helper.exe"), "malware");
        Assert.Contains("doesn't match", HelperPackage.Verify(p, Public, "1.0.1").Reason);
    }

    [Fact]
    public void ExtraFile_Rejected()   // a planted DLL next to the helper would be loaded as SYSTEM
    {
        using var dir = new TempDir();
        var p = MakePackage(dir);
        File.WriteAllText(Path.Combine(p, "version.dll"), "planted");
        Assert.Contains("not in the signed list", HelperPackage.Verify(p, Public, "1.0.1").Reason);
    }

    [Fact]
    public void WrongKey_Rejected()
    {
        using var dir = new TempDir();
        var p = MakePackage(dir);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Contains("signature", HelperPackage.Verify(p, other.ExportSubjectPublicKeyInfoPem(), "1.0.1").Reason);
    }

    [Fact]
    public void EditedManifest_Rejected()
    {
        using var dir = new TempDir();
        var p = MakePackage(dir);
        var m = Path.Combine(p, HelperPackage.ManifestName);
        File.WriteAllText(m, File.ReadAllText(m).Replace("1.1.0", "9.9.9"));
        Assert.Contains("signature", HelperPackage.Verify(p, Public, "1.0.1").Reason);
    }

    [Theory]
    [InlineData("1.0.1")]
    [InlineData("1.0.0")]
    [InlineData("1.0.1-beta.3")]
    public void SameOrOlderVersion_Rejected(string version)
    {
        using var dir = new TempDir();
        Assert.Contains("not newer", HelperPackage.Verify(MakePackage(dir, version), Public, "1.0.1").Reason);
    }

    [Fact]
    public void ManifestPathEscapingTheFolder_Rejected()
    {
        using var dir = new TempDir();
        var p = Directory.CreateDirectory(Path.Combine(dir.Path, "helper")).FullName;
        File.WriteAllText(Path.Combine(dir.Path, "outside.exe"), "x");
        var manifest = """{"version":"1.1.0","files":{"../outside.exe":"00"}}""";
        File.WriteAllText(Path.Combine(p, HelperPackage.ManifestName), manifest);
        File.WriteAllBytes(Path.Combine(p, HelperPackage.SignatureName), HelperPackage.SignBytes(File.ReadAllBytes(Path.Combine(p, HelperPackage.ManifestName)), Private));
        Assert.Contains("path", HelperPackage.Verify(p, Public, "1.0.1").Reason);
    }

    [Fact]
    public void CopyVerified_CopiesOnlyListedFiles_AndChecksThemAtTheDestination()
    {
        using var dir = new TempDir();
        var p = MakePackage(dir);
        var dest = Path.Combine(dir.Path, "staging");
        var r = HelperPackage.CopyVerified(p, dest, Public, "1.0.1");
        Assert.True(r.Ok, r.Reason);
        Assert.True(File.Exists(Path.Combine(dest, "runtimes", "native.dll")));
        Assert.True(HelperPackage.Verify(dest, Public, "1.0.1").Ok);
    }
}
