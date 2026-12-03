using QuotaOrb.Services;

internal static class SharedAccountServiceChecks
{
    internal static async Task RunAsync(string root, CodexInstallation installation, Action<string, bool> check)
    {
        CodexClient.Reset();
        using var store = new LocalStore(Path.Combine(root, "SharedAuthorization"));
        var login = new FakeSharedAccountLogin();
        using var service = new AccountService(store, installation, login);
        var shared = new AccountRecord { Name = "Shared test" };
        service.AddAccount(shared);
        var handoffs = 0;
        var result = await service.LoginAsync(shared, default, present: _ => handoffs++);
        var persisted = store.Load().Accounts.Single();
        check("one account authorization saves its verified email and quota without creating a second login profile",
            result.Success && login.HasAuthorized(shared) && handoffs == 1 && persisted.AuthState == "ready"
            && persisted.Email == shared.Id + "@example.invalid" && persisted.Snapshot?.ServerAccountId == shared.Id
            && !Directory.Exists(store.ProfilePath(shared.Id)));

        var legacySwitch = new AccountRecord { Name = "Previously authorized for switching" };
        service.AddAccount(legacySwitch);
        login.Saved.Add(legacySwitch.Id);
        await service.RefreshAllAsync(force: true);
        check("batch quota refresh includes older switch-only accounts without prompting for another login",
            login.Queries.SequenceEqual(new[] { shared.Id, legacySwitch.Id })
            && legacySwitch.AuthState == "ready" && legacySwitch.Snapshot?.ServerAccountId == legacySwitch.Id
            && CodexClient.Queries.Count == 0 && handoffs == 1);

        var legacyQuota = new AccountRecord { Name = "Previously authorized for quota", AuthState = "ready" };
        legacyQuota.Email = legacyQuota.Id + "@example.invalid";
        service.AddAccount(legacyQuota);
        Directory.CreateDirectory(store.ProfilePath(legacyQuota.Id));
        await service.RefreshAsync(legacyQuota);
        check("existing quota-only authorization remains usable", CodexClient.Queries.GetValueOrDefault(legacyQuota.Id) == 1
            && legacyQuota.Snapshot?.ServerAccountId == legacyQuota.Id);
        login.Saved.Add(legacyQuota.Id);
        login.Unavailable = true;
        await service.RefreshAsync(legacyQuota);
        check("an existing separate quota login can serve as fallback when the shared login needs an update",
            CodexClient.Queries.GetValueOrDefault(legacyQuota.Id) == 2 && legacyQuota.LastError is null);

        login.HasPending = true;
        var blocked = false;
        try { await service.RemoveAsync(legacyQuota); }
        catch (InvalidOperationException) { blocked = true; }
        check("a pending switch blocks deletion before even the legacy logout", blocked && CodexClient.Logouts == 0);
        login.HasPending = false;
        await service.RemoveAsync(shared);
        check("removing a shared-only account removes the local authorization without calling Codex logout",
            !service.Data.Accounts.Contains(shared) && !login.HasAuthorized(shared) && CodexClient.Logouts == 0);
    }
}

internal sealed class FakeSharedAccountLogin : ISharedAccountLogin
{
    public bool HasPending { get; set; }
    public bool Unavailable { get; set; }
    public HashSet<string> Saved { get; } = [];
    public List<string> Queries { get; } = [];
    public bool HasAuthorized(AccountRecord account) => Saved.Contains(account.Id);
    public Task<LoginResult> AuthorizeAsync(AccountRecord account, LoginMethod method, Action<LoginPrompt> present, CancellationToken token)
    {
        present(new(method, new Uri("https://auth.openai.com/authorize?state=synthetic"), null, DateTimeOffset.UtcNow.AddMinutes(15)));
        Saved.Add(account.Id);
        return Task.FromResult(new LoginResult(true, false, "Saved") { Quota = Quota(account) });
    }
    public Task<AuthorizedQuota> ReadQuotaAsync(AccountRecord account, CancellationToken token)
    {
        Queries.Add(account.Id);
        if (Unavailable) throw new SharedLoginUnavailableException("Synthetic stale login");
        return Task.FromResult(Quota(account));
    }
    public void RemoveSaved(AccountRecord account) => Saved.Remove(account.Id);

    private static AuthorizedQuota Quota(AccountRecord account) =>
        new(account.Id + "@example.invalid", "plus", new(DateTimeOffset.UtcNow, account.Id, true,
            new() { ["codex"] = new("codex", null, "plus", null, null, null, null, null) }, 0, []));
}
