using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Infrastructure.Persistence;
using ROTA.Infrastructure.Seeding;

namespace ROTA.Api;

/// <summary>
/// Admin bootstrap CLI — invoked when the first argument is a recognized command.
/// Reuses the application's service layer; never duplicates business logic.
/// </summary>
/// <remarks>
/// Usage (from the ROTA.Api project directory):
/// <code>
///   dotnet run --project src/ROTA.Api -- seed-admin
///   dotnet run --project src/ROTA.Api -- gen-beta-key [count]
///   dotnet run --project src/ROTA.Api -- promote {user|guid} {Role}
///   dotnet run --project src/ROTA.Api -- demote {user|guid} {Role}
///   dotnet run --project src/ROTA.Api -- flag-dev {user|guid}
///   dotnet run --project src/ROTA.Api -- unflag-dev {user|guid}
///   dotnet run --project src/ROTA.Api -- leaderboard-refresh-stat
///   dotnet run --project src/ROTA.Api -- mastery-refresh-rating
///   dotnet run --project src/ROTA.Api -- grant-gear {user|guid} {gearDefId} [qty]
///   dotnet run --project src/ROTA.Api -- grant-starter-kit {user|guid|--all}
///   dotnet run --project src/ROTA.Api -- gauntlet-open {name} {startsAt} {endsAt}
///   dotnet run --project src/ROTA.Api -- gauntlet-close {eventId}
///   dotnet run --project src/ROTA.Api -- gauntlet-settle {eventId}
///   dotnet run --project src/ROTA.Api -- issue-reset-code {email|user} [minutes]
///   dotnet run --project src/ROTA.Api -- allow-email-change {user|guid}
///   dotnet run --project src/ROTA.Api -- create-account {email} {username} {temporaryPassword}
///   dotnet run --project src/ROTA.Api -- require-password-change {user|guid|email}
///   dotnet run --project src/ROTA.Api -- refill-all {Energy|Stamina|Honor|Health}
///   dotnet run --project src/ROTA.Api -- maintenance {on [message]|off|status}
///   dotnet run --project src/ROTA.Api -- motd {set <text>|clear}
///   dotnet run --project src/ROTA.Api -- nonstop [hours]
///   dotnet run --project src/ROTA.Api -- beta-reset [--purge-accounts] [--keep name,name] [--confirm WIPE-BETA]
/// </code>
/// </remarks>
public static class AdminCli
{
    private static readonly HashSet<string> KnownCommands =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "seed-admin",
            "gen-beta-key",
            "promote",
            "demote",
            "flag-dev",
            "unflag-dev",
            "leaderboard-refresh-stat",
            "mastery-refresh-rating",
            "grant-gear",
            "grant-starter-kit",
            "gauntlet-open",
            "gauntlet-close",
            "gauntlet-settle",
            "beta-reset",
            "issue-reset-code",
            "allow-email-change",
            "create-account",
            "require-password-change",
            "refill-all",
            "maintenance",
            "client-errors",
            "motd",
            "nonstop",
        };

    /// <summary>Returns true if <paramref name="firstArg"/> is a recognised CLI command.</summary>
    public static bool IsCommand(string firstArg)
        => KnownCommands.Contains(firstArg);

    /// <summary>
    /// Builds the service container, applies pending migrations, runs the requested command,
    /// and returns an OS exit code. Kestrel is never started.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, WebApplicationBuilder builder)
    {
        var app = builder.Build();

        // Apply any pending migrations so commands work against a fresh DB.
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            await db.Database.MigrateAsync();
        }

        var command = args[0].ToLowerInvariant();

        try
        {
            return command switch
            {
                "seed-admin"               => await RunSeedAdmin(app.Services),
                "gen-beta-key"             => await RunGenBetaKey(app.Services, args),
                "promote"                  => await RunRoleChange(app.Services, args, grant: true),
                "demote"                   => await RunRoleChange(app.Services, args, grant: false),
                "flag-dev"                 => await RunFlagDev(app.Services, args, grant: true),
                "unflag-dev"               => await RunFlagDev(app.Services, args, grant: false),
                "leaderboard-refresh-stat" => await RunLeaderboardRefreshStat(app.Services),
                "mastery-refresh-rating"   => await RunMasteryRefreshRating(app.Services),
                "grant-gear"               => await RunGrantGear(app.Services, args),
                "grant-starter-kit"        => await RunGrantStarterKit(app.Services, args),
                "gauntlet-open"            => await RunGauntletOpen(app.Services, args),
                "gauntlet-close"           => await RunGauntletClose(app.Services, args),
                "gauntlet-settle"          => await RunGauntletSettle(app.Services, args),
                "beta-reset"               => await RunBetaReset(app.Services, args),
                "issue-reset-code"         => await RunIssueResetCode(app.Services, args),
                "allow-email-change"       => await RunAllowEmailChange(app.Services, args),
                "create-account"           => await RunCreateAccount(app.Services, args),
                "require-password-change"  => await RunRequirePasswordChange(app.Services, args),
                "refill-all"               => await RunRefillAll(app.Services, args),
                "maintenance"              => await RunMaintenance(app.Services, args),
                "client-errors"            => await RunClientErrors(app.Services, args),
                "motd"                     => await RunMotd(app.Services, args),
                "nonstop"                  => await RunNonstop(app.Services, args),
                _                          => UnknownCommand(command),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"CLI error: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunSeedAdmin(IServiceProvider services)
    {
        await SeedData.EnsureAdminAsync(services);
        Console.WriteLine("seed-admin: complete.");
        return 0;
    }

    private static async Task<int> RunGenBetaKey(IServiceProvider services, string[] args)
    {
        int count = 1;
        if (args.Length >= 2 && !int.TryParse(args[1], out count))
        {
            Console.Error.WriteLine($"gen-beta-key: invalid count '{args[1]}'. Usage: gen-beta-key [count]");
            return 1;
        }

        if (count < 1 || count > 100)
        {
            Console.Error.WriteLine("gen-beta-key: count must be between 1 and 100.");
            return 1;
        }

        using var scope = services.CreateScope();
        var betaKeyService = scope.ServiceProvider.GetRequiredService<IBetaKeyService>();

        // Guid.Empty = CLI/system actor (no DB actor check, no CreatedByPlayerId written)
        var keys = await betaKeyService.GenerateAsync(actorPlayerId: Guid.Empty, count);

        Console.WriteLine($"Generated {keys.Count} key(s):");
        foreach (var k in keys)
            Console.WriteLine($"  {k.Key}");

        return 0;
    }

    private static async Task<int> RunRoleChange(IServiceProvider services, string[] args, bool grant)
    {
        var verb = grant ? "promote" : "demote";

        if (args.Length < 3)
        {
            Console.Error.WriteLine($"{verb}: usage: {verb} <user|guid> <Role>");
            return 1;
        }

        var target   = args[1];
        var roleArg  = args[2];

        if (!Enum.TryParse<PlayerRoles>(roleArg, ignoreCase: true, out var role))
        {
            Console.Error.WriteLine($"{verb}: '{roleArg}' is not a valid role. Valid roles: Admin, Moderator.");
            return 1;
        }

        using var scope = services.CreateScope();
        var adminService = scope.ServiceProvider.GetRequiredService<IAdminService>();

        var result = grant
            ? await adminService.GrantRoleAsync(Guid.Empty, target, role)
            : await adminService.RevokeRoleAsync(Guid.Empty, target, role);

        if (!result.Success)
        {
            Console.Error.WriteLine($"{verb}: failed — {result.FailureReason}");
            return 1;
        }

        Console.WriteLine($"{verb}: {target} → {role} {(grant ? "granted" : "revoked")}.");
        return 0;
    }

    // flag/unflag a developer account. flag-dev grants the Developer flag and auto-joins the hidden
    // Dev guild ("The Dev Coffee Shop"); unflag-dev removes from the dev guild and revokes the flag.
    private static async Task<int> RunFlagDev(IServiceProvider services, string[] args, bool grant)
    {
        var verb = grant ? "flag-dev" : "unflag-dev";
        if (args.Length < 2)
        {
            Console.Error.WriteLine($"{verb}: usage: {verb} <user|guid>");
            return 1;
        }

        var target = args[1];
        var status = await SeedData.FlagDeveloperAsync(services, target, grant);
        if (status is null)
        {
            Console.Error.WriteLine($"{verb}: player '{target}' not found.");
            return 1;
        }

        Console.WriteLine($"{verb}: {status}");
        return 0;
    }

    // Password reset without email: prints a one-time code for the owner to pass to the player, who
    // enters it on the login screen (Forgot password? -> Have a code?) with their email and a new
    // password. Nobody but the player ever knows the new password.
    private static async Task<int> RunIssueResetCode(IServiceProvider services, string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: issue-reset-code {email|user} [minutes, default 60, max 43200 = 30 days]");
            return 1;
        }
        int minutes = 60;
        if (args.Length >= 3 && (!int.TryParse(args[2], out minutes) || minutes < 1 || minutes > 43200))
        {
            Console.Error.WriteLine($"issue-reset-code: minutes must be 1-43200 (30 days), got '{args[2]}'.");
            return 1;
        }

        using var scope = services.CreateScope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthService>();
        var issued = await auth.IssuePasswordResetCodeAsync(args[1], TimeSpan.FromMinutes(minutes), "admin-cli");
        if (issued is null)
        {
            Console.Error.WriteLine($"issue-reset-code: no active account matches '{args[1]}'.");
            return 1;
        }

        Console.WriteLine($"issue-reset-code: account {issued.Username} ({issued.Email})");
        Console.WriteLine($"  code    : {issued.Code}");
        Console.WriteLine($"  expires : {issued.ExpiresAt:yyyy-MM-dd HH:mm} UTC");
        Console.WriteLine("  The player opens Forgot password?, taps Have a code?, and enters this email, the code");
        Console.WriteLine("  and a new password. The code works once; any earlier code for this account no longer works.");
        return 0;
    }

    // Email changes are owner-gated by design (2026-11-10): the player makes the change themselves, in
    // game, but only after the owner allows one here. The game prompts them while it is allowed.
    // An account the owner makes for someone (family, a tester): a temporary password, no beta key. The
    // game asks them to choose their own password the first time they log in, and to accept the terms.
    // The password is never printed.
    private static async Task<int> RunCreateAccount(IServiceProvider services, string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("Usage: create-account {email} {username} {temporaryPassword}");
            Console.Error.WriteLine("  The player chooses their own password the first time they log in.");
            return 1;
        }
        var email = args[1].Trim().ToLowerInvariant();
        var username = args[2].Trim();
        var password = args[3];

        using var scope = services.CreateScope();

        // The sign-up rules for the email, username and password. The beta key and terms are not asked here.
        var validator = scope.ServiceProvider.GetRequiredService<FluentValidation.IValidator<ROTA.Shared.DTOs.RegisterRequest>>();
        var check = await validator.ValidateAsync(new ROTA.Shared.DTOs.RegisterRequest
        {
            Email = email, Username = username, Password = password, BetaKey = "admin-cli",
        });
        var problems = check.Errors
            .Where(f => f.PropertyName is nameof(ROTA.Shared.DTOs.RegisterRequest.Email)
                                       or nameof(ROTA.Shared.DTOs.RegisterRequest.Username)
                                       or nameof(ROTA.Shared.DTOs.RegisterRequest.Password))
            .Select(f => f.ErrorMessage)
            .Distinct()
            .ToList();
        if (problems.Count > 0)
        {
            Console.Error.WriteLine("create-account: not created.");
            foreach (var p in problems) Console.Error.WriteLine("  " + p);
            return 1;
        }

        var auth = scope.ServiceProvider.GetRequiredService<IAuthService>();
        var result = await auth.CreateAccountByAdminAsync(email, username, password);
        if (result.Status == AdminAccountStatus.Duplicate)
        {
            Console.Error.WriteLine($"create-account: the email '{email}' or the username '{username}' is already taken.");
            return 1;
        }

        Console.WriteLine($"create-account: '{result.Username}' ({result.Email}) created.");
        Console.WriteLine("  At first login the game asks them to choose their own password and to accept the terms.");
        return 0;
    }

    // Makes an existing account choose a new password at its next login (a password the owner set or shared).
    private static async Task<int> RunRequirePasswordChange(IServiceProvider services, string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: require-password-change {user|guid|email}");
            return 1;
        }

        using var scope = services.CreateScope();
        var playerRepo = scope.ServiceProvider.GetRequiredService<IPlayerRepository>();
        var audit      = scope.ServiceProvider.GetRequiredService<IAuditLogRepository>();

        Player? player = Guid.TryParse(args[1], out var id) ? await playerRepo.FindByIdAsync(id)
                       : args[1].Contains('@')              ? await playerRepo.FindByEmailAsync(args[1].Trim().ToLowerInvariant())
                       :                                      await playerRepo.FindByUsernameAsync(args[1]);
        if (player is null)
        {
            Console.Error.WriteLine($"require-password-change: player '{args[1]}' not found.");
            return 1;
        }

        player.RequirePasswordChange();
        await playerRepo.UpdateAsync(player);
        await audit.AppendAsync(AuditLog.Create(
            player.Id, "PasswordChangeRequired", null, "New password required at next login, by admin-cli", "admin-cli"));

        Console.WriteLine($"require-password-change: '{player.Username}' ({player.Email}) chooses a new password at their next login.");
        return 0;
    }

    // Fills one bar to its max for every player, e.g. after a balance change. Each player's bar is
    // refilled through the energy service, so its regen clock restarts the same way a gem refill does.
    private static async Task<int> RunRefillAll(IServiceProvider services, string[] args)
    {
        // Honor is stored as GuildStamina.
        var name = args.Length < 2 ? "" : args[1].Equals("honor", StringComparison.OrdinalIgnoreCase) ? "GuildStamina" : args[1];
        if (!Enum.TryParse<ResourceType>(name, ignoreCase: true, out var type) || !Enum.IsDefined(type)
            || int.TryParse(name, out _))
        {
            Console.Error.WriteLine("Usage: refill-all {Energy|Stamina|Honor|Health}");
            return 1;
        }

        using var scope = services.CreateScope();
        var db     = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
        var energy = scope.ServiceProvider.GetRequiredService<IEnergyService>();

        var ids = await db.Players.AsNoTracking().Where(p => !p.IsDeleted).Select(p => p.Id).ToListAsync();
        foreach (var pid in ids)
            await energy.RefillToMaxAsync(pid, type);

        Console.WriteLine($"refill-all: {type} filled to max for {ids.Count} player(s).");
        return 0;
    }

    private static async Task<int> RunAllowEmailChange(IServiceProvider services, string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: allow-email-change {user|guid}");
            return 1;
        }

        using var scope = services.CreateScope();
        var playerRepo = scope.ServiceProvider.GetRequiredService<IPlayerRepository>();
        var audit      = scope.ServiceProvider.GetRequiredService<IAuditLogRepository>();

        Player? player = Guid.TryParse(args[1], out var id)
            ? await playerRepo.FindByIdAsync(id)
            : await playerRepo.FindByUsernameAsync(args[1]);
        if (player is null)
        {
            Console.Error.WriteLine($"allow-email-change: player '{args[1]}' not found.");
            return 1;
        }

        player.AllowEmailChange();
        await playerRepo.UpdateAsync(player);
        await audit.AppendAsync(AuditLog.Create(
            player.Id, "EmailChangeAllowed", null, "One email change allowed by admin-cli", "admin-cli"));

        Console.WriteLine($"allow-email-change: '{player.Username}' ({player.Email}) may change their email once.");
        Console.WriteLine("  The game asks them for a new email (and their password) the next time they log in.");
        return 0;
    }

    // Maintenance mode: every game request is answered 503 with this line until it is switched off.
    // Admin accounts still get in. Switch it on before a deploy and off once the new build checks out.
    // Accounts that hit or quested in nearly every hour of the last day. It only lists them: a long day and
    // a script can look alike for one day, so compare the three-day number before doing anything.
    private static async Task<int> RunNonstop(IServiceProvider services, string[] args)
    {
        int min = 20;
        if (args.Length >= 2 && (!int.TryParse(args[1], out min) || min is < 1 or > 24))
        {
            Console.Error.WriteLine("Usage: nonstop [hours, 1 to 24; default 20]");
            return 1;
        }

        var busy = await services.GetRequiredService<IPlayHours>().ListAsync(min, DateTimeOffset.UtcNow);
        if (busy.Count == 0)
        {
            Console.WriteLine($"Nobody played in {min} or more of the last 24 hours.");
            return 0;
        }

        using var scope = services.CreateScope();
        var players = scope.ServiceProvider.GetRequiredService<IPlayerRepository>();
        Console.WriteLine($"{"Account",-24} {"Level",6} {"Last 24h",9} {"Last 72h",9}");
        foreach (var (id, day, all) in busy)
        {
            var player = await players.FindByIdAsync(id);
            Console.WriteLine($"{player?.Username ?? id.ToString("N"),-24} {player?.Level,6} {day,8}h {all,8}h");
        }
        return 0;
    }

    private static async Task<int> RunMaintenance(IServiceProvider services, string[] args)
    {
        var notices = services.GetRequiredService<IServiceNoticeStore>();
        string mode = args.Length >= 2 ? args[1].ToLowerInvariant() : "status";
        switch (mode)
        {
            case "on":
                await notices.SetMaintenanceAsync(true, args.Length >= 3 ? string.Join(' ', args.Skip(2)) : null);
                break;
            case "off":
                await notices.SetMaintenanceAsync(false, null);
                break;
            case "status":
                break;
            default:
                Console.Error.WriteLine("Usage: maintenance {on [message]|off|status}");
                return 1;
        }
        var n = await notices.GetAsync();
        Console.WriteLine(n.Maintenance ? $"maintenance: ON  \"{n.MaintenanceMessage}\"" : "maintenance: off");
        Console.WriteLine("  The running API sees a change within about five seconds.");
        return 0;
    }

    // What players' browsers have reported in the last 30 days, newest first: client-errors [how many]
    private static async Task<int> RunClientErrors(IServiceProvider services, string[] args)
    {
        int take = args.Length >= 2 && int.TryParse(args[1], out var n) ? n : 20;
        var errors = await services.GetRequiredService<IClientErrorStore>().ListAsync(take);
        if (errors.Count == 0) { Console.WriteLine("client-errors: none in the last 30 days."); return 0; }
        foreach (var e in errors)
            Console.WriteLine($"{e.LastSeen:yyyy-MM-dd HH:mm}  x{e.Count}  v{e.Version}  {e.Message.Split('\n')[0]}");
        return 0;
    }

    // Message of the day: one line shown on Home.
    private static async Task<int> RunMotd(IServiceProvider services, string[] args)
    {
        var notices = services.GetRequiredService<IServiceNoticeStore>();
        string mode = args.Length >= 2 ? args[1].ToLowerInvariant() : "";
        if (mode == "set" && args.Length >= 3) await notices.SetMotdAsync(string.Join(' ', args.Skip(2)));
        else if (mode == "clear") await notices.SetMotdAsync(null);
        else
        {
            Console.Error.WriteLine("Usage: motd {set <text>|clear}");
            return 1;
        }
        var n = await notices.GetAsync();
        Console.WriteLine(n.Motd is null ? "motd: (none)" : $"motd: \"{n.Motd}\"");
        return 0;
    }

    private static async Task<int> RunLeaderboardRefreshStat(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var leaderboardService = scope.ServiceProvider.GetRequiredService<ILeaderboardService>();

        var count = await leaderboardService.SnapshotStatBoardAsync();

        Console.WriteLine($"leaderboard-refresh-stat: complete. {count} player(s) snapshotted across StatAttack, StatDefense, StatDiscernment boards.");
        return 0;
    }

    private static async Task<int> RunMasteryRefreshRating(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var masteryService = scope.ServiceProvider.GetRequiredService<IMasteryService>();

        var count = await masteryService.SnapshotRatingBoardAsync();

        Console.WriteLine($"mastery-refresh-rating: complete. {count} player(s) snapshotted onto the MasteryRating boards.");
        return 0;
    }

    // The starter kit for accounts that predate it (registration grants it from 2026-09-12).
    // Idempotent: owned pieces are not granted again and worn slots keep what they wear.
    private static async Task<int> RunGrantStarterKit(IServiceProvider services, string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("grant-starter-kit: usage: grant-starter-kit <username|guid|--all>");
            return 1;
        }

        using var scope = services.CreateScope();
        var playerRepo = scope.ServiceProvider.GetRequiredService<IPlayerRepository>();
        var equipment  = scope.ServiceProvider.GetRequiredService<IEquipmentService>();

        if (args[1] == "--all")
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            var ids = await db.Players.AsNoTracking().Where(p => !p.IsDeleted).Select(p => p.Id).ToListAsync();
            int n = 0;
            foreach (var pid in ids)
            {
                await equipment.GrantStarterKitAsync(pid);
                n++;
            }
            Console.WriteLine($"grant-starter-kit: {n} player(s) checked; missing pieces granted, empty slots dressed.");
            return 0;
        }

        Player? player = Guid.TryParse(args[1], out var id)
            ? await playerRepo.FindByIdAsync(id)
            : await playerRepo.FindByUsernameAsync(args[1]);
        if (player is null)
        {
            Console.Error.WriteLine($"grant-starter-kit: player '{args[1]}' not found.");
            return 1;
        }

        await equipment.GrantStarterKitAsync(player.Id);
        Console.WriteLine($"grant-starter-kit: '{player.Username}' ({player.Id}) — missing pieces granted, empty slots dressed.");
        return 0;
    }

    private static async Task<int> RunGrantGear(IServiceProvider services, string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("grant-gear: usage: grant-gear <username|guid> <gearDefinitionId> [quantity]");
            return 1;
        }
        var userArg  = args[1];
        var gearId   = args[2];
        var qty      = args.Length >= 4 && int.TryParse(args[3], out var q) ? q : 1;
        if (qty < 1) { Console.Error.WriteLine("grant-gear: quantity must be >= 1"); return 1; }

        using var scope = services.CreateScope();
        var playerRepo = scope.ServiceProvider.GetRequiredService<IPlayerRepository>();
        var equipment  = scope.ServiceProvider.GetRequiredService<IEquipmentService>();

        Player? player = Guid.TryParse(userArg, out var id)
            ? await playerRepo.FindByIdAsync(id)
            : await playerRepo.FindByUsernameAsync(userArg);

        if (player is null)
        {
            Console.Error.WriteLine($"grant-gear: player '{userArg}' not found.");
            return 1;
        }

        await equipment.GrantGearAsync(player.Id, gearId, qty);
        Console.WriteLine($"grant-gear: granted {qty}× '{gearId}' to player '{player.Username}' ({player.Id}).");
        return 0;
    }

    // Gauntlet event lifecycle. CLI uses the system bypass (no actor check),
    // matching the existing promote/demote/grant-gear commands.
    private static async Task<int> RunGauntletOpen(IServiceProvider services, string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("gauntlet-open: usage: gauntlet-open <name> <startsAt> <endsAt> [neck|ring]  (ISO-8601 timestamps; kind defaults to neck)");
            return 1;
        }
        var name = args[1];
        if (!DateTimeOffset.TryParse(args[2], out var startsAt))
        {
            Console.Error.WriteLine($"gauntlet-open: invalid startsAt '{args[2]}' (use ISO-8601, e.g. 2026-06-10T00:00:00Z).");
            return 1;
        }
        if (!DateTimeOffset.TryParse(args[3], out var endsAt))
        {
            Console.Error.WriteLine($"gauntlet-open: invalid endsAt '{args[3]}' (use ISO-8601, e.g. 2026-06-17T00:00:00Z).");
            return 1;
        }

        // optional 4th arg: event kind (neck = standard run, ring = the rare run).
        var kind = ROTA.Domain.Enums.GauntletEventKind.Neck;
        if (args.Length >= 5 && !Enum.TryParse(args[4], ignoreCase: true, out kind))
        {
            Console.Error.WriteLine($"gauntlet-open: invalid kind '{args[4]}' (use 'neck' or 'ring').");
            return 1;
        }

        using var scope = services.CreateScope();
        var admin = scope.ServiceProvider.GetRequiredService<IGauntletAdminService>();
        var result = await admin.OpenEventAsync(name, startsAt, endsAt, kind);
        if (!result.Success)
        {
            Console.Error.WriteLine($"gauntlet-open: failed — {result.FailureReason}");
            return 1;
        }
        Console.WriteLine($"gauntlet-open: opened {result.Event!.Kind} event {result.Event.Id} '{result.Event.Name}' (run #{result.Event.RunNumber}, state {result.Event.State}).");
        return 0;
    }

    private static async Task<int> RunGauntletClose(IServiceProvider services, string[] args)
        => await RunGauntletLifecycle(services, args, "gauntlet-close", close: true);

    private static async Task<int> RunGauntletSettle(IServiceProvider services, string[] args)
        => await RunGauntletLifecycle(services, args, "gauntlet-settle", close: false);

    private static async Task<int> RunGauntletLifecycle(
        IServiceProvider services, string[] args, string verb, bool close)
    {
        if (args.Length < 2 || !Guid.TryParse(args[1], out var eventId))
        {
            Console.Error.WriteLine($"{verb}: usage: {verb} <eventId>");
            return 1;
        }

        using var scope = services.CreateScope();
        var admin = scope.ServiceProvider.GetRequiredService<IGauntletAdminService>();
        var result = close
            ? await admin.CloseEventAsync(eventId)
            : await admin.SettleEventAsync(eventId);

        if (!result.Success)
        {
            Console.Error.WriteLine($"{verb}: failed — {result.FailureReason}");
            return 1;
        }
        Console.WriteLine($"{verb}: event {result.Event!.Id} → state {result.Event.State}.");
        // Surface the settlement payout counts (System 16 Slice 5) when present.
        if (result.Settlement is { } s)
            Console.WriteLine(
                $"  payout: ranks={s.RanksSettled}, tokens={s.TokensGranted}, " +
                $"pitchfork={s.PitchforkGranted}, trophies={s.TrophiesGranted}, honors={s.HonorsWritten}.");
        return 0;
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'. Valid commands: seed-admin, gen-beta-key, promote, demote, flag-dev, unflag-dev, leaderboard-refresh-stat, mastery-refresh-rating, grant-gear, gauntlet-open, gauntlet-close, gauntlet-settle.");
        return 1;
    }

    /// <summary>
    /// Between-wave beta reset: clears the world, keeps the logins.
    /// </summary>
    /// <remarks>
    /// Runs a dry run unless <c>--confirm WIPE-BETA</c> is passed, because the failure mode of the
    /// opposite default is unrecoverable. Prints the same report either way, so what you previewed
    /// is what you get.
    /// </remarks>
    private static async Task<int> RunBetaReset(IServiceProvider services, string[] args)
    {
        const string Phrase = "WIPE-BETA";

        bool purge = args.Contains("--purge-accounts", StringComparer.OrdinalIgnoreCase);
        var keep = new List<string>();
        for (int i = 1; i < args.Length - 1; i++)
            if (string.Equals(args[i], "--keep", StringComparison.OrdinalIgnoreCase))
                keep.AddRange(args[i + 1].Split(',', StringSplitOptions.RemoveEmptyEntries
                                                   | StringSplitOptions.TrimEntries));

        int ci = Array.FindIndex(args, a => string.Equals(a, "--confirm", StringComparison.OrdinalIgnoreCase));
        bool confirmed = ci >= 0 && ci + 1 < args.Length && args[ci + 1] == Phrase;
        if (ci >= 0 && !confirmed)
        {
            Console.Error.WriteLine($"beta-reset: --confirm must be followed by exactly {Phrase}.");
            return 1;
        }

        using var scope = services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IBetaResetService>();
        var report = await svc.RunAsync(dryRun: !confirmed, purgeAccounts: purge, keepUsernames: keep);

        if (report.UnclassifiedTables.Count > 0)
        {
            Console.Error.WriteLine("beta-reset: REFUSED — these tables are not classified as keep or wipe:");
            foreach (var t in report.UnclassifiedTables) Console.Error.WriteLine($"    {t}");
            Console.Error.WriteLine("Classify them in BetaResetService before running a reset.");
            return 1;
        }

        Console.WriteLine(report.DryRun
            ? $"beta-reset DRY RUN — nothing was written. Re-run with --confirm {Phrase} to apply."
            : "beta-reset APPLIED.");
        Console.WriteLine($"  accounts reset  : {report.PlayersReset}");
        Console.WriteLine($"  accounts purged : {report.PlayersPurged}");
        if (keep.Count > 0)
            Console.WriteLine($"  accounts kept   : {string.Join(", ", keep)}");
        Console.WriteLine($"  beta keys       : {report.UnredeemedKeysDeleted} unredeemed deleted, "
                          + $"{report.RedeemedKeysKept} redeemed kept");
        Console.WriteLine($"  rows removed    : {report.TotalRowsDeleted} across "
                          + $"{report.RowsDeletedByTable.Count} table(s)");
        foreach (var kv in report.RowsDeletedByTable)
            Console.WriteLine($"      {kv.Key,-36} {kv.Value,10}");
        Console.WriteLine("  untouched       :");
        foreach (var kv in report.TablesKept)
            Console.WriteLine($"      {kv.Key,-36} {kv.Value}");
        return 0;
    }
}
