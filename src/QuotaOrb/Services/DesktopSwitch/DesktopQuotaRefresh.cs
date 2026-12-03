using System.Security.Cryptography;
using System.Text;

namespace QuotaOrb.Services;

// Renew only a session owned by the vault, using a private profile. If QuotaOrb
// exits mid-query, recover a rotated login from that profile before using the vault again.
internal sealed class DesktopQuotaRefresh
{
    private readonly string root;
    private readonly DesktopLoginVault vault;
    private readonly IDesktopLoginProbe probe;

    internal DesktopQuotaRefresh(string dataRoot, DesktopLoginVault vault, IDesktopLoginProbe probe)
    {
        root = Path.Combine(Path.GetFullPath(dataRoot), "desktop-quota-refresh");
        this.vault = vault;
        this.probe = probe;
        SwitchFiles.PrivateDirectory(root);
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var id = Path.GetFileName(directory);
            if (Guid.TryParseExact(id, "N", out _)) Recover(id);
        }
    }

    internal async Task<QuotaSnapshot> RefreshAsync(string id, DesktopLoginSnapshot saved, DesktopIdentity identity, CancellationToken token)
    {
        var home = AttemptPath(id);
        SwitchFiles.PrivateDirectory(home);
        try
        {
            SwitchFiles.AtomicWrite(Path.Combine(home, "source.sha256"), Encoding.ASCII.GetBytes(DesktopLogin.Fingerprint(saved.Login)));
            SwitchFiles.AtomicWrite(Path.Combine(home, "auth.json"), saved.Login);
            return await probe.VerifyAsync(home, identity, token, refreshToken: true);
        }
        finally { Recover(id); }
    }

    internal void Recover(string id)
    {
        var home = AttemptPath(id);
        SwitchFiles.CheckPath(home);
        if (!Directory.Exists(home)) return;
        var source = Path.Combine(home, "source.sha256");
        if (File.Exists(source) && File.Exists(Path.Combine(home, "auth.json")) && vault.Has(id))
        {
            var saved = vault.LoadSnapshot(id);
            byte[]? refreshed = null;
            try
            {
                var originalHash = Encoding.ASCII.GetString(SwitchFiles.Read(source, 64));
                if (saved.AuthorizedForSwitching && (saved.PendingEnrollment || saved.ReleasedFromDesktop)
                    && originalHash == DesktopLogin.Fingerprint(saved.Login))
                {
                    try { refreshed = new DesktopAuthFile(home).Read(); }
                    catch (InvalidDataException) { /* An interrupted write cannot replace the intact vault. */ }
                    if (refreshed is not null && !DesktopLogin.Same(saved.Login, refreshed)
                        && DesktopLogin.Inspect(saved.Login).Matches(DesktopLogin.Inspect(refreshed)))
                        vault.Save(id, refreshed, saved.PendingEnrollment, saved.AuthorizedForSwitching, saved.ReleasedFromDesktop);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(saved.Login);
                if (refreshed is not null) CryptographicOperations.ZeroMemory(refreshed);
            }
        }
        // Keep the private profile if writing the rotated token to the vault throws.
        Discard(id);
    }

    internal void Discard(string id) => SwitchFiles.DeletePrivateAttempt(root, AttemptPath(id));

    private string AttemptPath(string id) => Guid.TryParseExact(id, "N", out _)
        ? Path.Combine(root, id)
        : throw new InvalidDataException("账号标识无效。");
}
