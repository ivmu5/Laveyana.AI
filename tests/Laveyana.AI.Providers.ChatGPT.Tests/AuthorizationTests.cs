using System.Net;
using System.Security.Cryptography;
using System.Text;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Providers.ChatGPT;

internal static class AuthorizationTests
{
    private static readonly Uri Callback = new("http://127.0.0.1:1455/auth/callback");

    public static async Task PkceAsync()
    {
        var attempt = Create();
        var query = Parse(attempt.AuthorizationUri.Query);
        var other = Parse(Create().AuthorizationUri.Query);
        Assert(query["state"] != other["state"] && query["nonce"] != other["nonce"] &&
            query["code_challenge"] != other["code_challenge"], "Fresh authorization entropy");
        Assert(query["client_id"] == "oaiapp_fixture" && query["ext_agent_host_id"] == "local-host" &&
            query["redirect_uri"] == Callback.AbsoluteUri && query["code_challenge_method"] == "S256" &&
            query["nonce"] == attempt.Nonce && query["scope"].Contains("chatgpt.tokens.use.direct"),
            "Issued client, exact callback, nonce and plan permission");
        using var request = attempt.CreateCodeExchange(Result(query["state"]));
        Assert(request.Method == HttpMethod.Post &&
            request.RequestUri!.AbsoluteUri == "https://auth.openai.com/api/accounts/oauth/token",
            "Documented token endpoint");
        var form = Parse(await request.Content!.ReadAsStringAsync());
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"])))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert(challenge == query["code_challenge"] && form["redirect_uri"] == query["redirect_uri"] &&
            form["code"] == "fixture" && form["grant_type"] == "authorization_code" &&
            form["client_id"] == query["client_id"] && !form.ContainsKey("client_secret"),
            "Exact PKCE exchange and issued client");
        Reject(() => attempt.CreateCodeExchange(Result(query["state"])));
    }

    public static Task NegativeAsync()
    {
        var attempt = Create();
        var state = Parse(attempt.AuthorizationUri.Query)["state"];
        Reject(() => attempt.CreateCodeExchange(Result("incorrect")));
        Reject(() => attempt.CreateCodeExchange(new Uri("http://127.0.0.1:1456/auth/callback?state=" + state + "&code=fixture")));
        Reject(() => attempt.CreateCodeExchange(Result(state, "&state=duplicate")));
        Reject(() => attempt.CreateCodeExchange(Result(state, "&client_id=other")));
        Reject(() => attempt.CreateCodeExchange(Result(state))); // consumed after matching state
        var denied = Create();
        var deniedState = Parse(denied.AuthorizationUri.Query)["state"];
        Reject(() => denied.CreateCodeExchange(new Uri(Callback + "?error=access_denied&state=" + deniedState)),
            AiErrorCode.AuthorizationDenied);
        Reject(() => denied.CreateCodeExchange(Result(deniedState)));
        var clock = new TestClock();
        var expired = new ChatGptPlanAuthorizationAttempt("oaiapp_fixture", "local-host", Callback, clock);
        clock.Now += TimeSpan.FromMinutes(11);
        Reject(() => expired.CreateCodeExchange(Result(Parse(expired.AuthorizationUri.Query)["state"])));
        try
        {
            _ = new ChatGptPlanAuthorizationAttempt("dynamic_agent_client", "local-host", Callback);
            throw new InvalidOperationException("Unissued client must be refused");
        }
        catch (ArgumentException) { }
        return Task.CompletedTask;
    }

    private static ChatGptPlanAuthorizationAttempt Create() =>
        new("oaiapp_fixture", "local-host", Callback);
    private static Uri Result(string state, string suffix = "") =>
        new(Callback + "?code=fixture&state=" + state + suffix);
    private static Dictionary<string, string> Parse(string value) =>
        value.TrimStart('?').Split('&').Select(item => item.Split('=', 2))
            .ToDictionary(pair => WebUtility.UrlDecode(pair[0])!, pair => WebUtility.UrlDecode(pair[1])!);
    private static void Reject(Func<HttpRequestMessage> action, AiErrorCode expected = AiErrorCode.AuthenticationRequired)
    {
        try { using var request = action(); }
        catch (AiException exception) when (exception.Code == expected) { return; }
        throw new InvalidOperationException("Invalid authorization attempt was accepted.");
    }
    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
