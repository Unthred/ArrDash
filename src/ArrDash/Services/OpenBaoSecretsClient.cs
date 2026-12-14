using System.Text.Json;
using VaultSharp;
using VaultSharp.V1.AuthMethods.AppRole;
using VaultSharp.V1.Commons;

namespace ArrDash.Services;

/// <summary>
/// Thin OpenBao (Vault-compatible) client for ArrDash media-service secrets via AppRole.
/// </summary>
public sealed class OpenBaoSecretsClient
{
    // The OPNsense sampler asks every few seconds; a rotated key is picked up when the router refuses the old one.
    private static readonly TimeSpan OpnsenseCacheFor = TimeSpan.FromMinutes(5);

    private readonly ILogger<OpenBaoSecretsClient> logger;
    private readonly Func<OpenBaoSettings?> _settings;
    private readonly TimeProvider _time;
    private readonly OpenBaoSession _session;
    private (OpnsenseCredentials Value, DateTimeOffset Until)? _opnsense;

    public OpenBaoSecretsClient(ILogger<OpenBaoSecretsClient> logger)
        : this(logger, SettingsFromEnvironment, TimeProvider.System)
    {
    }

    internal OpenBaoSecretsClient(ILogger<OpenBaoSecretsClient> logger, Func<OpenBaoSettings?> settings, TimeProvider time)
    {
        this.logger = logger;
        _settings = settings;
        _time = time;
        _session = new OpenBaoSession(Login, time);
    }

    public const string SecretPath = "arrdash/media-services";
    public const string MountPoint = "secret";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static bool IsConfigured => SettingsFromEnvironment() is not null;

    public async Task<ServiceSecretsFile?> ReadMediaServicesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Secret<SecretData> secret;
        try
        {
            secret = await ReadAsync(SecretPath, ct);
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            logger.LogWarning("OpenBao secret {Path} not found", $"{MountPoint}/{SecretPath}");
            return null;
        }

        if (secret.Data?.Data is null || secret.Data.Data.Count == 0)
            return new ServiceSecretsFile();

