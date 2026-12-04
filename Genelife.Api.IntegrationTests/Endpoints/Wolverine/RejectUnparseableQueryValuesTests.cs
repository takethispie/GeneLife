using System.Net;
using System.Net.Http.Headers;
using Genelife.Api.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

/// <summary>
/// Guards WolverineHttpOptions.RejectUnparseableQueryValues = true (t_121d2145).
///
/// Under the Wolverine 6.x default a query value that is PRESENT but cannot be
/// parsed binds the parameter's default and the request proceeds: '?take=abc'
/// on 'int take = 200' ran with take = 200 and nothing was logged. MVC and
/// minimal APIs answer 400 with ProblemDetails, and Wolverine 7 makes that the
/// default, so the API sets the option explicitly. These tests pin both sides of
/// the boundary: an unparseable value is a 400, while a missing value still
/// binds the default (the option only rejects PRESENT-but-unparseable values).
/// </summary>
[Trait("Category", "Integration")]
public sealed class RejectUnparseableQueryValuesTests : IClassFixture<TestApplicationFactory>
{
    // '/api/economy/ledger' binds 'int take = 200' from the query string. It is an ADMIN route since
    // GLF-65, so the client presents an admin token: this class pins QUERY BINDING, and a player token
    // here would now stop at the policy (403) before a query value is ever bound. The policy itself is
    // pinned by EconomyLedgerAuthorizationTests / EconomyLedgerRoutePolicyTests.
    private const string TypedQueryRoute = "/api/economy/ledger";

    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public RejectUnparseableQueryValuesTests(TestApplicationFactory fixture)
    {
        factory = fixture;
        tokenService = factory.Services.GetRequiredService<JwtTokenService>();
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private HttpClient CreateClient()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var token = tokenService.CreateToken("query-binding-admin", isAdmin: true).Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task Unparseable_query_value_on_a_typed_parameter_is_a_400_not_a_default_bound_200()
    {
        var response = await CreateClient().GetAsync($"{TypedQueryRoute}?take=abc", CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_valid_query_value_still_binds()
    {
        var response = await CreateClient().GetAsync($"{TypedQueryRoute}?take=5", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_missing_query_value_still_binds_the_default()
    {
        // The option rejects only PRESENT-but-unparseable values; a missing value
        // keeps binding the parameter's default, exactly as before the fix.
        var response = await CreateClient().GetAsync(TypedQueryRoute, CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
