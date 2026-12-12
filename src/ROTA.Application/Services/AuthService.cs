using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using BCrypt.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Shared.DTOs;

namespace ROTA.Application.Services;

public sealed class AuthService : IAuthService
{
    private const int BcryptWorkFactor = 12;
    private static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(7);
    private const int MaxConcurrentSessions = 3;

    // SECURITY: timing-attack defense — always run BCrypt even when email not found.
    private static readonly string DummyPasswordHash =
        BCrypt.Net.BCrypt.HashPassword("timing-safe-dummy", BcryptWorkFactor);

    private readonly IPlayerRepository _players;
    private readonly IRefreshTokenRepository _refreshTokens;
    private readonly IConfiguration _config;
    private readonly IAuthLockoutService _lockout;
    private readonly IAuditLogRepository _auditLog;
    private readonly IBetaKeyRepository _betaKeys;
    private readonly ICheckInService _checkIn;
    private readonly IPasswordResetTokenRepository _resetTokens;
    private readonly IEmailNotificationService _emails;
    private readonly IEquipmentService _equipment;

    private readonly IChatConnections? _chat;

    public AuthService(
        IPlayerRepository players,
        IRefreshTokenRepository refreshTokens,
        IConfiguration config,
        IAuthLockoutService lockout,
        IAuditLogRepository auditLog,
        IBetaKeyRepository betaKeys,
        ICheckInService checkIn,
        IPasswordResetTokenRepository resetTokens,
        IEmailNotificationService emails,
        IEquipmentService equipment,
        IChatConnections? chat = null)
    {
        _chat = chat;
        _players = players;
        _refreshTokens = refreshTokens;
        _config = config;
        _lockout = lockout;
        _auditLog = auditLog;
        _betaKeys = betaKeys;
        _checkIn = checkIn;
        _resetTokens = resetTokens;
        _emails = emails;
        _equipment = equipment;
    }

    public async Task<AuthResponse?> RegisterAsync(RegisterRequest request, string ipAddress)
    {
        var betaGateEnabled = _config.GetValue("BetaGate:Enabled", true);

        if (betaGateEnabled)
            return await RegisterWithBetaGateAsync(request, ipAddress);

        return await RegisterCoreAsync(request, ipAddress, newPlayerId: null);
    }

    private async Task<AuthResponse?> RegisterWithBetaGateAsync(RegisterRequest request, string ipAddress)
    {
        // SECURITY/CORRECTNESS: reject duplicates BEFORE consuming the single-use key, so a
        // taken username/email never burns a valid key. Zero side effects on this path.
        if (await _players.EmailExistsAsync(request.Email) ||
            await _players.UsernameExistsAsync(request.Username))
        {
            await _auditLog.AppendAsync(AuditLog.Create(
                null, "RegisterFailed", null,
                "Duplicate username or email", ipAddress));
            return null;
        }

        // Pre-allocate the player ID so TryRedeemAsync can link the key to the player
        // before the player row exists. If player creation throws (e.g. a unique-constraint
        // race), the DB transaction rolls back the key claim, freeing the key.
        var newPlayerId = Guid.NewGuid();

        return await _betaKeys.WithTransactionAsync(async ct =>
        {
            // Step 1: atomically claim the key. This is the single-use race guard.
            var claimed = await _betaKeys.TryRedeemAsync(request.BetaKey, newPlayerId, ct);
            if (!claimed)
            {
                await _auditLog.AppendAsync(AuditLog.Create(
                    null, "RegisterFailed", null,
                    "Invalid or already-redeemed beta key", ipAddress));
                return null;
            }

            // Step 2: create the player only after the key is secured.
            return await RegisterCoreAsync(request, ipAddress, newPlayerId, ct);
        });
    }

