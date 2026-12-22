using System.Diagnostics;
using System.Reflection;
using Redline.Core.Diagnostics;
using Redline.Core.Updates;
using Redline.Ipc;

namespace Redline.Helper;

/// <summary>
/// Redline's release public key, built into the helper by the release job (derived from the signing secret).
/// Builds without it (local, CI) can't update themselves; the app then uses the admin prompt as before.
/// </summary>
static class ReleaseKey
{
    public static string? Pem { get; } = Load();

    static string? Load()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Redline.Helper.release-key.pem");
        return s is null ? null : new StreamReader(s).ReadToEnd();
    }
}

/// <summary>
/// Handles "install the newer helper that came with the app" without an admin prompt. The package must be signed by
/// Redline's release key, contain only the signed files, and be newer than this helper. It's copied into a folder only
/// administrators can write, checked again there, and that copy's installer then replaces this service.
/// </summary>
sealed class SelfUpdateHandler(IRequestHandler inner, string? releaseKeyPem, string stagingDir, string currentVersion,
    Action<string> launchInstaller) : IRequestHandler
{
    /// <summary>The real service: stage under Program Files and run the staged helper's installer.</summary>
    public static SelfUpdateHandler ForService(IRequestHandler inner) =>
        new(inner, ReleaseKey.Pem, InstallLayout.HelperDir("_update"), Composition.Version, LaunchInstaller);

    // The verified installer stops this service, copies itself to its versioned folder and starts it.
    static void LaunchInstaller(string staging) =>
        Process.Start(new ProcessStartInfo(Path.Combine(staging, "Redline.Helper.exe"), $"--install \"{staging}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = staging,
        });

    public event Action<IpcMessage>? Event { add => inner.Event += value; remove => inner.Event -= value; }
    public int SubscriberCount { get => inner.SubscriberCount; set => inner.SubscriberCount = value; }

    public async Task<IpcMessage> HandleAsync(IpcMessage req, CancellationToken ct)
    {
        if (req.Type != MessageTypes.UpdateHelper) return await inner.HandleAsync(req, ct);
        if (releaseKeyPem is null) return IpcMessage.Error(req.Id, "This helper can't update itself; Redline will ask for permission instead.");
        if (req.PayloadAs<UpdateHelperRequest>() is not { SourceDir.Length: > 0 } r || !Directory.Exists(r.SourceDir))
            return IpcMessage.Error(req.Id, "Couldn't find the new helper.");

        PackageCheck check;
        try { check = await Task.Run(() => HelperPackage.CopyVerified(r.SourceDir, stagingDir, releaseKeyPem, currentVersion), ct); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { check = PackageCheck.Fail(e.Message); }
        HelperLog.Write($"self-update from {r.SourceDir}: {check.Reason}{(check.Version is { } v ? $" ({v})" : "")}");
        if (!check.Ok) return IpcMessage.Error(req.Id, $"The new helper wasn't installed: {check.Reason}.");

        try { launchInstaller(stagingDir); }
        catch (Exception e) { HelperLog.Write("self-update launch failed: " + e.Message); return IpcMessage.Error(req.Id, "The new helper couldn't be started."); }
        return IpcMessage.OkFor(req.Id, null);
    }
}
