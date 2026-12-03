using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace QuotaOrb.Services;

public interface IDesktopRuntime
{
    string Home { get; }
    Task ValidateAsync(CancellationToken token);
    void RequireStopped();
    Task LaunchAsync(CancellationToken token);
}

public interface IDesktopLoginProbe
{
    Task<QuotaSnapshot> VerifyAsync(string home, DesktopIdentity expected, CancellationToken token, bool refreshToken = false);
}

public sealed class DesktopSwitcher : ISharedAccountLogin
{
    private readonly DesktopLoginVault vault;
    private readonly IDesktopRuntime runtime;
    private readonly IDesktopLoginProbe probe;
    private readonly DesktopAuthFile auth;
    private readonly DesktopLoginEnrollment? enrollment;
    private readonly IDesktopAuthorizationProbe? authorizationProbe;
    private readonly DesktopQuotaRefresh? quotaRefresh;
    private readonly ConcurrentDictionary<string, AuthorizationCheckResult> authorizationChecks = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> accountMessages = new(StringComparer.Ordinal);
    private string? recoveryMessage;
    public bool HasPending => vault.HasPending;
    public event Action? Changed;

    public DesktopSwitcher(string dataRoot, IDesktopRuntime runtime, IDesktopLoginProbe probe, DesktopLoginEnrollment? enrollment = null, IDesktopAuthorizationProbe? authorizationProbe = null)
    {
        vault = new(dataRoot); this.runtime = runtime; this.probe = probe; this.enrollment = enrollment; auth = new(runtime.Home);
        this.authorizationProbe = authorizationProbe;
        if (authorizationProbe is not null) quotaRefresh = new(dataRoot, vault, probe);
    }

    public string GetAuthorizationMessage(AccountRecord? account)
    {
        if (account is null) return "请选择一个账号。";
        if (authorizationChecks.TryGetValue(account.Id, out var result))
            return $"「{account.Name}」{result.Summary}（{result.CheckedAt.ToLocalTime():MM/dd HH:mm}）。{result.Advice}";
        return GetAuthorizationState(account) switch
        {
            DesktopAuthorizationState.Authorized => $"「{account.Name}」已保存切换授权，尚未在线检查。",
            DesktopAuthorizationState.Legacy => $"「{account.Name}」需要重新授权。请点击“登录授权”。",
            DesktopAuthorizationState.Unavailable => $"「{account.Name}」本地切换授权无法读取或账号不匹配，请重新授权。",
            _ => $"「{account.Name}」尚未开通切换。登录授权一次即可查询和切换。"
        };
    }

    public string? GetOperationMessage(AccountRecord? account)
    {
        if (recoveryMessage is { } recovery) return recovery;
        return account is not null && accountMessages.TryGetValue(account.Id, out var message)
            && message != SavedAuthorizationMessage(account) ? "上次操作：" + message : null;
    }

