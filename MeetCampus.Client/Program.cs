using System.Globalization;
using MeetCampus.Client.Features.Auth;
using MeetCampus.Client.Features.Auth.HttpClients;
using MeetCampus.Client.Features.Administration.HttpClients;
using MeetCampus.Client.Features.Profile.HttpClients;
using MeetCampus.Client.Features.Questionnaire.HttpClients;
using MeetCampus.Client.Features.Recommendations.HttpClients;
using MeetCampus.Client.Shared;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.JSInterop;

var builder = WebAssemblyHostBuilder.CreateDefault(args);

builder.Services.AddAuthorizationCore();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthenticationStateDeserialization();
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, ClientAuthenticationStateProvider>();
builder.Services.AddLocalization();
builder.Services.AddHttpClient<AntiforgeryTokenClient>(client =>
{
    client.BaseAddress = new Uri(builder.HostEnvironment.BaseAddress);
});
builder.Services.AddHttpClient<IRecommendationClient, RecommendationClient>(client =>
{
    client.BaseAddress = new Uri(builder.HostEnvironment.BaseAddress);
});
builder.Services.AddHttpClient<IProfileSetupClient, ProfileSetupClient>(client =>
{
    client.BaseAddress = new Uri(builder.HostEnvironment.BaseAddress);
});
builder.Services.AddHttpClient<IAuthClient, AuthClient>(client =>
{
    client.BaseAddress = new Uri(builder.HostEnvironment.BaseAddress);
});
builder.Services.AddHttpClient<IQuestionnaireAdminClient, QuestionnaireAdminClient>(client =>
{
    client.BaseAddress = new Uri(builder.HostEnvironment.BaseAddress);
});
builder.Services.AddHttpClient<IQuestionnaireClient, QuestionnaireClient>(client =>
{
    client.BaseAddress = new Uri(builder.HostEnvironment.BaseAddress);
});

var host = builder.Build();

// Set the culture from localStorage before the app renders, so all
// IStringLocalizer<T> instances serve the correct language from the first render.
var js = host.Services.GetRequiredService<IJSRuntime>();
var savedCulture = await js.InvokeAsync<string?>("localStorage.getItem", "language");
if (!string.IsNullOrWhiteSpace(savedCulture))
{
    try
    {
        var culture = new CultureInfo(savedCulture);
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }
    catch (CultureNotFoundException)
    {
        // Unrecognised culture tag — fall back to browser default
    }
}

await host.RunAsync();
