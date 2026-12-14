using System.Net;
using System.Net.Sockets;
using System.Text;
using ArrDash.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArrDash.Tests.Services;

/// <summary>Runs the real client library against a small stand-in for OpenBao.</summary>
public sealed class OpenBaoSecretsClientTests : IDisposable
{
    private readonly FakeOpenBao _server = new();
    private readonly Clock _clock = new();
    private readonly OpenBaoSecretsClient _client;

    public OpenBaoSecretsClientTests() =>
        _client = new OpenBaoSecretsClient(
            NullLogger<OpenBaoSecretsClient>.Instance,
            () => new OpenBaoSettings(_server.Address, "role", "secret"),
            _clock);

    public void Dispose() => _server.Dispose();

    [Fact]
    public async Task Repeated_reads_share_one_login_and_one_secret_read()
    {
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal("key", (await _client.ReadOpnsenseAsync())!.ApiKey);
            _clock.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Equal((1, 1), (_server.Logins, _server.Reads));
    }

    [Fact]
    public async Task The_secret_is_read_again_after_five_minutes_without_a_new_login()
    {
        await _client.ReadOpnsenseAsync();
        _clock.Advance(TimeSpan.FromMinutes(6));
        await _client.ReadOpnsenseAsync();

        Assert.Equal((1, 2), (_server.Logins, _server.Reads));
    }

    [Fact]
    public async Task A_refused_key_is_read_again_at_once()
    {
        await _client.ReadOpnsenseAsync();
        _client.ForgetOpnsense();
        await _client.ReadOpnsenseAsync();

        Assert.Equal((1, 2), (_server.Logins, _server.Reads));
    }

    [Fact]
    public async Task A_new_login_happens_before_the_token_expires()
    {
        _server.LeaseSeconds = 1200;
        await _client.ReadWebhookTokenAsync();
        _clock.Advance(TimeSpan.FromSeconds(950));
        await _client.ReadWebhookTokenAsync();
        Assert.Equal(1, _server.Logins);

        _clock.Advance(TimeSpan.FromSeconds(20));
        await _client.ReadWebhookTokenAsync();
        Assert.Equal(2, _server.Logins);
    }

    [Fact]
    public async Task A_revoked_token_is_replaced_and_the_read_succeeds()
    {
        await _client.ReadWebhookTokenAsync();
        _server.RevokeTokens();
        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal("hook", await _client.ReadWebhookTokenAsync());
        Assert.Equal(2, _server.Logins);
    }

    [Fact]
    public async Task A_sealed_server_is_not_asked_to_log_in_on_every_call_and_recovers()
    {
        _server.Sealed = true;
        await Assert.ThrowsAnyAsync<Exception>(() => _client.ReadWebhookTokenAsync());
        _clock.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<Exception>(() => _client.ReadWebhookTokenAsync());
        Assert.Equal(1, _server.Logins);

        _server.Sealed = false;
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal("hook", await _client.ReadWebhookTokenAsync());
    }

    [Fact]
    public async Task A_denied_path_neither_blocks_other_secrets_nor_logs_in_again()
    {
        _server.Denied = "opnsense";
        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => _client.ReadOpnsenseAsync());
            Assert.Equal("hook", await _client.ReadWebhookTokenAsync());
            _clock.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(1, _server.Logins);
    }

    [Fact]
    public async Task A_login_answered_with_not_found_recovers_after_the_retry_delay()
    {
        _server.LoginStatus = 404;
        await Record.ExceptionAsync(() => _client.ReadWebhookTokenAsync());
        _server.LoginStatus = 200;
        _clock.Advance(TimeSpan.FromSeconds(31));

        Assert.Equal("hook", await _client.ReadWebhookTokenAsync());
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeOpenBao : IDisposable
    {
        private readonly HttpListener _listener = new();
        private int _generation;

        public FakeOpenBao()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Address = $"http://localhost:{port}";
            _listener.Prefixes.Add(Address + "/");
            _listener.Start();
            _ = ServeAsync();
        }

        public string Address { get; }
        public int LeaseSeconds { get; set; } = 3600;
        public bool Sealed { get; set; }
        public int LoginStatus { get; set; } = 200;
        public string? Denied { get; set; }
        public int Logins { get; private set; }
        public int Reads { get; private set; }
        public void RevokeTokens() => _generation++;
        public void Dispose() => _listener.Close();

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                var (status, body) = Answer(context.Request);
                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }

        private (int, string) Answer(HttpListenerRequest request)
        {
            var path = request.Url!.AbsolutePath;
            if (path.EndsWith("/auth/approle/login", StringComparison.Ordinal))
            {
                Logins++;
                if (LoginStatus != 200)
                    return (LoginStatus, """{"errors":[]}""");
                return Sealed
                    ? (503, """{"errors":["Vault is sealed"]}""")
                    : (200, $$$"""{"auth":{"client_token":"t{{{_generation}}}","lease_duration":{{{LeaseSeconds}}}}}""");
            }

            var token = request.Headers["X-Vault-Token"] ?? request.Headers["Authorization"]?.Replace("Bearer ", "");
            if (token != $"t{_generation}" || (Denied is not null && path.EndsWith(Denied, StringComparison.Ordinal)))
                return (403, """{"errors":["permission denied"]}""");
            Reads++;
            var data = path.EndsWith("opnsense", StringComparison.Ordinal)
                ? """{"url":"https://router.test","apiKey":"key","apiSecret":"value"}"""
                : """{"token":"hook"}""";
            return (200, "{\"data\":{\"data\":" + data + ",\"metadata\":{\"version\":1}}}");
        }
    }
}
