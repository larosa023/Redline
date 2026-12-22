// Release-job tool. The private key comes only from the REDLINE_SIGNING_KEY secret (PEM) and is never written to disk.
//   pubkey <out.pem>           write the matching public key (built into the helper)
//   sign <folder> <version>    write helper-manifest.json + .sig into the published helper folder
using System.Security.Cryptography;
using Redline.Core.Updates;

var key = Environment.GetEnvironmentVariable("REDLINE_SIGNING_KEY");
if (string.IsNullOrWhiteSpace(key)) { Console.WriteLine("REDLINE_SIGNING_KEY not set: skipping (helper won't self-update)."); return 0; }
switch (args)
{
    case ["pubkey", var output]:
        using (var ec = ECDsa.Create()) { ec.ImportFromPem(key); File.WriteAllText(output, ec.ExportSubjectPublicKeyInfoPem()); }
        Console.WriteLine($"public key → {output}");
        return 0;
    case ["sign", var folder, var version]:
        HelperPackage.Sign(folder, version, key);
        using (var ec = ECDsa.Create())
        {
            ec.ImportFromPem(key);
            var check = HelperPackage.Verify(folder, ec.ExportSubjectPublicKeyInfoPem(), "0.0.0");
            Console.WriteLine($"signed {folder} as {version}: {check.Reason}");
            return check.Ok ? 0 : 1;
        }
    default:
        Console.Error.WriteLine("usage: pubkey <out.pem> | sign <folder> <version>");
        return 2;
}
