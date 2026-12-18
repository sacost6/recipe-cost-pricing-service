using RecipeCost.Pricing.Application;
using RecipeCost.Pricing.Integrations;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddMemoryCache();
builder.Services.AddSingleton<PricingCalculator>();
builder.Services.AddSingleton(UsdaSearchData.LoadBundled());
builder.Services.AddSingleton(UsdaRefuseData.LoadBundled());
builder.Services.AddHttpClient<UsdaFoodDataClient>(client =>
{
    client.BaseAddress = new Uri(
        builder.Configuration["USDA_FDC_BASE_URL"] ?? "https://api.nal.usda.gov/fdc/v1/");
    client.Timeout = TimeSpan.FromSeconds(12);
});

var app = builder.Build();

app.MapPricingServiceHttpApi();
app.MapGet("/", () => Results.Ok(new { service = "recipe-cost-pricing" }));

app.Run();
