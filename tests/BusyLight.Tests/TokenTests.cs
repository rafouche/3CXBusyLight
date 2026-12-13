using System.Net;
using System.Text;
using BusyLight.Core.Pbx;

namespace BusyLight.Tests;

public class TokenTests
{
    private static string Jwt(DateTimeOffset expires)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("""{"alg":"ES256","typ":"JWT"}""")}.{B64($$"""{"client_id":"busylight105","exp":{{expires.ToUnixTimeSeconds()}}}""")}.c2ln";
    }

    [Fact]
    public async Task Requests_a_token_with_client_credentials_and_sends_it_as_bearer()
    {
        var pbx = new FakePbx();
        var (client, _) = pbx.CreateClient();
        await client.GetProfileNameAsync(CancellationToken.None);

        Assert.Equal("POST /connect/token", pbx.Requests[0]);
        Assert.Contains("client_id=busylight105", pbx.LastTokenForm);
        Assert.Contains("client_secret=api-key-value", pbx.LastTokenForm);
        Assert.Contains("grant_type=client_credentials", pbx.LastTokenForm);
        Assert.Equal("token-1", pbx.BearerTokens.Single());
    }

    [Fact]
    public async Task Token_is_reused_until_shortly_before_expiry_then_refreshed()
    {
        var now = new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
        var pbx = new FakePbx();
        var (client, _) = pbx.CreateClient(clock: () => now);

        await client.GetCallActivityAsync(CancellationToken.None);
        now = now.AddMinutes(30);
        await client.GetCallActivityAsync(CancellationToken.None);
        Assert.Equal(1, pbx.TokenRequests);

        // expires_in 60 means 60 minutes on 3CX; at 59 minutes we are inside the renewal margin.
        now = now.AddMinutes(29);
        pbx.TokenJson = Payloads.Token("token-2");
        await client.GetCallActivityAsync(CancellationToken.None);
        Assert.Equal(2, pbx.TokenRequests);
        Assert.Equal("token-2", pbx.BearerTokens.Last());
    }

    [Fact]
    public async Task A_401_triggers_one_token_refresh_and_a_retry()
    {
        var pbx = new FakePbx();
        var (client, _) = pbx.CreateClient();
        await client.GetCallActivityAsync(CancellationToken.None);

        // PBX restarted / token revoked: the old token is now refused.
        pbx.RejectToken = "token-1";
        pbx.TokenJson = Payloads.Token("token-2");
        var activity = await client.GetCallActivityAsync(CancellationToken.None);

        Assert.Equal(CallActivity.None, activity);
        Assert.Equal(2, pbx.TokenRequests);
    }

    [Fact]
    public async Task Bad_credentials_give_a_clear_error()
    {
        var pbx = new FakePbx { TokenStatus = HttpStatusCode.BadRequest, TokenJson = """{"error":"invalid_client"}""" };
        var (client, _) = pbx.CreateClient();
        var ex = await Assert.ThrowsAsync<PbxApiException>(() => client.GetProfileNameAsync(CancellationToken.None));
        Assert.Contains("Client ID and API key", ex.Message);
    }

    [Fact]
    public void Expiry_prefers_the_JWT_exp_claim()
    {
        var now = new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
        var expires = now.AddMinutes(45);
        Assert.Equal(expires, TokenProvider.ResolveExpiry(Jwt(expires), 60, now));
    }

    [Theory]
    [InlineData(60, 3600)]   // some builds: minutes
    [InlineData(3600, 3600)] // documented: seconds
    public void Expiry_without_JWT_handles_minutes_and_seconds(double expiresIn, double expectedSeconds)
    {
        var now = new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(now.AddSeconds(expectedSeconds), TokenProvider.ResolveExpiry("opaque-token", expiresIn, now));
    }
}
