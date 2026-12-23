namespace ZoneEngine_New.Core.DailyLogin;

using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AORebirth.Interfaces.Persistence.Characters;
using ZoneEngine_New.Core.Commands;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Logging;

/// <summary>Restores the captured native claim trigger; HTTP requests alone cannot award inventory.</summary>
public sealed class DailyLoginClaimBridge(DailyLoginRewardService rewards, IDailyLoginClaimDao dao,
    DailyLoginClaimFiles files, IZoneLogger logger)
{
    sealed class Gate
    {
        public bool Busy;
        public bool Again;
        public long NextAtMs;
    }

    /// <summary>Between two looks at one player's requests.</summary>
    const int CooldownMilliseconds = 2000;

    /// <summary>For the player's playfield to run a claim; after that the next request looks again.</summary>
    static readonly TimeSpan ClaimTimeout = TimeSpan.FromSeconds(30);

    readonly ConditionalWeakTable<Player, Gate> _gates = new();

    /// <summary>
    /// The client's claim trigger. It can be sent at packet rate, and each look reads the database and the claim files: one
    /// look at a time per player, <see cref="CooldownMilliseconds"/> apart, off the playfield's tick. Triggers in between
    /// are one more look, so a claim made meanwhile is not missed. Only a claim that is there runs on the tick.
    /// </summary>
    public void Request(Player player, string authenticatedAccount)
    {
        ArgumentNullException.ThrowIfNull(player);
        Gate gate = _gates.GetValue(player, static _ => new Gate());
        lock (gate)
        {
            gate.Again = true;
            if (gate.Busy)
                return;
            gate.Busy = true;
        }
        _ = Task.Run(() => RunRequestsAsync(player, authenticatedAccount, gate));
    }

    async Task RunRequestsAsync(Player player, string authenticatedAccount, Gate gate)
    {
        string account = (authenticatedAccount ?? string.Empty).Trim().ToLowerInvariant();
        while (true)
        {
            long wait;
            lock (gate)
            {
                if (!gate.Again || account.Length == 0 || player.Session is null)
                {
                    gate.Again = gate.Busy = false;
                    return;
                }
                wait = gate.NextAtMs - Environment.TickCount64;
            }
            try
            {
                if (wait > 0)
                    await Task.Delay((int)wait).ConfigureAwait(false);
                lock (gate)
                    gate.Again = false;
                bool claims;
                try
                {
                    PublishCurrentBoard(account, player.Identity.Instance, DateTime.UtcNow);
                    claims = files.Pending(account, player.Identity.Instance).Count > 0;
                }
                catch (Exception exception)
                {
                    logger.Error(exception, "Daily Login look failed for character " + player.Identity.Instance + ".");
                    await OnTickAsync(player, () => Unavailable(player)).ConfigureAwait(false);
                    claims = false;
                }
                if (claims)
                    await OnTickAsync(player, () => HandleClaim(player, account, DateTime.UtcNow)).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.Error(exception, "Daily Login request failed for character " + player.Identity.Instance + ".");
            }
            lock (gate)
                gate.NextAtMs = Environment.TickCount64 + CooldownMilliseconds;
        }
    }

    static async Task OnTickAsync(Player player, Action action)
    {
        if (player.Playfield is not { } playfield)
            return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        playfield.DispatchPlayerProjection(player, () =>
        {
            try { action(); }
            finally { done.TrySetResult(); }
        });
        await done.Task.WaitAsync(ClaimTimeout).ConfigureAwait(false);
    }

    static void Unavailable(Player player)
    {
        if (player.Session is not null && !player.IsPersistenceQuarantined)
            GmCommandFeedback.Send(player.Session, player,
                "Daily reward confirmation is unavailable. Your request has been retained; reopen Daily Login to retry.");
    }

    public void HandleClaim(Player player, string authenticatedAccount, DateTime utcNow)
    {
        string account = (authenticatedAccount ?? string.Empty).Trim().ToLowerInvariant();
        if (account.Length == 0 || player.Session is null)
            return;
        try
        {
            // Completed requests remain evidence, so projection repair must also work with an empty queue.
            PublishCurrentBoard(account, player.Identity.Instance, utcNow);
            var pending = files.Pending(account, player.Identity.Instance);
            if (pending.Count == 0)
                return;
            bool freshCommittedGrant = false;
            foreach (DailyLoginPendingClaim request in pending)
            {
                if (request.RequiresLegacyReplay && dao.FindDailyLoginClaim(account, player.Identity.Instance, request.ClaimToken) is null)
                    throw new InvalidDataException("A historical Daily Login receipt has no verified ledger owner for this character. Its original request and receipt were retained.");
                DailyLoginClaimSnapshotData? before = dao.LoadDailyLoginState(account, player.Identity.Instance);
                DailyLoginAccountState imported = before is null
                    ? files.ReadLegacyProgress(account, player.Identity.Instance, utcNow, dao.HasDailyLoginHistory(account))
                    : DailyLoginAccountState.Parse(before.StateJson);
                DailyLoginClaimResult result = rewards.Claim(player, account, request.ClaimToken, imported, utcNow);
                // Receipts are durable projections only. A file failure is recovered by replaying the DB token.
                // Publish the durable board before exposing a committed result to a browser that immediately syncs it.
                PublishCurrentBoard(account, player.Identity.Instance, utcNow);
                files.WriteResult(result);
                if (!(result.Ok && result.Replayed) && !(freshCommittedGrant && result.AlreadyClaimedToday))
                    Feedback(result.Message);
                if (result.Ok && result.Committed && !result.Replayed)
                    freshCommittedGrant = true;
                if (player.IsPersistenceQuarantined)
                    break;
            }
        }
        catch (Exception exception)
        {
            logger.Error(exception, "Daily Login claim failed for character " + player.Identity.Instance + ". Pending requests were retained.");
            Unavailable(player);
        }

        void Feedback(string message)
        {
            if (player.Session is not null)
                GmCommandFeedback.Send(player.Session, player, message);
        }
    }

    public bool PublishCurrentBoard(string account, int characterId, DateTime utcNow)
    {
        DailyLoginClaimSnapshotData? committed = dao.LoadDailyLoginState(account, characterId);
        if (committed is null)
            return false;
        if (committed.CharacterId != characterId || !string.Equals(committed.AccountUsername, account, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Daily Login board ownership does not match this character.");
        DailyLoginAccountState state = DailyLoginAccountState.Parse(committed.StateJson);
        if (state.CharacterId > 0 && state.CharacterId != characterId ||
            !string.IsNullOrWhiteSpace(state.AccountKey) && !string.Equals(state.AccountKey, account, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Daily Login calendar ownership conflicts with its verified ledger owner.");
        // The index migration qualifies old sole-owner ledger state; a filename alone never does.
        state.CharacterId = committed.CharacterId;
        state.AccountKey = account;
        files.PublishBoard(account, characterId, state, utcNow);
        return true;
    }
}

public sealed record DailyLoginBridgePaths(string[] ClaimsRoots, string RewardsJson, string ProfessionNanosJson)
{
    public static DailyLoginBridgePaths Resolve()
    {
        string[] configuredRoots = Configured("AO_REBIRTH_DAILY_LOGIN_CLAIMS_ROOTS");
        string state = Environment.GetEnvironmentVariable("AO_REBIRTH_ZONE_STATE_DIR") ?? string.Empty;
        // Retain the original combined roots: an added configured bridge must not hide old account progress.
        string[] roots = configuredRoots
            .Concat(!string.IsNullOrWhiteSpace(state) ? [Path.Combine(state.Trim(), "daily-login", "claims")] : Array.Empty<string>())
            .Concat(OperatingSystem.IsWindows()
                ? [@"C:\xampp\htdocs\daily\data\claims", @"C:\xampp\htdocs\uwg.daily.icc-rk\data\claims"] : Array.Empty<string>())
            .Distinct(StringComparer.Ordinal).ToArray();
        if (roots.Length == 0)
            roots = [Path.Combine(AppContext.BaseDirectory, "Content", "Daily", "data", "claims")];
        string[] rewardPaths = Configured("AO_REBIRTH_DAILY_LOGIN_REWARDS_JSON");
        if (rewardPaths.Length == 0)
            rewardPaths = [Path.Combine(AppContext.BaseDirectory, "Content", "Daily", "rewards.json")];
        string reward = rewardPaths.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Daily Login rewards.json is unavailable; configure the existing AO_REBIRTH_DAILY_LOGIN_REWARDS_JSON setting.");
        return new DailyLoginBridgePaths(roots, reward,
            Path.Combine(AppContext.BaseDirectory, "Content", "Daily", "day10-profession-nanos.json"));
    }

    static string[] Configured(string variable)
        => (Environment.GetEnvironmentVariable(variable) ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