    private async Task<AuthResponse?> RegisterCoreAsync(
        RegisterRequest request, string ipAddress, Guid? newPlayerId,
        CancellationToken ct = default)
    {
        if (await _players.EmailExistsAsync(request.Email, ct) ||
            await _players.UsernameExistsAsync(request.Username, ct))
        {
            await _auditLog.AppendAsync(AuditLog.Create(
                null, "RegisterFailed", null,
                "Duplicate username or email", ipAddress));
            return null;
        }

        var passwordHash = BCrypt.Net.BCrypt.HashPassword(request.Password, BcryptWorkFactor);
        var player = newPlayerId.HasValue
            ? Player.CreateWithId(newPlayerId.Value, request.Username, request.Email, passwordHash)
            : Player.Create(request.Username, request.Email, passwordHash);
        // the validator already required the CURRENT version; stamp it on the new account.
        player.AcceptTerms(request.AcceptedTermsVersion);
        await _players.CreateAsync(player, ct);

        // Dressed before the first screen: the starter set (content marks it) is granted and worn.
        await _equipment.GrantStarterKitAsync(player.Id, ct);

        await _auditLog.AppendAsync(AuditLog.Create(
            player.Id, "Register", null,
            "Player registered", ipAddress));

        return await IssueTokenPairAsync(player, ipAddress);
    }

    public async Task<AuthResponse?> LoginAsync(LoginRequest request, string ipAddress)
    {
        // Check lockout BEFORE touching the DB — cheap Redis check first.
        if (await _lockout.IsLockedOutAsync(request.Email, ipAddress))
        {
            await _auditLog.AppendAsync(AuditLog.Create(
                null, "LoginFailed", null,
                "Account locked", ipAddress));
            return null;
        }

        var player = await _players.FindByEmailAsync(request.Email);

        // SECURITY: always run BCrypt.Verify even on null player to prevent timing attacks.
        var hashToCheck = player?.PasswordHash ?? DummyPasswordHash;
        var passwordValid = BCrypt.Net.BCrypt.Verify(request.Password, hashToCheck);

        if (player is null || !passwordValid)
        {
            await _lockout.RecordFailedAttemptAsync(request.Email, ipAddress);
            await _auditLog.AppendAsync(AuditLog.Create(
                player?.Id, "LoginFailed", null,
                "Invalid credentials", ipAddress));
            return null;
        }

        if (player.IsBanned)
        {
            // The audit line carries the expiry so an operator fielding "why can I not log in" can
            // answer it from the log alone.
            //
            // KNOWN GAP: the PLAYER is still told nothing - LoginAsync signals refusal by returning
            // null, so every failure looks alike. That is right for bad credentials (anti-enumeration)
            // but wrong for a ban, where the caller has already proven who they are and a temporary ban
            // has an end date worth showing. Fixing it means changing this method's contract, so it is
            // deliberately out of scope here.
            await _auditLog.AppendAsync(AuditLog.Create(
                player.Id, "LoginFailed", null,
                player.BannedUntil is null
                    ? "Account banned (permanent)"
                    : $"Account banned until {player.BannedUntil.Value:O}",
                ipAddress));
            return null;
        }

        await _lockout.ClearAsync(request.Email, ipAddress);

        await _auditLog.AppendAsync(AuditLog.Create(
            player.Id, "Login", null,
            "Login successful", ipAddress));

        await TryCheckInAsync(player.Id);

        return await IssueTokenPairAsync(player, ipAddress);
    }

    // System 29 S1 — day bookkeeping (DaysPlayed + its achievement metric) on EVERY successful
    // authentication, login and refresh alike. It used to run on password login only, and the client
    // resumes on a persisted refresh token, so returning players stopped being counted. Best-effort:
    // a failure costs one uncounted check-in, which the next refresh (≤15 min of play) retries.
    private async Task TryCheckInAsync(Guid playerId)
    {
        try
        {
            await _checkIn.CheckInAsync(playerId);
        }
        catch
        {
            // swallow — day tracking must never break authentication
        }
    }

