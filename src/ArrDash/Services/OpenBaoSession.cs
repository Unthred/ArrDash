using System.Net;
using VaultSharp;
using VaultSharp.Core;

namespace ArrDash.Services;

/// <summary>A client and the token lifetime the server gave it (known only after its first call).</summary>
internal sealed record OpenBaoLogin(IVaultClient Client, Func<int?> LeaseSeconds);

/// <summary>
/// Keeps one logged-in OpenBao client so that each operation does not log in again.
/// The token stays in memory only.
/// </summary>
internal sealed class OpenBaoSession(Func<OpenBaoLogin> connect, TimeProvider time)
{
    // Used when the server does not say how long the token lasts.
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(5);

    // After a failed login, so a sealed or unreachable server is not asked again on every call.
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private OpenBaoLogin? _login;
    private bool _loggedIn;
    private DateTimeOffset _expiresAt;
    private DateTimeOffset _retryAt;

    public async Task<T> RunAsync<T>(Func<IVaultClient, Task<T>> operation, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var reused = _login is not null && time.GetUtcNow() < _expiresAt;
            if (!reused)
                Connect();
            try
            {
                return await UseAsync(operation);
            }
            catch (VaultApiException ex) when (reused && ex.HttpStatusCode == HttpStatusCode.Forbidden)
            {
                // The token may have been revoked before it expired; a new login settles it.
                Connect();
                return await UseAsync(operation);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Connect()
    {
        _login = null;
        if (time.GetUtcNow() < _retryAt)
            throw new InvalidOperationException("OpenBao login failed recently; waiting before trying again.");
        _login = connect();
        _loggedIn = false;
        _expiresAt = time.GetUtcNow() + DefaultLifetime;
    }

    private async Task<T> UseAsync<T>(Func<IVaultClient, Task<T>> operation)
    {
        var login = _login!;
        var started = time.GetUtcNow();
        try
        {
            var result = await operation(login.Client);
            Remember(login, started);
            return result;
        }
        catch (VaultApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            Remember(login, started);
            throw;
        }
        catch when (!_loggedIn)
        {
            // A client whose first call failed may have cached the failed login.
            _login = null;
            _retryAt = time.GetUtcNow() + RetryDelay;
            throw;
        }
    }

    private void Remember(OpenBaoLogin login, DateTimeOffset started)
    {
        if (_loggedIn)
            return;
        _loggedIn = true;
        if (login.LeaseSeconds() is int seconds and > 0)
            _expiresAt = started + TimeSpan.FromSeconds(seconds * 0.8);
    }
}
