using System.Text;
using QuotaOrb.Services;

internal static class SharedLoginChecks
{
    public static async Task RunAsync(string root, Action<string, bool> check)
    {
        Fixture New() => new(Path.Combine(root, Guid.NewGuid().ToString("N")));
        static string Data(Fixture f) => Path.Combine(f.Root, "data");
        static string RefreshProfile(Fixture f, AccountRecord account) =>
            Path.Combine(Data(f), "desktop-quota-refresh", account.Id);
        static Task<QuotaSnapshot> Expired(string _, DesktopIdentity __, CancellationToken ___) =>
            Task.FromException<QuotaSnapshot>(new CodexRpcException(-32000, "401 unauthorized"));

        {
            var f = New();
            f.Vault.Remove(f.B.Id);
            f.B.Email = "";
            f.Runtime.Running = true;
            FakeEnrollmentSession? session = null;
            var enrollment = new DesktopLoginEnrollment(Data(f), home => session = new(home, "b"));
            var access = new FakeAuthorizationProbe();
            var switcher = new DesktopSwitcher(Data(f), f.Runtime, f.Probe, enrollment, access);
            var authorized = await switcher.AuthorizeAsync(f.B, LoginMethod.Browser, _ => { }, default);
            var quota = await ((ISharedAccountLogin)switcher).ReadQuotaAsync(f.B, default);
            check("one official login gives both an initial quota and a saved switch authorization for a blank email",
                authorized.Success && authorized.Quota is { Email: "b@example.invalid", Plan: "plus" }
                && authorized.Quota.Snapshot.ServerAccountId == "account-b" && switcher.HasAuthorized(f.B)
                && session!.Requests.Count(method => method == "account/login/start") == 1);
            check("subsequent quota reads reuse the saved login without altering the active desktop",
                quota.Email == "b@example.invalid" && quota.Snapshot.ServerAccountId == "account-b"
                && access.Seen.Single() == DesktopLogin.AccessToken(f.Vault.Load(f.B.Id)) && f.Current().SequenceEqual(f.Original));
            f.B.Email = quota.Email;
            f.Runtime.Running = false;
            await switcher.SwitchAsync(f.B, [f.A, f.B], "codex", default);
            check("the same authorization can switch accounts without a second browser login",
                f.Runtime.Launches == 1 && f.Current().SequenceEqual(Fixture.Login("b", "enrolled"))
                && session!.Requests.Count(method => method == "account/login/start") == 1);
        }
        {
            var f = New();
            f.Runtime.Running = true;
            f.Vault.Save(f.A.Id, Fixture.Login("a", "older-vault"), authorizedForSwitching: true, releasedFromDesktop: true);
            var access = new FakeAuthorizationProbe { QuotaAction = Expired };
            ISharedAccountLogin shared = new DesktopSwitcher(Data(f), f.Runtime, f.Probe, authorizationProbe: access);
            var blocked = false;
            try { await shared.ReadQuotaAsync(f.A, default); }
            catch (SharedLoginUnavailableException) { blocked = true; }
            check("an active account uses live access only even if its saved copy was previously released",
                blocked && access.Seen.Single() == DesktopLogin.AccessToken(f.Original)
                && f.Probe.Calls == 0 && f.Current().SequenceEqual(f.Original));
            blocked = false;
            try { await shared.ReadQuotaAsync(f.B, default); }
            catch (SharedLoginUnavailableException) { blocked = true; }
            check("an old snapshot with unknown ownership never rotates in the background", blocked && f.Probe.Calls == 0);
        }
        foreach (var quotaFailsAfterRotation in new[] { false, true })
        {
            var f = New();
            var access = new FakeAuthorizationProbe { QuotaAction = Expired };
            var switcher = new DesktopSwitcher(Data(f), f.Runtime, f.Probe, authorizationProbe: access);
            await switcher.SwitchAsync(f.B, [f.A, f.B], "codex", default);
            var active = f.Current();
            f.Probe.Action = (home, identity, _) =>
            {
                if (home != RefreshProfile(f, f.A) || !f.Probe.RefreshRequested || identity.AccountId != "account-a")
                    throw new Exception("Renewal did not use the released account's private profile");
                if (!File.ReadAllBytes(Path.Combine(home, "auth.json")).SequenceEqual(f.Original))
                    throw new Exception("Renewal did not start with the outgoing desktop's latest login");
                File.WriteAllBytes(Path.Combine(home, "auth.json"), Fixture.Login("a", "rotated"));
                return quotaFailsAfterRotation
                    ? Task.FromException<QuotaSnapshot>(new IOException("synthetic network failure after rotation"))
                    : Task.FromResult(Fixture.Quota("a"));
            };
            AuthorizedQuota? quota = null;
            try { quota = await ((ISharedAccountLogin)switcher).ReadQuotaAsync(f.A, default); }
            catch (IOException) when (quotaFailsAfterRotation) { }
            check("released login commits rotated credentials even when the quota request fails: " + quotaFailsAfterRotation,
                (quotaFailsAfterRotation ? quota is null : quota?.Snapshot.ServerAccountId == "account-a")
                && f.Vault.Load(f.A.Id).SequenceEqual(Fixture.Login("a", "rotated"))
                && f.Current().SequenceEqual(active) && !Directory.Exists(RefreshProfile(f, f.A)));
        }
        {
            var f = New();
            var original = Fixture.Login("b", "awaiting-first-switch");
            f.Vault.Save(f.B.Id, original, pendingEnrollment: true);
            var home = RefreshProfile(f, f.B);
            SwitchFiles.PrivateDirectory(home);
            File.WriteAllText(Path.Combine(home, "source.sha256"), DesktopLogin.Fingerprint(original), Encoding.ASCII);
            File.WriteAllBytes(Path.Combine(home, "auth.json"), Fixture.Login("b", "interrupted-rotation"));
            _ = new DesktopSwitcher(Data(f), f.Runtime, f.Probe, authorizationProbe: new FakeAuthorizationProbe());
            check("restart recovers an interrupted refresh before removing the private profile",
                f.Vault.Load(f.B.Id).SequenceEqual(Fixture.Login("b", "interrupted-rotation"))
                && f.Vault.LoadSnapshot(f.B.Id).PendingEnrollment && !Directory.Exists(home)
                && f.Current().SequenceEqual(f.Original));
        }
    }
}