    public async Task<AuthResponse?> RefreshAsync(RefreshRequest request, string ipAddress)
    {
        var tokenHash = HashToken(request.RefreshToken);
        var stored = await _refreshTokens.FindByTokenHashAsync(tokenHash);

        if (stored is null)
        {
            await _auditLog.AppendAsync(AuditLog.Create(
                null, "TokenRefreshFailed", null,
                "Invalid or expired token", ipAddress));
            return null;
        }

        // A revoked token never refreshes. Whether presenting it is a BREACH depends on why it was
        // revoked — see RejectRevokedTokenAsync.
        if (stored.IsRevoked)
            return await RejectRevokedTokenAsync(stored.PlayerId, stored.RevokedReason, concurrent: false, ipAddress);

        if (!stored.IsActive) // not revoked, so: expired — ordinary failure, no breach response
        {
            await _auditLog.AppendAsync(AuditLog.Create(
                stored.PlayerId, "TokenRefreshFailed", null,
                "Invalid or expired token", ipAddress));
            return null;
        }

        var player = await _players.FindByIdAsync(stored.PlayerId);
        if (player is null || player.IsBanned)
        {
            await _auditLog.AppendAsync(AuditLog.Create(
                stored.PlayerId, "TokenRefreshFailed", null,
                "Player not found or banned", ipAddress));
            return null;
        }

        // Atomic rotation: a single conditional UPDATE claims the token. Losing the race means something
        // revoked it between our read and now. Re-read why: a concurrent rotation is a replay, but a
        // logout or a session-limit eviction landing at the same moment is not.
        if (!await _refreshTokens.TryMarkRotatedAsync(tokenHash))
        {
            var reason = await _refreshTokens.FindRevokeReasonAsync(tokenHash);
            return await RejectRevokedTokenAsync(stored.PlayerId, reason, concurrent: true, ipAddress);
        }

        await _auditLog.AppendAsync(AuditLog.Create(
            player.Id, "TokenRefresh", null,
            "Token rotated", ipAddress));

        // After rotation succeeded, so only a legitimate refresh counts the day.
        await TryCheckInAsync(player.Id);

        return await IssueTokenPairAsync(player, ipAddress);
    }

    // Presenting a ROTATED token again is the canonical theft signal: the legitimate client holds the
    // NEW token, so whoever presents the old one (victim or thief — we can't tell which side is which)
    // means the family is compromised. Revoke every active session so the thief is evicted; the victim
    // re-authenticates with their password.
    //
    // Every other reason ended the session on purpose — a logout, the session cap pushing out the oldest
    // device, a password reset, a ban or a role change. A stale tab or an old device presenting that
    // token is ordinary, and must not log the player out of every other device or be filed as a breach.
    private async Task<AuthResponse?> RejectRevokedTokenAsync(
        Guid playerId, RefreshTokenRevokeReason? reason, bool concurrent, string ipAddress)
    {
        if (reason == RefreshTokenRevokeReason.Rotated)
        {
            await _refreshTokens.RevokeAllActiveAsync(playerId, RefreshTokenRevokeReason.ReplayDetected);
            _chat?.CloseAllFor(playerId);
            await _auditLog.AppendAsync(AuditLog.Create(
                playerId, "TokenReplayDetected", null,
                concurrent
                    ? "Concurrent rotation of the same refresh token — all sessions revoked"
                    : "Rotated refresh token was replayed — all sessions revoked",
                ipAddress));
            return null;
        }

        await _auditLog.AppendAsync(AuditLog.Create(
            playerId, "TokenRefreshFailed", null,
            $"Refresh token was revoked ({reason?.ToString() ?? "unknown"})", ipAddress));
        return null;
    }

    public async Task LogoutAsync(RefreshRequest request)
    {
        var tokenHash = HashToken(request.RefreshToken);
        var stored = await _refreshTokens.FindByTokenHashAsync(tokenHash);

        if (stored is null)
            return;

        await _refreshTokens.RevokeAsync(stored, RefreshTokenRevokeReason.LoggedOut);

        await _auditLog.AppendAsync(AuditLog.Create(
            stored.PlayerId, "Logout", null,
            "Session ended", null));
    }

    // PASSWORD RESET

    // Crockford-style base32 (no 0/1/I/L/O/U) — same alphabet as beta keys.
    private const string ResetCodeAlphabet = "23456789ABCDEFGHJKMNPQRSTVWXYZ";

