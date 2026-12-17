using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using GraamFlows.Api.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace GraamFlows.Tests.Unit.Api;

/// <summary>
///     Who can reach the API. A waterfall request's formulas run as C# in the API process, so the API
///     listens on loopback by default, will not listen elsewhere with no token unless told to by name,
///     asks for the token on every route but /health and /swagger when one is set, and lets browsers on
///     other origins call it only from the origins it is given (every origin in Development alone).
/// </summary>
public class ApiExposureTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Token = "test-token-not-a-secret";
    private readonly WebApplicationFactory<Program> _factory;

    public ApiExposureTests(WebApplicationFactory<Program> factory) => _factory = factory;

    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("localhost", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("10.0.0.5", false)]
    public void OnlyALoopbackAddressIsLocal(string address, bool loopback)
        => ApiExposure.IsLoopback(address).Should().Be(loopback);

    [Fact]
    public void TheApiListensOnLoopbackByDefault()
    {
        ApiExposure.BindAddress(Config()).Should().Be("127.0.0.1");
        var serve = () => ApiExposure.EnsureSafeToServe(Config());
        serve.Should().NotThrow();
    }

    [Fact]
    public void AnyOtherAddressWithNoTokenIsRefused()
    {
        var serve = () => ApiExposure.EnsureSafeToServe(Config((ApiExposure.BindAddressKey, "0.0.0.0")));
        serve.Should().Throw<InvalidOperationException>().WithMessage("*GRAAMFLOWS_API_TOKEN*");
    }

    [Fact]
    public void AnyOtherAddressIsServedWithATokenOrWhenUnauthenticatedIsAskedForByName()
    {
        var withToken = () => ApiExposure.EnsureSafeToServe(
            Config((ApiExposure.BindAddressKey, "0.0.0.0"), (ApiExposure.TokenKey, Token)));
        withToken.Should().NotThrow();

        var allowed = () => ApiExposure.EnsureSafeToServe(
            Config((ApiExposure.BindAddressKey, "0.0.0.0"), (ApiExposure.AllowUnauthenticatedKey, "true")));
        allowed.Should().NotThrow();
    }

    private HttpClient Client(string environment, params (string Key, string Value)[] settings)
        => _factory.WithWebHostBuilder(host =>
        {
            host.UseEnvironment(environment);
            foreach (var (key, value) in settings)
                host.UseSetting(key, value);
        }).CreateClient();

    private static HttpRequestMessage Pricing(string? bearer)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/pricing")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        if (bearer != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    [Fact]
    public async Task WithATokenSetARouteAnswers401WithoutIt()
    {
        var client = Client("Production", (ApiExposure.TokenKey, Token));

        (await client.SendAsync(Pricing(null))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.SendAsync(Pricing("wrong"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.SendAsync(Pricing(Token))).StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task HealthNeedsNoToken()
    {
        var client = Client("Production", (ApiExposure.TokenKey, Token));
        (await client.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task WithNoTokenSetNoRouteAsksForOne()
    {
        var client = Client("Production");
        (await client.SendAsync(Pricing(null))).StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
    }

    private static async Task<string?> AllowedOrigin(HttpClient client, string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Origin", origin);
        var response = await client.SendAsync(request);
        return response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values)
            ? values.Single()
            : null;
    }

    [Fact]
    public async Task OutsideDevelopmentNoOtherOriginIsAllowedByDefault()
        => (await AllowedOrigin(Client("Production"), "https://elsewhere.example")).Should().BeNull();

    [Fact]
    public async Task InDevelopmentEveryOriginIsAllowedByDefault()
        => (await AllowedOrigin(Client("Development"), "https://elsewhere.example")).Should().Be("*");

    [Fact]
    public async Task OnlyTheConfiguredOriginsAreAllowed()
    {
        var client = Client("Production",
            (ApiExposure.CorsOriginsKey, "https://app.graam.example, https://lab.graam.example"));

        (await AllowedOrigin(client, "https://lab.graam.example")).Should().Be("https://lab.graam.example");
        (await AllowedOrigin(client, "https://elsewhere.example")).Should().BeNull();
    }
}
