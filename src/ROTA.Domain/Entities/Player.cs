// Core player identity, progression, and economy state.
// Effective stats are never stored here - computed server-side on demand.
namespace ROTA.Domain.Entities;
using ROTA.Domain.Enums;

public class Player
{
    // Required by EF Core
    private Player() { }

    /// <summary>
    /// Creates a new player with default <see cref="PlayerRoles.Player"/> role.
    /// Seeds Stats and the three resource pools (Energy, Stamina, GuildStamina).
    /// </summary>
    public static Player Create(string username, string email, string passwordHash)
        => CreateWithId(Guid.NewGuid(), username, email, passwordHash);

    /// <summary>
    /// Creates a new player with a pre-allocated <paramref name="id"/>.
    /// Used during beta-gated registration where the player ID must be known before the row
    /// is inserted (so the beta key can be linked atomically in one transaction).
    /// </summary>
    public static Player CreateWithId(Guid id, string username, string email, string passwordHash)
    {
        var player = new Player
        {
            Id = id,
            Username = username,
            Email = email.ToLowerInvariant(),
            PasswordHash = passwordHash,
            Level = 1,
            Experience = 0,
            Gold = 0,
            Roles = PlayerRoles.Player,
            DisplayName = username,
            BanIssued = false,
            IsDeleted = false,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        player.Stats = PlayerStats.Create(id);

        player.Resources = new List<PlayerResource>
        {
            // Seeds = PlayerStats.BaseMax* + zero investment, so the seeded pools and the
            // ComputeMax* allocation formula can never drift apart again (audit fix).
            PlayerResource.Create(id, ResourceType.Energy,       maxValue: PlayerStats.BaseMaxEnergy,  regenPerMinute: 2),
            PlayerResource.Create(id, ResourceType.Stamina,      maxValue: PlayerStats.BaseMaxStamina, regenPerMinute: 1),
            PlayerResource.Create(id, ResourceType.GuildStamina, maxValue: 1,  regenPerMinute: 0),
            // Health pool; MaxValue mirrors PlayerStats.BaseMaxHealth (the stat-allocation target),
            // kept in sync on allocate + level-up. Regenerates via the class-configured rate.
            PlayerResource.Create(id, ResourceType.Health,       maxValue: player.Stats.BaseMaxHealth, regenPerMinute: 1),
        };

        return player;
    }

    public Player(string username, string email, string passwordHash)
    {
        Username = username;
        Email = email;
        PasswordHash = passwordHash;
    }

    /// <summary>Unique player identifier.</summary>
    public Guid Id { get; private set; } = Guid.NewGuid();

    /// <summary>Unique login name (max 32 chars).</summary>
    public string Username { get; private set; } = string.Empty;

    /// <summary>Unique email address (lowercase-normalised).</summary>
    public string Email { get; private set; } = string.Empty;

    /// <summary>BCrypt(12) password hash.</summary>
    public string PasswordHash { get; private set; } = string.Empty;

    public int Level { get; private set; } = 1;
    public long Experience { get; private set; } = 0;
    public PlayerClass Class { get; private set; } = PlayerClass.Conscript;

    public long Gold { get; private set; } = 0;
    // Gem balance is never stored - computed from gem_transactions ledger

    /// <summary>Bitwise role flags. Defaults to <see cref="PlayerRoles.Player"/>.</summary>
    public PlayerRoles Roles { get; private set; } = PlayerRoles.Player;

    /// <summary>Display name shown in the game UI (max 48 chars).</summary>
    public string DisplayName { get; private set; } = string.Empty;

    public Guid? GuildId { get; private set; }
    public string? GuildRank { get; private set; }

    // Masteries — denormalized active pledge; null until the player pledges an Ancient.
    // MasteryService is the single writer. The four mastery LEVELS live in player_masteries rows.
    public MasteryAncient? ActivePledgeAncient { get; private set; }

    /// <summary>
    /// Persisted: a ban was ISSUED. Says nothing about whether it is still in effect — read
    /// <see cref="IsBanned"/> for that. Keeps the original <c>is_banned</c> column.
    /// </summary>
    public bool BanIssued { get; private set; } = false;

    /// <summary>
    /// UTC instant a TEMPORARY ban lifts. Null while <see cref="BanIssued"/> is true means the ban is
    /// PERMANENT — northstar §6 reserves those to Admins and grants Moderators ≤3 days.
    /// </summary>
    public DateTimeOffset? BannedUntil { get; private set; }

    /// <summary>
    /// True while a ban is actually in effect. Derived — not mapped (Ignore in config), mirroring
    /// <see cref="IsMuted"/>. Deriving rather than storing is what makes a temporary ban expire on its
    /// own: there is no background job to sweep them (D-009 puts scheduling at launch), so every
    /// existing ban check reads the effective answer without any of them having to know about
    /// <see cref="BannedUntil"/>.
    /// </summary>
    public bool IsBanned => BanIssued && (BannedUntil is null || BannedUntil.Value > DateTimeOffset.UtcNow);

    public string? BanReason { get; private set; }

    /// <summary>UTC instant the chat mute expires; null when the player has never been muted.</summary>
    public DateTimeOffset? MuteExpiresAt { get; private set; }

    // Achievements (TICKET 46) — days-played tracking. DaysPlayed counts DISTINCT UTC calendar days
    // the player has logged in; LastLoginDate is the last calendar day already counted (so a same-day
    // re-login never double-counts). MasteryService-style single writer: AuthService on login.
    /// <summary>The last UTC calendar day already counted toward <see cref="DaysPlayed"/>; null before first login.</summary>
    public DateOnly? LastLoginDate { get; private set; }

    /// <summary>Distinct UTC calendar days the player has logged in (the DaysPlayed achievement metric).</summary>
    public int DaysPlayed { get; private set; }

    // Terms/privacy acceptance. 0 = never accepted (pre-T68 accounts) — a version bump in
    // Legal:CurrentTermsVersion makes every stale account re-accept via POST /api/legal/accept.
    /// <summary>The terms version this player last accepted; 0 = never.</summary>
    public int AcceptedTermsVersion { get; private set; }

    /// <summary>UTC instant of the most recent acceptance; null = never.</summary>
    public DateTimeOffset? TermsAcceptedAt { get; private set; }

    /// <summary>True while an unexpired mute is in effect. Derived — not mapped (Ignore in config).</summary>
    public bool IsMuted => MuteExpiresAt.HasValue && MuteExpiresAt.Value > DateTimeOffset.UtcNow;

    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public bool IsDeleted { get; private set; } = false;

    // Navigation properties (EF Core)
    public PlayerStats? Stats { get; private set; }
    public ICollection<PlayerResource> Resources { get; private set; } = new List<PlayerResource>();

    /// <summary>Grants the specified role flag. Bumps UpdatedAt.</summary>
    public void GrantRole(PlayerRoles role)
    {
        Roles |= role;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Revokes the specified role flag. Bumps UpdatedAt.
    /// <see cref="PlayerRoles.Player"/> is NEVER removed — it is the base authenticated role.
    /// </summary>
    public void RevokeRole(PlayerRoles role)
    {
        Roles &= ~role;
        Roles |= PlayerRoles.Player; // Player flag is permanent
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Returns true if the player has ALL of the specified role flags.</summary>
    public bool HasRole(PlayerRoles role) => (Roles & role) == role;

    /// <summary>Updates the display name (max 48 chars). Bumps UpdatedAt.</summary>
    public void UpdateDisplayName(string displayName)
    {
        DisplayName = displayName;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Records acceptance of the given terms version. Monotonic — never downgrades.</summary>
    public void AcceptTerms(int version)
    {
        if (version <= AcceptedTermsVersion) return;
        AcceptedTermsVersion = version;
        TermsAcceptedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Replaces the password hash (T65 password reset, S8 change). Bumps UpdatedAt. A new password the
    /// player chose ends any first-login requirement.
    /// </summary>
    public void SetPasswordHash(string passwordHash)
    {
        PasswordHash = passwordHash;
        MustChangePassword = false;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// The password was set by the owner (admin CLI <c>create-account</c> / <c>require-password-change</c>).
    /// The game asks the player to choose their own the next time they log in; a new password clears it.
    /// </summary>
    public bool MustChangePassword { get; private set; }

    public void RequirePasswordChange()
    {
        MustChangePassword = true;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Resets this account's PROGRESS to a freshly-registered state, keeping the identity that lets
    /// the player log back in. Used by the <c>beta-reset</c> maintenance command between beta waves.
    /// </summary>
    /// <remarks>
    /// KEPT, and each for a reason:
    /// <list type="bullet">
    /// <item>Id / Username / Email / PasswordHash — the whole point is that the player keeps their login.</item>
    /// <item>Roles — a wipe must not silently demote the admins who have to run the next wave.</item>
    /// <item>Ban and mute state — a wipe is not an amnesty. Someone banned for cheating in wave 1
    ///       does not get a clean record because the world was reset around them.</item>
    /// <item>AcceptedTermsVersion — they accepted; making them accept again is friction with no gain.</item>
    /// <item>CreatedAt — the account really was created then, and "joined in wave 1" is worth keeping.</item>
    /// </list>
    /// RESET to exactly what <see cref="CreateWithId"/> seeds, so a wiped player and a brand-new one
    /// are indistinguishable. Owned rows (stats, resources, inventory, progress) are deleted and
    /// re-seeded by the maintenance service — this method only covers columns on the player row.
    /// </remarks>
    public void ResetProgress()
    {
        Level = 1;
        Experience = 0;
        Gold = 0;
        Class = PlayerClass.Conscript;
        GuildId = null;
        GuildRank = null;
        ActivePledgeAncient = null;
        LastLoginDate = null;
        DaysPlayed = 0;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Issues a ban. <paramref name="until"/> null = permanent (Admin-only at the service layer);
    /// non-null = temporary, and the ban lifts on its own once that instant passes.
    /// </summary>
    public void Ban(string reason, DateTimeOffset? until = null)
    {
        BanIssued = true;
        BannedUntil = until;
        BanReason = reason;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Lifts a ban (governance audit 2026-08-22). Bans are permanent until temporary bans exist, so
    /// without this a mistaken ban was unrecoverable except by direct SQL against the players table.
    /// </summary>
    public void Unban()
    {
        BanIssued = false;
        BannedUntil = null;
        BanReason = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Mutes the player's chat until <paramref name="expiresAt"/> (UTC). Bumps UpdatedAt.</summary>
    public void Mute(DateTimeOffset expiresAt)
    {
        MuteExpiresAt = expiresAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Clears any active mute. Bumps UpdatedAt.</summary>
    public void Unmute()
    {
        MuteExpiresAt = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SoftDelete()
    {
        IsDeleted = true;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// One email change the owner has allowed (admin CLI <c>allow-email-change</c>). Players cannot
    /// change their email otherwise. The game prompts while this is set; using it clears it.
    /// </summary>
    public bool EmailChangeAllowed { get; private set; }

    public void AllowEmailChange()
    {
        EmailChangeAllowed = true;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Spends the owner's one-time allowance. Stored lowercased, as at registration. The caller checks
    /// the allowance, the format and that no other account uses the address.
    /// </summary>
    public void ChangeEmail(string email)
    {
        Email = email.Trim().ToLowerInvariant();
        EmailChangeAllowed = false;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void UpdateUsername(string username)
    {
        Username = username;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public IReadOnlyList<int> AddExperience(long amount, Func<int, int> xpToNextLevel)
    {
        Experience += amount;
        var levelUps = new List<int>();
        int xpNeeded = xpToNextLevel(Level);
        if (xpNeeded <= 0) // safety: malformed config guard
        {
            UpdatedAt = DateTimeOffset.UtcNow;
            return levelUps;
        }
        while (Experience >= xpNeeded)
        {
            Experience -= xpNeeded;
            Level++;
            levelUps.Add(Level);
            xpNeeded = xpToNextLevel(Level);
            if (xpNeeded <= 0) break; // safety
        }
        UpdatedAt = DateTimeOffset.UtcNow;
        return levelUps;
    }

    public void SetClass(PlayerClass newClass)
    {
        Class = newClass;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void AddGold(long amount)
    {
        Gold += amount;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    // Guild membership — denormalized GuildId/GuildRank kept in sync with the
    // GuildMembership row for O(1) "what guild am I in / what rank" reads. The guild service is
    // the single writer; these are additive and never disturb existing player behavior.

    /// <summary>Records that the player joined a guild at the given rank. Sets both GuildId and GuildRank.</summary>
    public void JoinGuild(Guid guildId, GuildRank rank)
    {
        GuildId = guildId;
        GuildRank = rank.ToString();
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Clears guild membership (leave / kick / disband). Clears both GuildId and GuildRank.</summary>
    public void LeaveGuild()
    {
        GuildId = null;
        GuildRank = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Updates the denormalized guild rank (promote / demote / transfer). No-op if not in a guild.</summary>
    public void SetGuildRank(GuildRank rank)
    {
        if (GuildId is null) return;
        GuildRank = rank.ToString();
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    // Masteries — the active pledge is a denormalized pointer; MasteryService is the
    // single writer (mirrors the GuildId/GuildRank convention). Re-pledging is lossless — only this
    // pointer changes; the four mastery level tracks are untouched.

    /// <summary>Sets the player's currently-pledged Ancient (the amplified mastery).</summary>
    public void SetPledge(MasteryAncient ancient)
    {
        ActivePledgeAncient = ancient;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Clears the active pledge (no Ancient amplified; all globals still apply).</summary>
    public void ClearPledge()
    {
        ActivePledgeAncient = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    // Achievements (TICKET 46) — days-played login hook.

    /// <summary>
    /// Records a login on <paramref name="today"/> (UTC calendar day). Increments
    /// <see cref="DaysPlayed"/> ONLY when the day advances past <see cref="LastLoginDate"/>, so
    /// multiple logins on the same day count once. Returns true when a new distinct day was counted.
    /// </summary>
    public bool RecordLogin(DateOnly today)
    {
        if (LastLoginDate.HasValue && LastLoginDate.Value >= today)
            return false;
        LastLoginDate = today;
        DaysPlayed++;
        UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }
}
