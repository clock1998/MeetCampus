using MeetCampus;
using MeetCampus.Data;
using MeetCampus.Data.User;
using MeetCampus.Features.Auth.Infrastructure;
using MeetCampus.Features.Auth.Services;
using MeetCampus.Features.Administration.Services;
using MeetCampus.Features.Matching.Services;
using MeetCampus.Features.Profile.Services;
using MeetCampus.Features.Questionnaire.Services;
using MeetCampus.Contracts.Features.Questionnaire;
using MeetCampus.Data.Questionnaire;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;
using Serilog;
using MeetCampus.Features.Account.Services;
using MeetCampus.Configuration;
using MeetCampus.Features.Recommendations.Infrastructure;
using MeetCampus.Features.Recommendations.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSerilog((services, loggerConfiguration) => loggerConfiguration
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext());
builder.Services.AddOptions<MatchingOptions>()
    .Bind(builder.Configuration.GetSection("Matching"))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddOptions<ContactOptions>()
    .Bind(builder.Configuration.GetSection("Contact"))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddOptions<PrivacyOptions>()
    .Bind(builder.Configuration.GetSection("Privacy"))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddOptions<SafetyOptions>()
    .Bind(builder.Configuration.GetSection("Safety"))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddOptions<VerificationOptions>()
    .Bind(builder.Configuration.GetSection("Verification"))
    .ValidateDataAnnotations()
    .ValidateOnStart();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveWebAssemblyComponents()
    .AddAuthenticationStateSerialization();

builder.Services.AddControllersWithViews();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<RegistrationService>();
builder.Services.AddScoped<EmailConfirmationService>();
builder.Services.AddScoped<PasswordRecoveryService>();
builder.Services.AddScoped<AccountService>();
builder.Services.AddScoped<AccountEligibilityService>();
builder.Services.AddScoped<AccountLifecycleService>();
builder.Services.AddScoped<AdministrativeDataService>();
builder.Services.AddScoped<QuestionnaireAdministrationService>();
builder.Services.AddScoped<QuestionnaireResponseService>();
builder.Services.AddScoped<ScoringInputService>();
builder.Services.AddScoped<MatchEligibilityService>();
builder.Services.AddScoped<MatchEvaluationService>();
builder.Services.AddScoped<CandidateScreeningService>();
builder.Services.AddScoped<RecommendationBatchService>();
builder.Services.AddScoped<RecommendationRetrievalService>();
builder.Services.AddScoped<RecommendationDecisionService>();
builder.Services.AddSingleton(TimeProvider.System);
// TODO: Control the launch of the recommendation job from an admin panel in the future.
if (builder.Configuration.GetValue<bool>("Matching:StartRecommendationWorkerAtLaunch"))
    builder.Services.AddHostedService<RecommendationBatchWorker>();
builder.Services.AddScoped<IValidator<string>, QuestionnaireCultureValidator>();
builder.Services.AddScoped<IValidator<SubmitQuestionnaireResponseRequest>, SubmitQuestionnaireResponseRequestValidator>();
builder.Services.AddScoped<IValidator<QuestionnaireAnswerValidationContext>, QuestionnaireAnswerValidator>();
builder.Services.AddScoped<QuestionnaireDefinitionValidator>();

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    })
    .AddIdentityCookies();
builder.Services.AddAuthorization();
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("AdministratorOnly", policy => policy.RequireRole("Administrator"))
    .AddPolicy("ModeratorOrAdministrator", policy => policy.RequireRole("Moderator", "Administrator"));
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("verification", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = builder.Configuration.GetValue<int>("Verification:MaxRequestsPerHourPerAddress", 5),
                Window = TimeSpan.FromHours(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy<string, RecommendationDecisionRateLimitPolicy>("recommendation-decisions");
});

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
builder.Services.AddDbContext<ApplicationDbContext>(options =>
{
    options.UseNpgsql(connectionString);
});
builder.Services.AddMeetCampusIdentityCore()
    .AddSignInManager()
    .AddDefaultTokenProviders();
builder.Services.Configure<DataProtectionTokenProviderOptions>(options =>
    options.TokenLifespan = TimeSpan.FromMinutes(builder.Configuration.GetValue<int>("Verification:TokenLifetimeMinutes", 30)));

builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityNoOpEmailSender>();
builder.Services.AddLocalization();
builder.Services.AddScoped<UserProfileService>();
builder.Services.AddScoped<ProfileImageService>();
builder.Services.Configure<S3Options>(builder.Configuration.GetSection("S3"));
builder.Services.AddSingleton<S3ProfileImageStorage>();
builder.Services.AddSingleton<IProfileImageReader>(services => services.GetRequiredService<S3ProfileImageStorage>());
var app = builder.Build();

// Configure the HTTP request pipeline.
app.UseSerilogRequestLogging();
if (app.Environment.IsDevelopment())
{

}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
// Do not re-execute API decision failures as a Razor page with the original POST body.
app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api/recommendations"),
    branch => branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));
app.UseHttpsRedirection();
app.UseRouting();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveWebAssemblyRenderMode()
    .AddAdditionalAssemblies(typeof(MeetCampus.Client._Imports).Assembly);

// Add additional endpoints required by the Identity /Account Razor components.
app.MapAdditionalIdentityEndpoints();

app.MapControllers();

app.Run();

public partial class Program;