    public async Task CheckAllAuthorizationsAsync(IReadOnlyList<AccountRecord> accounts, Action<AuthorizationCheckResult> report, CancellationToken token)
    {
        if (!await gate.WaitAsync(0, token)) throw new InvalidOperationException("请等当前切换或授权结束。");
        try
        {
            RequireNoPending();
            if (authorizationProbe is null) throw new InvalidOperationException("切换授权检查组件不可用。");
            foreach (var account in accounts)
            {
                token.ThrowIfCancellationRequested();
                byte[]? bytes = null;
                var contactingServer = false;
                AuthorizationCheckState state;
                try
                {
                    if (!vault.Has(account.Id)) state = AuthorizationCheckState.Missing;
                    else
                    {
                        var saved = vault.LoadSnapshot(account.Id); bytes = saved.Login;
                        var identity = DesktopLogin.Inspect(bytes);
                        DesktopLogin.MatchAccount(identity, account);
                        if (!saved.AuthorizedForSwitching) state = AuthorizationCheckState.Legacy;
                        else
                        {
                            // A running desktop may already have newer tokens. Read only;
                            // a fresh independent authorization must still take precedence.
                            if (!saved.PendingEnrollment)
                            {
                                byte[]? current = null;
                                try
                                {
                                    current = ReadCurrentLogin();
                                    if (current is not null && DesktopLogin.Inspect(current).Matches(identity))
                                    { Clear(bytes); bytes = current; current = null; }
                                }
                                finally { Clear(current); }
                            }
                            var accessToken = DesktopLogin.AccessToken(bytes);
                            contactingServer = true;
                            state = await authorizationProbe.CheckAsync(accessToken, identity, token);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is CryptographicException or InvalidDataException or JsonException)
                { state = AuthorizationCheckState.Unavailable; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or CodexRpcException)
                { state = contactingServer ? AuthorizationCheckState.Unconfirmed : AuthorizationCheckState.Unavailable; }
                finally { Clear(bytes); }
                var result = new AuthorizationCheckResult(account.Id, account.Name, state, DateTimeOffset.UtcNow);
                authorizationChecks[account.Id] = result;
                accountMessages.TryRemove(account.Id, out _);
                report(result);
                Changed?.Invoke();
            }
        }
        finally { gate.Release(); }
    }

    public bool HasSaved(AccountRecord account) => vault.Has(account.Id);
    public DesktopAuthorizationState GetAuthorizationState(AccountRecord account)
    {
        if (!vault.Has(account.Id)) return DesktopAuthorizationState.Missing;
        byte[]? login = null;
        try
        {
            var saved = vault.LoadSnapshot(account.Id); login = saved.Login;
            DesktopLogin.MatchAccount(DesktopLogin.Inspect(login), account, allowMissingEmail: saved.AuthorizedForSwitching);
            return saved.AuthorizedForSwitching ? DesktopAuthorizationState.Authorized : DesktopAuthorizationState.Legacy;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or JsonException)
        { return DesktopAuthorizationState.Unavailable; }
        finally { Clear(login); }
    }
    public bool HasAuthorized(AccountRecord account) => GetAuthorizationState(account) == DesktopAuthorizationState.Authorized;
    public string GetMessage(AccountRecord? account)
    {
        if (recoveryMessage is { } recovery) return recovery;
        if (account is null) return "请选择需要授权或切换的账号。";
        if (accountMessages.TryGetValue(account.Id, out var message)) return message;
        return GetAuthorizationState(account) switch
        {
            DesktopAuthorizationState.Authorized => SavedAuthorizationMessage(account),
            DesktopAuthorizationState.Legacy => "旧版桌面登录需要重新授权，请点击“登录授权”。",
            DesktopAuthorizationState.Unavailable => "此账号的登录缓存无法确认，请点击“登录授权”重试。",
            _ => "请点击“登录授权”，先为此账号完成授权。"
        };
    }

    private static string SavedAuthorizationMessage(AccountRecord account) =>
        $"「{account.Name}」已保存切换授权。使用时从 Codex 托盘退出程序，再点击“切换并打开 Codex”。";

    public async Task<LoginResult> AuthorizeAsync(AccountRecord account, LoginMethod method, Action<LoginPrompt> present, CancellationToken token)
    {
        if (!await gate.WaitAsync(0, token)) throw new InvalidOperationException("已有切换或授权操作正在进行。");
        byte[]? bytes = null;
        try
        {
            RequireNoPending();
            if (enrollment is null) throw new InvalidOperationException("桌面授权组件不可用。");
            quotaRefresh?.Recover(account.Id);
            SetMessage($"正在为「{account.Name}」等待登录授权…", account);
            var enrolled = await enrollment.AcquireAsync(account, method, present, token);
            bytes = enrolled.Login;
            DesktopLogin.MatchAccount(DesktopLogin.Inspect(bytes), account, allowMissingEmail: true);
            token.ThrowIfCancellationRequested();
            vault.Save(account.Id, bytes, pendingEnrollment: true);
            authorizationChecks.TryRemove(account.Id, out _);
            SetMessage(SavedAuthorizationMessage(account), account);
            return new(true, false, GetMessage(account)) { Quota = enrolled.Quota };
        }
        catch (Exception error)
        {
            SetMessage(error switch
            {
                OperationCanceledException => "授权已取消或超时，原有切换登录未替换。",
                CodexRpcException rpc => rpc.Message + " 原有切换登录未替换。",
                InvalidDataException or InvalidOperationException => error.Message,
                _ => "切换登录未保存，请检查网络及本地存储后重试。"
            }, account);
            return new(false, error is OperationCanceledException && token.IsCancellationRequested, GetMessage(account));
        }
        finally { Clear(bytes); gate.Release(); }
    }

    async Task<AuthorizedQuota> ISharedAccountLogin.ReadQuotaAsync(AccountRecord account, CancellationToken token)
    {
        if (!await gate.WaitAsync(0, token)) throw new InvalidOperationException("请等当前切换或授权结束。");
        byte[]? login = null;
        byte[]? current = null;
        try
        {
            RequireNoPending();
            if (authorizationProbe is null || quotaRefresh is null) throw new InvalidOperationException("登录查询组件不可用。");
            quotaRefresh.Recover(account.Id);
            var saved = vault.LoadSnapshot(account.Id);
            login = saved.Login;
            if (!saved.AuthorizedForSwitching) throw new SharedLoginUnavailableException("请先完成登录授权。");
            var identity = DesktopLogin.Inspect(login);
            DesktopLogin.MatchAccount(identity, account, allowMissingEmail: true);
            if (!saved.PendingEnrollment) current = ReadCurrentLogin();
            var active = current is not null && DesktopLogin.Inspect(current).Matches(identity);
            QuotaSnapshot quota;
            try
            {
                var accessToken = DesktopLogin.AccessToken(active ? current! : login);
                quota = await authorizationProbe.ReadQuotaAsync(accessToken, identity, token);
            }
            catch (CodexRpcException error) when (error.RequiresLogin)
            {
                if (active)
                    throw new SharedLoginUnavailableException("当前 Codex 登录需要更新。请在 Codex 中刷新登录后再次核验。");
                if (!saved.PendingEnrollment)
                {
                    if (!saved.ReleasedFromDesktop || current is null)
                        throw new SharedLoginUnavailableException("保存的登录凭据需更新。可先切换到此账号，或点击“登录授权”。");
                    await runtime.ValidateAsync(token);
                    Clear(current);
                    current = ReadCurrentLogin();
                    if (current is null || DesktopLogin.Inspect(current).Matches(identity))
                        throw new SharedLoginUnavailableException("Codex 的登录状态已变化，请稍后再次核验。");
                }
                quota = await quotaRefresh.RefreshAsync(account.Id, saved, identity, token);
            }
            if (quota.ServerAccountId != identity.AccountId || quota.Buckets.Count == 0)
                throw new InvalidDataException("官方未返回匹配的账号额度，请稍后重试。");
            var plan = quota.Buckets.GetValueOrDefault("codex")?.Plan ?? account.Plan;
            return new(identity.Email, plan, quota);
        }
        finally { Clear(login); Clear(current); gate.Release(); }
    }

    private byte[]? ReadCurrentLogin()
    {
        try { return auth.Read(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    public async Task SaveCurrentAsync(AccountRecord account, CancellationToken token)
    {
        if (!await gate.WaitAsync(0, token)) throw new InvalidOperationException("已有切换操作正在进行。");
        byte[]? bytes = null;
        try
        {
            RequireNoPending();
            await runtime.ValidateAsync(token);
            bytes = auth.Read();
            DesktopLogin.MatchAccount(DesktopLogin.Inspect(bytes), account);
            // Saving does not refresh a token or create another active OAuth session.
            // A network verification is performed after installation, with Codex stopped.
            var again = auth.Read();
            try { if (!DesktopLogin.Same(bytes, again)) throw new IOException("登录状态正在更新，请稍后重新保存。"); }
            finally { CryptographicOperations.ZeroMemory(again); }
            token.ThrowIfCancellationRequested();
            vault.Save(account.Id, bytes);
            SetMessage($"已保存「{account.Name}」的桌面登录。请勿在 Codex 中点击“退出登录”，否则此登录可能失效；添加其他账号请用“登录授权”。", account);
        }
        finally { Clear(bytes); gate.Release(); }
    }

    public async Task SwitchAsync(AccountRecord target, IReadOnlyList<AccountRecord> accounts, string pool, CancellationToken token)
    {
        if (!await gate.WaitAsync(0, token)) throw new InvalidOperationException("已有切换操作正在进行。");
        authorizationChecks.TryRemove(target.Id, out _);
        byte[]? original = null, replacement = null;
        SwitchJournal? journal = null;
        try
        {
            RequireNoPending();
            if (!target.Enabled) throw new InvalidOperationException("此账号已停用，请先启用后再切换。");
            runtime.RequireStopped();
            await runtime.ValidateAsync(token);
            runtime.RequireStopped();
            quotaRefresh?.Recover(target.Id);
            var saved = vault.LoadSnapshot(target.Id);
            replacement = saved.Login;
            if (!saved.AuthorizedForSwitching)
                throw new InvalidOperationException("此账号尚未完成切换授权，请先点击“登录授权”。");
            var identity = DesktopLogin.Inspect(replacement);
            DesktopLogin.MatchAccount(identity, target);
            original = auth.Read();
            var outgoing = DesktopLogin.Inspect(original);
            var previous = accounts.Where(a => MatchesRecord(outgoing, a)).ToArray();
            // Save rotated tokens every time an account is left, never restore the original stale snapshot.
            // A newly authorized independent login takes precedence over an older desktop
            // session for that same account, until it has actually been installed/launched.
            // Duplicate local records can share the outgoing credential. Do not
            // give more than one vault entry permission to renew it.
            foreach (var account in previous)
                vault.SaveOutgoing(account.Id, original, releasedFromDesktop: previous.Length == 1);
            if (outgoing.Matches(identity) && !saved.PendingEnrollment)
            {
                Clear(replacement); replacement = original.ToArray();
                vault.Save(target.Id, original, authorizedForSwitching: saved.AuthorizedForSwitching);
            }
            token.ThrowIfCancellationRequested();
            journal = new(1, runtime.Home, target.Id, original, identity, DesktopLogin.Fingerprint(replacement), "prepared", saved.PendingEnrollment, saved.AuthorizedForSwitching);
            vault.SavePending(journal);
            runtime.RequireStopped();
            auth.Replace(replacement, DesktopLogin.Fingerprint(original));
            journal = journal with { Stage = "installed" }; vault.SavePending(journal);
            SetMessage("正在核验目标账号的登录与额度…", target);
            // The official helper may rotate a refresh token in the actual auth file.
            // It is disposed before launching the desktop app; no duplicate live cache is retained.
            var quota = await probe.VerifyAsync(runtime.Home, identity, token);
            if (quota.ServerAccountId != identity.AccountId || quota.Buckets.Count == 0)
                throw new InvalidDataException("官方核验返回的账号或额度信息不完整，已停止启动。");
            runtime.RequireStopped();
            var refreshed = auth.Read();
            try
            {
                if (!DesktopLogin.Inspect(refreshed).Matches(identity)) throw new InvalidDataException("核验后账号发生变化，已停止启动。");
                vault.Save(target.Id, refreshed, journal.IndependentTarget, journal.AuthorizedTarget);
                journal = journal with { Stage = "verified", InstalledHash = DesktopLogin.Fingerprint(refreshed) };
                vault.SavePending(journal);
            }
            finally { Clear(refreshed); }
            if (!quota.Buckets.ContainsKey(pool))
                throw new InvalidDataException("官方未返回当前额度池的信息，已停止启动。请先核验账号额度。");
            // Usage limits restrict model requests, not signing in. An authenticated
            // account must remain accessible so the user can manage its reset cards.
            token.ThrowIfCancellationRequested();
            runtime.RequireStopped();
            journal = journal with { Stage = "launching" }; vault.SavePending(journal);
            SetMessage("登录已核验，正在打开 Codex…", target);
            await runtime.LaunchAsync(token);
            var launched = auth.Read();
            try
            {
                if (!DesktopLogin.Inspect(launched).Matches(identity)) throw new InvalidDataException("启动后登录状态发生变化，请退出 Codex 后恢复。");
                vault.Save(target.Id, launched, authorizedForSwitching: journal.AuthorizedTarget);
            }
            finally { Clear(launched); }
            vault.Complete();
            authorizationChecks[target.Id] = new(target.Id, target.Name, AuthorizationCheckState.Valid, DateTimeOffset.UtcNow);
            SetMessage($"已为「{target.Name}」打开 Codex。请核对 Codex 中显示的账号。", target);
        }
        catch (Exception error)
        {
            var restored = journal is null;
            if (journal is not null)
            {
                try { RestoreCore(journal); restored = true; }
                catch { /* Keep the encrypted journal; never overwrite an active or unrecognized login. */ }
            }
            var reason = error switch
            {
                OperationCanceledException => "操作已取消或核验超时。",
                CodexRpcException { LoginInvalidated: true } => "此账号保存的登录已被官方作废，请点击“登录授权”。退出登录可能使已保存的登录失效。",
                CodexRpcException { RequiresLogin: true } => "此账号的登录需要更新，请点击“登录授权”。",
                CodexRpcException { Throttled: true } => "官方核验请求过于频繁，请稍后重试。",
                CodexRpcException => "官方核验暂未成功，请检查网络后重试；这不代表账号登录已失效。",
                InvalidDataException or InvalidOperationException => error.Message,
                IOException => "登录文件无法读写，请检查目录权限或重新点击“登录授权”。",
                _ => "切换未完成。"
            };
            SetMessage(restored ? reason + (journal is null ? "" : " 已恢复切换前的本地登录。")
                : "切换未完成，恢复记录已保留。请先从托盘退出 Codex，再点击“恢复上次登录”。", target);
            // Do not propagate backend responses, token strings, paths or inner exceptions into the UI.
            throw new InvalidOperationException(GetMessage(target));
        }
        finally { Clear(original); Clear(replacement); gate.Release(); }
    }

    public async Task RestoreAsync(CancellationToken token)
    {
        if (!await gate.WaitAsync(0, token)) throw new InvalidOperationException("已有切换操作正在进行。");
        SwitchJournal? journal = null;
        try
        {
            runtime.RequireStopped();
            journal = vault.LoadPending();
            if (journal is null) { SetMessage("没有需要恢复的切换。"); return; }
            RestoreCore(journal);
            SetMessage("已恢复切换前的本地登录。可以重新打开 Codex。");
        }
        finally { Clear(journal?.Original); gate.Release(); }
    }

    public async Task KeepCurrentAsync(IReadOnlyList<AccountRecord> accounts, CancellationToken token)
    {
        if (!await gate.WaitAsync(0, token)) throw new InvalidOperationException("已有切换操作正在进行。");
        SwitchJournal? journal = null;
        byte[]? current = null;
        try
        {
            runtime.RequireStopped();
            journal = vault.LoadPending();
            if (journal is null) { SetMessage("没有需要处理的切换。"); return; }
            RequireJournalHome(journal);
            current = auth.Read();
            var identity = DesktopLogin.Inspect(current);
            var again = auth.Read();
            try { if (!DesktopLogin.Same(current, again)) throw new IOException("登录状态正在更新，请稍后重试。"); }
            finally { Clear(again); }
            runtime.RequireStopped();
            token.ThrowIfCancellationRequested();
            foreach (var account in accounts.Where(a => MatchesRecord(identity, a))) vault.SaveOutgoing(account.Id, current);
            // Explicit recovery choice: keep the login file exactly as it is and release
            // the pending transaction, even when the user has since logged into account C.
            vault.Complete();
            SetMessage("已保留当前 Codex 登录，可以继续保存或切换账号。");
        }
        finally { Clear(current); Clear(journal?.Original); gate.Release(); }
    }

    private void RestoreCore(SwitchJournal journal)
    {
        RequireJournalHome(journal);
        runtime.RequireStopped();
        var current = auth.Read();
        try
        {
            if (DesktopLogin.Same(current, journal.Original)) { vault.Complete(); return; }
            // A prepared journal may predate a failed compare-and-replace. Only our exact
            // replacement is recoverable in that stage; a later login must be preserved.
            if (journal.Stage == "prepared" && DesktopLogin.Fingerprint(current) != journal.InstalledHash)
                throw new InvalidDataException("登录状态在切换前发生了变化，未覆盖新的登录。");
            if (!DesktopLogin.Inspect(current).Matches(journal.Target))
                throw new InvalidDataException("当前登录不是此次切换目标，未覆盖新的登录。");
            // Preserve even a rotated target token if the switch later needs to roll back.
            vault.Save(journal.AccountRecordId, current, journal.IndependentTarget, journal.AuthorizedTarget);
            if (!journal.IndependentTarget && DesktopLogin.Inspect(journal.Original).Matches(journal.Target)) { vault.Complete(); return; }
            runtime.RequireStopped();
            auth.Replace(journal.Original, DesktopLogin.Fingerprint(current));
            vault.Complete();
        }
        finally { Clear(current); }
    }

    private void RequireJournalHome(SwitchJournal journal)
    {
        if (!string.Equals(Path.GetFullPath(journal.Home), Path.GetFullPath(runtime.Home), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("登录目录与恢复记录不一致，未改写任何登录。");
    }

    public void RemoveSaved(AccountRecord account)
    {
        if (!gate.Wait(0)) throw new InvalidOperationException("请等待切换结束。");
        try
        {
            RequireNoPending();
            quotaRefresh?.Discard(account.Id);
            vault.Remove(account.Id);
            accountMessages.TryRemove(account.Id, out _);
            authorizationChecks.TryRemove(account.Id, out _);
            Changed?.Invoke();
        }
        finally { gate.Release(); }
    }
    private void RequireNoPending() { if (vault.HasPending) throw new InvalidOperationException("请先处理未完成的切换：退出 Codex 后点击“恢复上次登录”。"); }
    private static bool MatchesRecord(DesktopIdentity identity, AccountRecord record)
    { try { DesktopLogin.MatchAccount(identity, record); return true; } catch (InvalidDataException) { return false; } }
    private static void Clear(byte[]? bytes) { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    private void SetMessage(string value, AccountRecord? account = null)
    {
        if (account is null) recoveryMessage = value;
        else { accountMessages[account.Id] = value; recoveryMessage = null; }
        Changed?.Invoke();
    }
}
