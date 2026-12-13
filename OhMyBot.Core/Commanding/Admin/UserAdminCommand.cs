using Microsoft.EntityFrameworkCore;
using OhMyBot.Contracts;
using OhMyBot.Contracts.Grpc;
using OhMyBot.Core.Infrastructure.Data;
using OhMyBot.Core.Infrastructure.Data.Entities;
using OhMyBot.Core.Infrastructure.Identity;

namespace OhMyBot.Core.Commanding.Admin;

public sealed class UserAdminCommand(
    CoreDbContext dbContext,
    IIdentityCache identityCache,
    TimeProvider timeProvider) : IAdminCommand
{
    private static readonly AdminCommandDefinition CommandDefinition = new(
        "user",
        "user (-id|--id=<core-user-id> | -p|--platform=<platform> -uid|--uid=<uid>) [-sp|--set-priv=<priv>] [-gp|--get-priv]",
        "Manage core/platform users.",
        [],
        [
            new AdminCommandOptionDefinition("-id, --id", "specify core user id"),
            new AdminCommandOptionDefinition("-p, --platform", "specify platform: telegram, qq, qqofficial"),
            new AdminCommandOptionDefinition("-uid, --uid", "specify platform user id, required with platform"),
            new AdminCommandOptionDefinition("-sp, --set-priv", $"set privileges: {UserPrivilegeNames.SupportedValues}"),
            new AdminCommandOptionDefinition("-gp, --get-priv", "get privileges")
        ],
        [
            "user -id 1",
            "user -p telegram -uid 123456",
            "user -p telegram -uid 123456 -sp owner"
        ]);

    private static readonly IReadOnlyDictionary<string, AdminCommandOptionSpec> OptionSpecs =
        new Dictionary<string, AdminCommandOptionSpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = new("id", IsFlag: false),
            ["p"] = new("platform", IsFlag: false),
            ["platform"] = new("platform", IsFlag: false),
            ["uid"] = new("uid", IsFlag: false),
            ["sp"] = new("set-priv", IsFlag: false),
            ["set-priv"] = new("set-priv", IsFlag: false),
            ["priv"] = new("set-priv", IsFlag: false),
            ["gp"] = new("get-priv", IsFlag: true),
            ["get-priv"] = new("get-priv", IsFlag: true)
        };

    public AdminCommandDefinition Definition => CommandDefinition;

    public async Task<AdminCommandResult> ExecuteAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        AdminCommandParseResult parsed;
        try
        {
            parsed = AdminCommandParser.ParseOptions(args, OptionSpecs);
        }
        catch (InvalidOperationException exception)
        {
            return UsageError(exception.Message);
        }

        var selector = ParseUserSelector(parsed.Options);
        if (!selector.Success)
        {
            return UsageError(selector.ErrorMessage);
        }

        if (parsed.Options.TryGetValue("set-priv", out var privilegeValue))
        {
            if (!TryParsePrivilege(privilegeValue, out var privilege))
            {
                return UsageError($"Invalid privilege. Supported values: {UserPrivilegeNames.SupportedValues}.");
            }

            return selector.CoreUserId.HasValue
                ? await SetUserPrivilegeByIdAsync(selector.CoreUserId.Value, privilege, cancellationToken)
                : await SetUserPrivilegeByPlatformAsync(selector.Platform!.Value, selector.PlatformUserId!, privilege, cancellationToken);
        }

        return selector.CoreUserId.HasValue
            ? await GetUserByIdAsync(selector.CoreUserId.Value, cancellationToken)
            : await GetUserByPlatformAsync(selector.Platform!.Value, selector.PlatformUserId!, cancellationToken);
    }

    private UserSelector ParseUserSelector(IReadOnlyDictionary<string, string> options)
    {
        var hasId = options.TryGetValue("id", out var idValue);
        var hasPlatform = options.TryGetValue("platform", out var platformValue);
        var hasUid = options.TryGetValue("uid", out var platformUserId);

        if (hasId && (hasPlatform || hasUid))
        {
            return UserSelector.Invalid("Options '-id' and '-p/-uid' are mutually exclusive.");
        }

        if (!hasId && !hasPlatform && !hasUid)
        {
            return UserSelector.Invalid("A user selector is required: use '-id' or '-p' with '-uid'.");
        }

        if (hasId)
        {
            return long.TryParse(idValue, out var coreUserId) && coreUserId > 0
                ? UserSelector.ById(coreUserId)
                : UserSelector.Invalid("Invalid core user id.");
        }

        if (!hasPlatform || !hasUid)
        {
            return UserSelector.Invalid("Options '-p' and '-uid' must be specified together.");
        }

        if (!TryParsePlatform(platformValue!, out var platform))
        {
            return UserSelector.Invalid("Invalid platform. Supported values: telegram, qq, qqofficial.");
        }

        if (string.IsNullOrWhiteSpace(platformUserId))
            return UserSelector.Invalid("Platform user id cannot be empty.");

        if (platform == BotPlatform.QqOfficial && !QqOfficialUserId.IsValid(platformUserId.Trim()))
        {
            return UserSelector.Invalid("Expected qqbot:<AppID>:user:<OpenID> or qqbot:<AppID>:guild-user:<ID>.");
        }

        return UserSelector.ByPlatform(platform, platformUserId.Trim());
    }

    private async Task<AdminCommandResult> GetUserByIdAsync(long coreUserId, CancellationToken cancellationToken)
    {
        var user = await dbContext.CoreUsers
            .AsNoTracking()
            .Include(item => item.PlatformProfiles)
            .FirstOrDefaultAsync(item => item.Id == coreUserId, cancellationToken);

        if (user is null)
        {
            return AdminCommandResult.Error($"Core user not found: id={coreUserId}.");
        }

        return AdminCommandResult.Ok(FormatUser(user));
    }

    private async Task<AdminCommandResult> GetUserByPlatformAsync(
        BotPlatform platform,
        string platformUserId,
        CancellationToken cancellationToken)
    {
        var profile = await dbContext.PlatformUserProfiles
            .Include(item => item.CoreUser!)
            .ThenInclude(user => user.PlatformProfiles)
            .FirstOrDefaultAsync(
                item => item.Platform == platform && item.Uid == platformUserId,
                cancellationToken);

        if (profile?.CoreUser is null)
        {
            return AdminCommandResult.Error($"User profile not found: platform={FormatPlatform(platform)}, uid={platformUserId}.");
        }

        return AdminCommandResult.Ok(FormatUser(profile.CoreUser));
    }

    private async Task<AdminCommandResult> SetUserPrivilegeByIdAsync(
        long coreUserId,
        UserPrivilege privilege,
        CancellationToken cancellationToken)
    {
        var user = await dbContext.CoreUsers
            .Include(item => item.PlatformProfiles)
            .FirstOrDefaultAsync(item => item.Id == coreUserId, cancellationToken);

        if (user is null)
        {
            return AdminCommandResult.Error($"Core user not found: id={coreUserId}.");
        }

        user.Privilege = privilege;
        user.UpdatedAt = timeProvider.GetUtcNow();
        await dbContext.SaveChangesAsync(cancellationToken);
        await CacheUserIdentitiesAsync(user, cancellationToken);

        return AdminCommandResult.Ok($"User privilege set: id={user.Id}, privilege={FormatPrivilege(privilege)}.");
    }

    private async Task<AdminCommandResult> SetUserPrivilegeByPlatformAsync(
        BotPlatform platform,
        string platformUserId,
        UserPrivilege privilege,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var profile = await dbContext.PlatformUserProfiles
            .Include(item => item.CoreUser!)
            .ThenInclude(user => user.PlatformProfiles)
            .FirstOrDefaultAsync(
                item => item.Platform == platform && item.Uid == platformUserId,
                cancellationToken);

        if (profile is null)
        {
            var user = new CoreUser
            {
                Privilege = privilege,
                CreatedAt = now,
                UpdatedAt = now
            };

            profile = new PlatformUserProfile
            {
                CoreUser = user,
                Platform = platform,
                Uid = platformUserId,
                CreatedAt = now,
                UpdatedAt = now
            };

            dbContext.CoreUsers.Add(user);
            dbContext.PlatformUserProfiles.Add(profile);
        }
        else if (profile.CoreUser is null)
        {
            profile.CoreUser = new CoreUser
            {
                Privilege = privilege,
                CreatedAt = now,
                UpdatedAt = now
            };
            profile.UpdatedAt = now;
            dbContext.CoreUsers.Add(profile.CoreUser);
        }
        else
        {
            profile.CoreUser.Privilege = privilege;
            profile.CoreUser.UpdatedAt = now;
            profile.UpdatedAt = now;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await CacheUserIdentitiesAsync(profile.CoreUser!, cancellationToken);

        return AdminCommandResult.Ok(
            $"User privilege set: id={profile.CoreUserId}, platform={FormatPlatform(platform)}, uid={platformUserId}, privilege={FormatPrivilege(privilege)}.");
    }

    private async Task CacheUserIdentitiesAsync(CoreUser user, CancellationToken cancellationToken)
    {
        foreach (var profile in user.PlatformProfiles)
        {
            await identityCache.SetAsync(
                profile.Platform,
                profile.Uid,
                new CachedIdentity(user.Id, user.Privilege),
                cancellationToken);
        }
    }

    private AdminCommandResult UsageError(string message)
    {
        return AdminCommandResult.Error($"{message}{Environment.NewLine}{Environment.NewLine}usage: {Definition.Usage}");
    }

    private static bool TryParsePlatform(string value, out BotPlatform platform)
    {
        platform = value.Trim().ToLowerInvariant() switch
        {
            "telegram" or "tg" => BotPlatform.Telegram,
            "qq" => BotPlatform.Qq,
            "qqofficial" or "qq-official" or "qqbot" => BotPlatform.QqOfficial,
            _ => BotPlatform.Unspecified
        };

        return platform is not BotPlatform.Unspecified;
    }

    private static bool TryParsePrivilege(string value, out UserPrivilege privilege)
    {
        return UserPrivilegeNames.TryParse(value, out privilege);
    }

    private static string FormatUser(CoreUser user)
    {
        var lines = new List<string>
        {
            $"CoreUserId: {user.Id}",
            $"Privilege: {FormatPrivilege(user.Privilege)}"
        };

        if (user.PlatformProfiles.Count > 0)
        {
            lines.Add("PlatformProfiles:");
            lines.AddRange(user.PlatformProfiles
                .OrderBy(profile => profile.Platform)
                .ThenBy(profile => profile.Uid, StringComparer.Ordinal)
                .Select(profile => $"  {FormatPlatform(profile.Platform)}:{profile.Uid}"));
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatPlatform(BotPlatform platform)
    {
        return platform switch
        {
            BotPlatform.Telegram => "telegram",
            BotPlatform.Qq => "qq",
            BotPlatform.QqOfficial => "qqofficial",
            _ => "unspecified"
        };
    }

    private static string FormatPrivilege(UserPrivilege privilege)
    {
        return UserPrivilegeNames.Format(privilege);
    }

    private sealed record UserSelector(
        bool Success,
        long? CoreUserId,
        BotPlatform? Platform,
        string? PlatformUserId,
        string ErrorMessage)
    {
        public static UserSelector ById(long coreUserId)
        {
            return new UserSelector(true, coreUserId, null, null, string.Empty);
        }

        public static UserSelector ByPlatform(BotPlatform platform, string platformUserId)
        {
            return new UserSelector(true, null, platform, platformUserId, string.Empty);
        }

        public static UserSelector Invalid(string errorMessage)
        {
            return new UserSelector(false, null, null, null, errorMessage);
        }
    }
}