        var flat = secret.Data.Data.ToDictionary(
            kv => kv.Key,
            kv => kv.Value?.ToString());
        var json = JsonSerializer.Serialize(flat, JsonOptions);
        return JsonSerializer.Deserialize<ServiceSecretsFile>(json, JsonOptions) ?? new ServiceSecretsFile();
    }

    public async Task WriteMediaServicesAsync(ServiceSecretsFile secrets, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var json = JsonSerializer.Serialize(secrets, JsonOptions);
        var flat = JsonSerializer.Deserialize<Dictionary<string, string?>>(json, JsonOptions)
                   ?? new Dictionary<string, string?>();

        // KV v2 replaces the entire secret on write — omit null/empty so we don't store blanks.
        var data = flat
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => (object)kv.Value!);

        await WriteAsync(SecretPath, data, ct);
        logger.LogInformation("Wrote {Count} fields to OpenBao {Path}", data.Count, $"{MountPoint}/{SecretPath}");
    }

    public const string WebhookTokenPath = "arrdash/webhook-token";
    public const string OpnsensePath = "arrdash/opnsense";

    public async Task<OpnsenseCredentials?> ReadOpnsenseAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var environment = new OpnsenseCredentials(
            Environment.GetEnvironmentVariable("ARRDASH_OPNSENSE_URL"),
            Environment.GetEnvironmentVariable("ARRDASH_OPNSENSE_API_KEY"),
            Environment.GetEnvironmentVariable("ARRDASH_OPNSENSE_API_SECRET"),
            Environment.GetEnvironmentVariable("ARRDASH_OPNSENSE_WAN_INTERFACE") ?? "wan",
            Environment.GetEnvironmentVariable("ARRDASH_OPNSENSE_CONNECT_ADDRESS"));
        if (environment.IsComplete)
            return environment;

        if (_settings() is null)
            return null;
        if (_opnsense is { } cached && _time.GetUtcNow() < cached.Until)
            return cached.Value;
        try
        {
            var secret = await ReadAsync(OpnsensePath, ct);
            var data = secret.Data?.Data;
            if (data is null) return null;
            data.TryGetValue("url", out var url);
            data.TryGetValue("apiKey", out var apiKey);
            data.TryGetValue("apiSecret", out var apiSecret);
            data.TryGetValue("wanInterface", out var wanInterface);
            data.TryGetValue("connectAddress", out var connectAddress);
            var credentials = new OpnsenseCredentials(url?.ToString(), apiKey?.ToString(), apiSecret?.ToString(), wanInterface?.ToString() ?? "pppoe0", connectAddress?.ToString());
            if (credentials.IsComplete)
                _opnsense = (credentials, _time.GetUtcNow() + OpnsenseCacheFor);
            return credentials;
        }
        catch (Exception ex) when (IsNotFound(ex)) { return null; }
    }

    /// <summary>Drops the cached OPNsense credentials, for when the router refuses them.</summary>
    public void ForgetOpnsense() => _opnsense = null;

    public async Task<string?> ReadWebhookTokenAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var secret = await ReadAsync(WebhookTokenPath, ct);
            if (secret.Data?.Data is null)
                return null;
            if (secret.Data.Data.TryGetValue("token", out var tokenObj))
                return tokenObj?.ToString()?.Trim();
            return null;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    public async Task WriteWebhookTokenAsync(string token, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Webhook token is required.", nameof(token));

        await WriteAsync(WebhookTokenPath, new Dictionary<string, object> { ["token"] = token.Trim() }, ct);
        logger.LogInformation("Wrote webhook token to OpenBao {Path}", $"{MountPoint}/{WebhookTokenPath}");
    }

    private Task<Secret<SecretData>> ReadAsync(string path, CancellationToken ct) =>
        _session.RunAsync(client => client.V1.Secrets.KeyValue.V2.ReadSecretAsync(path: path, mountPoint: MountPoint), ct);

    private Task WriteAsync(string path, Dictionary<string, object> data, CancellationToken ct) =>
        _session.RunAsync(client => client.V1.Secrets.KeyValue.V2.WriteSecretAsync(path: path, data: data, mountPoint: MountPoint), ct);

    private OpenBaoLogin Login()
    {
        var settings = _settings()
                       ?? throw new InvalidOperationException("OPENBAO_ADDR, OPENBAO_ROLE_ID and OPENBAO_SECRET_ID must be set");
        var auth = new AppRoleAuthMethodInfo(settings.RoleId, settings.SecretId);
        var client = new VaultClient(new VaultClientSettings(settings.Address.TrimEnd('/'), auth));
        return new OpenBaoLogin(client, () => auth.ReturnedLoginAuthInfo?.LeaseDurationSeconds);
    }

    private static OpenBaoSettings? SettingsFromEnvironment()
    {
        var address = Environment.GetEnvironmentVariable("OPENBAO_ADDR")?.Trim();
        var roleId = Environment.GetEnvironmentVariable("OPENBAO_ROLE_ID")?.Trim();
        var secretId = Environment.GetEnvironmentVariable("OPENBAO_SECRET_ID")?.Trim();
        return string.IsNullOrEmpty(address) || string.IsNullOrEmpty(roleId) || string.IsNullOrEmpty(secretId)
            ? null
            : new OpenBaoSettings(address, roleId, secretId);
    }

    private static bool IsNotFound(Exception ex)
    {
        var msg = ex.Message ?? "";
        return msg.Contains("404", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("not found", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed record OpenBaoSettings(string Address, string RoleId, string SecretId);

public sealed record OpnsenseCredentials(string? Url, string? ApiKey, string? ApiSecret, string WanInterface, string? ConnectAddress)
{
    public bool IsComplete => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(ApiSecret);
}
