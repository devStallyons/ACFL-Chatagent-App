using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;
using Microsoft.Data.Sqlite;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>One row of the table <c>tenant</c> (E02 §6.1). A class, so that nothing prints its hashes or ciphertext.</summary>
internal sealed class TenantRow
{
    public const string Columns =
        "tenant_id, identifier, display_name, status, status_reason, sql_host, sql_port, sql_database, sql_username, "
        + "sql_password_enc, sql_encrypt_mode, sql_host_name_in_certificate, secret_hash_current, secret_hash_previous, "
        + "previous_valid_until, secret_set_at, last_test_at, last_test_result, created_at, updated_at, created_by, "
        + "updated_by, deleted_at, row_version, settings_json, sql_trust_server_certificate";

    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public required Guid TenantId { get; init; }

    public required string Identifier { get; init; }

    public required string DisplayName { get; set; }

    public required TenantStatus Status { get; set; }

    public string? StatusReason { get; set; }

    public required string Host { get; set; }

    public required int Port { get; set; }

    public required string Database { get; set; }

    public required string Username { get; set; }

    public byte[]? EncryptedPassword { get; set; }

    public required SqlEncryptMode Encrypt { get; set; }

    public string? HostNameInCertificate { get; set; }

    public bool TrustServerCertificate { get; set; }

    public string? SecretHashCurrent { get; set; }

    public string? SecretHashPrevious { get; set; }

    public DateTimeOffset? PreviousValidUntil { get; set; }

    public DateTimeOffset? SecretSetAt { get; set; }

    public ConnectionTestReport? LastTest { get; set; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; set; }

    public required string CreatedBy { get; init; }

    public required string UpdatedBy { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }

    public long RowVersion { get; set; } = 1;

    /// <summary>Only the settings that differ from the defaults, as JSON with the keys of E02 §6.2.</summary>
    public string SettingsJson { get; private set; } = "{}";