    public async Task RequestPasswordResetAsync(PasswordResetRequest request, string ipAddress)
    {
        var player = await _players.FindByEmailAsync(request.Email);

        // SECURITY: unknown / banned accounts get the same silent outcome as success — the endpoint
        // always 202s, so the only observable difference is whether an email arrives.
        if (player is null || player.IsBanned)
        {
            await _auditLog.AppendAsync(AuditLog.Create(
                player?.Id, "PasswordResetRequested", null,
                player is null ? "Unknown email — no code issued" : "Banned account — no code issued",
                ipAddress));
            return;
        }

        // One live code at a time: a new request invalidates any outstanding unused code.
        await _resetTokens.InvalidateActiveAsync(player.Id);

        var ttlMinutes = _config.GetValue("Auth:PasswordResetTokenMinutes", 15);
        var code = GenerateResetCode();
        await _resetTokens.CreateAsync(PasswordResetToken.Create(
            player.Id, HashToken(NormalizeResetCode(code)), TimeSpan.FromMinutes(ttlMinutes)));

        await _auditLog.AppendAsync(AuditLog.Create(
            player.Id, "PasswordResetRequested", null,
            $"Reset code issued (ttl={ttlMinutes}m)", ipAddress));

        // Rides the T39 backbone with RecipientOverride — delivered to the PLAYER, not the operator.
        await _emails.QueueAsync(new Models.EmailPayload
        {
            Type = EmailType.PasswordReset,
            Subject = "Your ROTA password reset code",
            Summary = $"Password reset code issued for {player.Username}",
            TriggeringPlayerId = player.Id,
            TriggeringSystem = "T65",
            RecipientOverride = player.Email,
            Detail = new Dictionary<string, object?>
            {
                ["code"] = code,
                ["expiresMinutes"] = ttlMinutes,
            },
        }, ipAddress);
    }

    public async Task<IssuedResetCode?> IssuePasswordResetCodeAsync(string emailOrUsername, TimeSpan ttl, string issuedBy)
    {
        var key = (emailOrUsername ?? string.Empty).Trim();
        var player = await _players.FindByEmailAsync(key) ?? await _players.FindByUsernameAsync(key);
        if (player is null || player.IsBanned)
            return null;

        await _resetTokens.InvalidateActiveAsync(player.Id);
        var code = GenerateResetCode();
        await _resetTokens.CreateAsync(PasswordResetToken.Create(
            player.Id, HashToken(NormalizeResetCode(code)), ttl));

        await _auditLog.AppendAsync(AuditLog.Create(
            player.Id, "PasswordResetCodeIssuedByAdmin", null,
            $"Reset code issued by {issuedBy}, no email sent (ttl={(int)ttl.TotalMinutes}m)", "admin-cli"));

        return new IssuedResetCode(player.Username, player.Email, code, DateTimeOffset.UtcNow.Add(ttl));
    }

    public async Task<bool> ResetPasswordAsync(ResetPasswordRequest request, string ipAddress)
    {
        var player = await _players.FindByEmailAsync(request.Email);
        if (player is null || player.IsBanned)
        {
            await _auditLog.AppendAsync(AuditLog.Create(
                player?.Id, "PasswordResetFailed", null,
                player is null ? "Unknown email" : "Account banned", ipAddress));
            return false;
        }

        // Atomic single-use consume — wrong, expired, superseded, and replayed codes all land here.
        var codeHash = HashToken(NormalizeResetCode(request.Code));
        if (!await _resetTokens.TryConsumeAsync(player.Id, codeHash))
        {
            await _auditLog.AppendAsync(AuditLog.Create(
                player.Id, "PasswordResetFailed", null,
                "Invalid, expired, or already-used reset code", ipAddress));
            return false;
        }

        player.SetPasswordHash(BCrypt.Net.BCrypt.HashPassword(request.NewPassword, BcryptWorkFactor));
        await _players.UpdateAsync(player);

        // SECURITY: a reset is a credential-compromise recovery path — evict every session.
        await _refreshTokens.RevokeAllActiveAsync(player.Id, RefreshTokenRevokeReason.PasswordReset);
        _chat?.CloseAllFor(player.Id);
        // A successful reset proves the owner, so their sign-in is no longer held back.
        await _lockout.ClearAsync(request.Email, ipAddress);

        await _auditLog.AppendAsync(AuditLog.Create(
            player.Id, "PasswordReset", null,
            "Password reset — all sessions revoked", ipAddress));

        return true;
    }

