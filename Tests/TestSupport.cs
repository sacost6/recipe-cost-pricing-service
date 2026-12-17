using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using RecipeCost.Pricing.Integrations;

namespace RecipeCost.Pricing.Tests;

internal static class UsdaFixtures
{
    public static string Read(params string[] path) =>
        File.ReadAllText(Path.Combine([AppContext.BaseDirectory, "Fixtures", "Usda", .. path]));

    /// <summary>A client whose HTTP calls are answered by <paramref name="handler"/>.</summary>
    public static UsdaFoodDataClient CreateClient(
        FixtureHandler handler,
        UsdaSearchData? searchData = null,
        UsdaRefuseData? refuseData = null) =>
        new(
            new HttpClient(handler) { BaseAddress = new Uri("https://usda.test/fdc/v1/") },
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["USDA_FDC_API_KEY"] = "test-key" })
                .Build(),
            new MemoryCache(new MemoryCacheOptions()),
            searchData ?? UsdaSearchData.LoadBundled(),
            refuseData ?? UsdaRefuseData.LoadBundled());

    /// <summary>Answers food detail requests with food/{fdcId}.json.</summary>
    public static FixtureHandler FoodDetails() =>
        new(request => Read("food", $"{request.RequestUri!.AbsolutePath.Split('/').Last()}.json"));

    /// <summary>Answers every search request with search/{name}.json.</summary>
    public static FixtureHandler Search(string name) => new(_ => Read("search", $"{name}.json"));
}

/// <summary>Serves saved USDA responses and records each request body.</summary>
internal sealed class FixtureHandler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
{
    public List<string?> RequestBodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        RequestBodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(respond(request), Encoding.UTF8, "application/json"),
        };
    }
}