    public TenantSettings Settings
    {
        get
        {
            var settings = JsonNode.Parse(SettingsJson);
            return WithRolePolicy(TenantSettings.Default with
            {
                Budget = settings?["budget"]?["monthlyUsd"]?.GetValue<decimal>() is { } budget ? new(budget) : TenantSettings.Default.Budget,
                EvalSnapshotId = settings?["evalSnapshotId"]?.GetValue<string>(),
                Delivery = DeliveryOf(settings),
                RateLimits = RateLimitsOf(settings?["rateLimits"]),
                Schedule = settings?["schedule"]?["morningTime"] is JsonValue morning && morning.GetValueKind() == JsonValueKind.String
                    && TimeOnly.TryParseExact(morning.GetValue<string>(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                    ? new(time) : TenantSettings.Default.Schedule,
                Language = settings?["language"]?["reply"] is JsonValue reply && reply.GetValueKind() == JsonValueKind.String && reply.GetValue<string>() == "en"
                    ? new("en") : TenantSettings.Default.Language,
                ShowSqlToRoles = settings?["showSqlToRoles"] is JsonArray shown
                    ? [.. shown.Where(role => role?.GetValueKind() == JsonValueKind.String).Select(role => role!.GetValue<string>()).Where(PortalRoles.IsKnown).Distinct(StringComparer.Ordinal)]
                    : TenantSettings.Default.ShowSqlToRoles,
                VoiceEnabled = settings?["voiceEnabled"]?.GetValueKind() != System.Text.Json.JsonValueKind.False, // only an explicit false turns it off
                AdminAllowList = settings?["rolePolicy"]?["adminAllowList"] is JsonArray admins
                    ? [.. admins.Where(code => code?.GetValueKind() == JsonValueKind.String).Select(code => code!.GetValue<string>()).Distinct(StringComparer.Ordinal)]
                    : [],
            }, settings);
        }
    }

    /// <summary>
    /// The role policy (E14 §3.11) and the Tier 3 switch of E02 §6.2: <c>tier3.roles</c> follows from the tiers of the
    /// policy. A stored row that the rules of today refuse is read as the default of its role.
    /// </summary>
    private static TenantSettings WithRolePolicy(TenantSettings settings, JsonNode? json)
    {
        var tier3Enabled = json?["tier3"]?["enabled"]?.GetValueKind() != JsonValueKind.False; // only an explicit false turns it off
        var overrides = new Dictionary<string, RoleGrant>(StringComparer.Ordinal);
        if (json?["rolePolicy"]?["roles"] is JsonObject roles)
        {
            foreach (var (role, value) in roles)
            {
                if (GrantOf(value) is { } grant
                    && RolePolicyRules.Check(role, new RolePolicyChange { Tiers = grant.Tiers, PiiUnmasked = grant.PiiUnmasked, Catalogue = grant.Catalogue }, RolePolicy.Default).Count == 0)
                {
                    overrides[role] = grant;
                }
            }
        }

        var policy = new RolePolicy(overrides, tier3Enabled);
        // tier3.roles holds the roles granted Tier 3, whether the switch is on or not; ToolRegistry checks both.
        return settings with { RolePolicy = policy, Tier3 = new(tier3Enabled, new RolePolicy(overrides, tier3Enabled: true).Tier3Roles) };
    }

    private static RoleGrant? GrantOf(JsonNode? value)
    {
        try
        {
            if (value?["tiers"] is not JsonArray tiers || value["piiUnmasked"]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            var catalogue = value["catalogueVisibility"] switch
            {
                JsonArray tags => CatalogueVisibility.Of([.. tags.Select(tag => tag!.GetValue<string>())]),
                JsonValue all when all.GetValueKind() == JsonValueKind.String && all.GetValue<string>() == "all" => CatalogueVisibility.All,
                _ => null,
            };
            return catalogue is null ? null : new([.. tiers.Select(tier => tier!.GetValue<int>()).Order()], value["piiUnmasked"]!.GetValue<bool>(), catalogue);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or NullReferenceException)
        {
            return null;
        }
    }

    /// <summary>A value out of its range of E02 §6.2 is read as the default, as a stored role is.</summary>
    private static RateLimitSettings RateLimitsOf(JsonNode? limits)
    {
        var standard = TenantSettings.Default.RateLimits;
        return new(
            Whole(limits?["tenantRunsPerMinute"], 1, 600) ?? standard.TenantRunsPerMinute,
            Whole(limits?["tenantConcurrentRuns"], 1, 50) ?? standard.TenantConcurrentRuns,
            Whole(limits?["userRunsPerMinute"], 1, 120) ?? standard.UserRunsPerMinute,
            Whole(limits?["userConcurrentRuns"], 1, 10) ?? standard.UserConcurrentRuns);

        static int? Whole(JsonNode? value, int min, int max) =>
            value is JsonValue number && number.GetValueKind() == JsonValueKind.Number && number.TryGetValue<int>(out var whole) && whole >= min && whole <= max
                ? whole : null;
    }

    /// <summary>
    /// Stores a setting of <c>tenant update --setting</c>, or removes it for the default (E02 §6.2). <c>tier3.roles</c>
    /// changes the Tier 3 of the role policy, which it follows from; the other keys are their path in the JSON.
    /// </summary>
    public void Apply(TenantSettingChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        switch (change.Key)
        {
            case TenantSettingKeys.Tier3Roles:
                SetTier3Roles(change.Value is JsonArray roles ? [.. roles.Select(role => role!.GetValue<string>())] : RolePolicy.Tier3Capable);
                return;
            case TenantSettingKeys.DeliveryChannels when change.Value is JsonArray channels:
                SetDelivery([.. channels.Select(channel => channel!.GetValue<string>())], null, null);
                return;
            case TenantSettingKeys.DeliveryChannels:
                Change(settings => settings.Remove("channels"));
                return;
        }

        var path = change.Key.Split('.');
        Change(settings =>
        {
            var parent = settings;
            foreach (var name in path[..^1])
            {
                parent = parent[name] as JsonObject ?? (JsonObject)(parent[name] = new JsonObject());
            }

            parent.Remove(path[^1]);
            if (change.Value is not null)
            {
                parent[path[^1]] = change.Value.DeepClone();
            }
        });
    }

    /// <summary>Gives the roles Tier 3 and takes it from the other ones that could have it; a row equal to its default is removed.</summary>
    private void SetTier3Roles(IReadOnlyList<string> roles)
    {
        var overrides = Settings.RolePolicy.Overrides;
        foreach (var role in RolePolicy.Tier3Capable)
        {
            var grant = overrides.TryGetValue(role, out var stored) ? stored : RolePolicy.DefaultOf(role);
            IReadOnlyList<int> tiers = roles.Contains(role, StringComparer.Ordinal)
                ? [.. grant.Tiers.Append(3).Distinct().Order()]
                : [.. grant.Tiers.Where(tier => tier != 3)];
            var changed = new RoleGrant(tiers, grant.PiiUnmasked, grant.Catalogue);
            SetRoleGrant(role, changed.Equals(RolePolicy.DefaultOf(role)) ? null : changed);
        }
    }

    private void Change(Action<JsonObject> change)
    {
        var settings = JsonNode.Parse(SettingsJson)!.AsObject(); // keeps the keys this version does not know
        change(settings);
        SettingsJson = settings.ToJsonString();
    }

    /// <summary>Stores the grant of a role, or removes it with null; keeps the ADMIN allow-list and the other roles.</summary>
    public void SetRoleGrant(string role, RoleGrant? grant)
    {
        var settings = JsonNode.Parse(SettingsJson)!.AsObject();
        var policy = settings["rolePolicy"] as JsonObject ?? (JsonObject)(settings["rolePolicy"] = new JsonObject());
        var roles = policy["roles"] as JsonObject ?? (JsonObject)(policy["roles"] = new JsonObject());
        if (grant is null)
        {
            roles.Remove(role);
        }
        else
        {
            roles[role] = new JsonObject
            {
                ["tiers"] = new JsonArray([.. grant.Tiers.Select(tier => (JsonNode)tier)]),
                ["piiUnmasked"] = grant.PiiUnmasked,
                ["catalogueVisibility"] = grant.Catalogue.Tags is { } tags ? new JsonArray([.. tags.Select(tag => (JsonNode)tag)]) : "all",
            };
        }

        SettingsJson = settings.ToJsonString();
    }

    /// <summary>Stores the user codes that may be ADMIN (DR-0234); keeps the other keys of the role policy.</summary>
    public void SetAdminAllowList(IReadOnlyList<string> codes)
    {
        var settings = JsonNode.Parse(SettingsJson)!.AsObject();
        var policy = settings["rolePolicy"] as JsonObject ?? (JsonObject)(settings["rolePolicy"] = new JsonObject());
        policy["adminAllowList"] = new JsonArray([.. codes.Select(code => (JsonNode)code)]);
        SettingsJson = settings.ToJsonString();
    }

    /// <summary>Sets the delivery keys of E10 that are given; keeps the others.</summary>
    public void SetDelivery(IReadOnlyList<string>? channels, string? whatsAppMode, bool? whatsAppAllowPii)
    {
        var settings = JsonNode.Parse(SettingsJson)!.AsObject();
        if (channels is not null)
        {
            settings["channels"] = new JsonArray([.. channels.Select(channel => (JsonNode)channel)]);
        }

        if (whatsAppMode is not null)
        {
            settings["whatsappMode"] = whatsAppMode;
        }

        if (whatsAppAllowPii is { } allowPii)
        {
            settings["whatsappAllowPii"] = allowPii;
        }

        SettingsJson = settings.ToJsonString();
    }

    public void SetMonthlyBudget(decimal usd)
    {
        var settings = JsonNode.Parse(SettingsJson)!.AsObject(); // keeps the keys this version does not know
        (settings["budget"] as JsonObject ?? (JsonObject)(settings["budget"] = new JsonObject()))["monthlyUsd"] = usd;
        SettingsJson = settings.ToJsonString();
    }

    public void SetEvalSnapshot(string? id)
    {
        var settings = JsonNode.Parse(SettingsJson)!.AsObject();
        settings.Remove("evalSnapshotId");
        if (id is not null)
        {
            settings["evalSnapshotId"] = id;
        }

        SettingsJson = settings.ToJsonString();
    }

    /// <summary>Unknown channels and modes fall back to the defaults, so a typo turns a channel off rather than on.</summary>
    private static DeliverySettings DeliveryOf(JsonNode? settings)
    {
        IReadOnlyList<string> channels = settings?["channels"] is JsonArray list
            ? [.. list.Select(item => item?.GetValueKind() == System.Text.Json.JsonValueKind.String ? item.GetValue<string>() : null)
                .Where(Core.Delivery.Channels.IsKnown).Distinct(StringComparer.Ordinal).Cast<string>()]
            : TenantSettings.Default.Delivery.Channels;
        return new(channels)
        {
            WhatsAppMode = settings?["whatsappMode"]?.GetValueKind() == System.Text.Json.JsonValueKind.String && settings["whatsappMode"]!.GetValue<string>() == "link" ? "link" : "document",
            WhatsAppAllowPii = settings?["whatsappAllowPii"]?.GetValueKind() == System.Text.Json.JsonValueKind.True,
        };
    }

    /// <summary>How to connect; null without a stored password.</summary>
    public TenantDbTarget? Target => EncryptedPassword is null ? null : new()
    {
        Host = Host,
        Port = Port,
        Database = Database,
        Username = Username,
        EncryptedPassword = EncryptedPassword,
        Encrypt = Encrypt,
        HostNameInCertificate = HostNameInCertificate,
        TrustServerCertificate = TrustServerCertificate,
    };

    public TenantEntry ToEntry(long generation)
    {
        var deleted = Status == TenantStatus.Deleted;
        return new()
        {
            TenantId = TenantId,
            Identifier = Identifier,
            DisplayName = DisplayName,
            Status = Status,
            RegistryGeneration = generation,
            Settings = Settings,
            CurrentSecret = deleted ? null : SecretHasher.Parse(SecretHashCurrent),
            PreviousSecret = deleted ? null : SecretHasher.Parse(SecretHashPrevious),
            PreviousValidUntil = deleted ? null : PreviousValidUntil,
            Database = deleted ? null : Target,
        };
    }

    /// <summary>Reads the columns of <see cref="Columns"/>, in that order.</summary>
    public static TenantRow Read(SqliteDataReader reader) => new()
    {
        TenantId = Guid.Parse(reader.GetString(0)),
        Identifier = reader.GetString(1),
        DisplayName = reader.GetString(2),
        Status = Enum.Parse<TenantStatus>(reader.GetString(3)),
        StatusReason = Text(reader, 4),
        Host = reader.GetString(5),
        Port = reader.GetInt32(6),
        Database = reader.GetString(7),
        Username = reader.GetString(8),
        EncryptedPassword = reader.IsDBNull(9) ? null : reader.GetFieldValue<byte[]>(9),
        Encrypt = Enum.Parse<SqlEncryptMode>(reader.GetString(10)),
        HostNameInCertificate = Text(reader, 11),
        SecretHashCurrent = Text(reader, 12),
        SecretHashPrevious = Text(reader, 13),
        PreviousValidUntil = Time(reader, 14),
        SecretSetAt = Time(reader, 15),
        LastTest = Text(reader, 17) is { } json
            ? JsonSerializer.Deserialize<ConnectionTestReport>(json, Json)! with { AtUtc = Time(reader, 16) }
            : null,
        CreatedAt = Time(reader, 18)!.Value,
        UpdatedAt = Time(reader, 19)!.Value,
        CreatedBy = reader.GetString(20),
        UpdatedBy = reader.GetString(21),
        DeletedAt = Time(reader, 22),
        RowVersion = reader.GetInt64(23),
        SettingsJson = reader.GetString(24),
        TrustServerCertificate = reader.GetInt64(25) == 1,
    };

    /// <summary>Adds a parameter named like the column for each of <see cref="Columns"/>.</summary>
    public void Bind(SqliteCommand command)
    {
        object?[] values =
        [
            TenantId.ToString("D"), Identifier, DisplayName, Status.ToString(), StatusReason, Host, Port, Database, Username,
            EncryptedPassword, Encrypt.ToString(), HostNameInCertificate, SecretHashCurrent, SecretHashPrevious,
            Format(PreviousValidUntil), Format(SecretSetAt), Format(LastTest?.AtUtc),
            LastTest is null ? null : JsonSerializer.Serialize(LastTest with { AtUtc = null }, Json),
            Format(CreatedAt), Format(UpdatedAt), CreatedBy, UpdatedBy, Format(DeletedAt), RowVersion,
            SettingsJson, TrustServerCertificate ? 1 : 0,
        ];
        foreach (var (column, value) in Columns.Split(", ").Zip(values))
        {
            command.Parameters.AddWithValue("@" + column, value ?? DBNull.Value);
        }
    }

    public static string Format(DateTimeOffset time) => time.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    private static string? Format(DateTimeOffset? time) => time is { } value ? Format(value) : null;

    private static string? Text(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    private static DateTimeOffset? Time(SqliteDataReader reader, int column) => Text(reader, column) is { } text
        ? DateTimeOffset.ParseExact(text, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
        : null;
}