    public async Task<ChangePasswordResult> ChangePasswordAsync(
        Guid playerId, ChangePasswordRequest request, string ipAddress)
    {
        var player = await _players.FindByIdAsync(playerId);
        if (player is null || player.IsBanned)
            return new ChangePasswordResult(ChangePasswordStatus.NotFound);

        if (!BCrypt.Net.BCrypt.Verify(request.CurrentPassword, player.PasswordHash))
        {
            await _auditLog.AppendAsync(AuditLog.Create(
                player.Id, "PasswordChangeFailed", null, "Wrong current password", ipAddress));
            return new ChangePasswordResult(ChangePasswordStatus.WrongPassword);
        }

        if (request.NewPassword == request.CurrentPassword)
            return new ChangePasswordResult(ChangePasswordStatus.SamePassword);

        player.SetPasswordHash(BCrypt.Net.BCrypt.HashPassword(request.NewPassword, BcryptWorkFactor));
        await _players.UpdateAsync(player);

        // SECURITY: a password change must cut off anyone else holding a session. Every refresh token
        // goes, then this device gets a new pair so the player who made the change stays in.
        await _refreshTokens.RevokeAllActiveAsync(player.Id, RefreshTokenRevokeReason.PasswordChanged);
        _chat?.CloseAllFor(player.Id);
        var tokens = await IssueTokenPairAsync(player, ipAddress);

        await _auditLog.AppendAsync(AuditLog.Create(
            player.Id, "PasswordChanged", null,
            "Password changed while logged in. Other sessions revoked", ipAddress));

        return new ChangePasswordResult(ChangePasswordStatus.Success, tokens);
    }

    public async Task<AdminAccountResult> CreateAccountByAdminAsync(
        string email, string username, string temporaryPassword, CancellationToken ct = default)
    {
        if (await _players.EmailExistsAsync(email, ct) || await _players.UsernameExistsAsync(username, ct))
            return new AdminAccountResult(AdminAccountStatus.Duplicate, Guid.Empty, username, email);

        var passwordHash = BCrypt.Net.BCrypt.HashPassword(temporaryPassword, BcryptWorkFactor);
        var player = Player.Create(username, email, passwordHash);
        // The owner knows this password, so the player picks their own at first login. The terms are
        // not stamped: the player accepts them at first login too.
        player.RequirePasswordChange();
        await _players.CreateAsync(player, ct);
        await _equipment.GrantStarterKitAsync(player.Id, ct);

        await _auditLog.AppendAsync(AuditLog.Create(
            player.Id, "AccountCreatedByAdmin", null,
            "Account created by admin-cli; the player chooses a new password at first login", "admin-cli"));

        return new AdminAccountResult(AdminAccountStatus.Created, player.Id, player.Username, player.Email);
    }

    public async Task<bool> LogoutEverywhereAsync(Guid playerId, string ipAddress)
    {
        var player = await _players.FindByIdAsync(playerId);
        if (player is null) return false;

        await _refreshTokens.RevokeAllActiveAsync(player.Id, RefreshTokenRevokeReason.LoggedOutEverywhere);

        _chat?.CloseAllFor(player.Id);
        await _auditLog.AppendAsync(AuditLog.Create(
            player.Id, "LogoutEverywhere", null, "All sessions ended by the player", ipAddress));
        return true;
    }

    /// <summary>8 chars in XXXX-XXXX form. ~49 bits of entropy at a 15-min single-use TTL.</summary>
    private static string GenerateResetCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(8);
        var chars = new char[8];
        for (int i = 0; i < 8; i++)
            chars[i] = ResetCodeAlphabet[bytes[i] % ResetCodeAlphabet.Length];
        return $"{new string(chars, 0, 4)}-{new string(chars, 4, 4)}";
    }

    /// <summary>Uppercases and strips separators/whitespace so player typos in form don't reject.</summary>
    private static string NormalizeResetCode(string code)
        => new(code.Trim().ToUpperInvariant().Where(c => c != '-' && c != ' ').ToArray());

    private async Task<AuthResponse> IssueTokenPairAsync(Player player, string ipAddress)
    {
        // Trim to the cap, not by one: if races (or historical drift) ever push the count past the
        // cap, a single-revoke would leave it permanently exceeded — every login would trim one and
        // add one. Looping restores the invariant on the next issue regardless of how it drifted.
        var activeSessions = await _refreshTokens.CountActiveSessionsAsync(player.Id);
        while (activeSessions >= MaxConcurrentSessions)
        {
            var oldest = await _refreshTokens.FindOldestActiveAsync(player.Id);
            if (oldest is null) break;
            await _refreshTokens.RevokeAsync(oldest, RefreshTokenRevokeReason.SessionLimit);
            activeSessions--;
        }

        var rawToken = GenerateSecureToken();
        var tokenHash = HashToken(rawToken);
        var expiresAt = DateTimeOffset.UtcNow.Add(RefreshTokenLifetime);

        var refreshToken = new RefreshToken(player.Id, tokenHash, expiresAt, ipAddress);
        await _refreshTokens.CreateAsync(refreshToken);

        var accessTokenExpiry = DateTimeOffset.UtcNow.Add(AccessTokenLifetime);
        var accessToken = GenerateAccessToken(player, accessTokenExpiry);

        // flag stale terms acceptance on every token issue (login/refresh/register).
        var currentTermsVersion = _config.GetValue("Legal:CurrentTermsVersion", 1);

        return new AuthResponse
        {
            AccessToken = accessToken,
            RefreshToken = rawToken,
            AccessTokenExpiry = accessTokenExpiry,
            RequiresTermsAcceptance = player.AcceptedTermsVersion < currentTermsVersion,
            CurrentTermsVersion = currentTermsVersion,
        };
    }

    // SECURITY/CORRECTNESS: signing credentials are created once per private key and reused for
    // the process lifetime. Microsoft.IdentityModel caches signature providers that hold a
    // reference to the RSA key, so the key must NOT be disposed per call — a previous
    // `using var rsa = RSA.Create()` disposed it at method exit, and the cached provider then hit
    // the disposed key on the 2nd+ token signed, throwing ObjectDisposedException (intermittent
    // 500 on login/register/refresh). Keyed by PEM so unit tests with per-test keys stay isolated.
    // Mirrors the long-lived public verification key built once in Program.cs.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SigningCredentials>
        SigningCredentialsByPem = new();

    private SigningCredentials GetSigningCredentials()
    {
        // PEM may arrive single-line with literal "\n" (a Docker .env can't hold real newlines) — normalize.
        var privateKeyPem = Configuration.PemKey.Normalize(_config["Jwt:PrivateKey"]);

        return SigningCredentialsByPem.GetOrAdd(privateKeyPem, static pem =>
        {
            var rsa = RSA.Create();
            rsa.ImportFromPem(pem);  // intentionally not disposed — long-lived signing key
            return new SigningCredentials(new RsaSecurityKey(rsa), SecurityAlgorithms.RsaSha256);
        });
    }

    private string GenerateAccessToken(Player player, DateTimeOffset expiry)
    {
        var credentials = GetSigningCredentials();

        var claims = new List<Claim>
        {
            new Claim(JwtRegisteredClaimNames.Sub,   player.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Name,  player.Username),
            new Claim(JwtRegisteredClaimNames.Email, player.Email),
            new Claim(JwtRegisteredClaimNames.Jti,   Guid.NewGuid().ToString()),
            new Claim("display_name",                player.DisplayName),
        };

        // Emit one role claim per set flag (skip None)
        foreach (PlayerRoles flag in Enum.GetValues<PlayerRoles>())
        {
            if (flag != PlayerRoles.None && player.HasRole(flag))
                claims.Add(new Claim(ClaimTypes.Role, flag.ToString()));
        }

        var token = new JwtSecurityToken(
            issuer: _config["Jwt:Issuer"],
            audience: _config["Jwt:Audience"],
            claims: claims,
            notBefore: DateTimeOffset.UtcNow.UtcDateTime,
            expires: expiry.UtcDateTime,
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static string GenerateSecureToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Base64UrlEncoder.Encode(bytes);
    }

    private static string HashToken(string rawToken)
    {
        var bytes = Encoding.UTF8.GetBytes(rawToken);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
