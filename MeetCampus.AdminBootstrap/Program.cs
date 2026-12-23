using MeetCampus.AdminBootstrap;
using MeetCampus.Configuration;
using MeetCampus.Data;
using MeetCampus.Features.Account.Services;
using MeetCampus.Features.Auth.Infrastructure;
using MeetCampus.Features.Auth.Services;
using MeetCampus.Features.Profile.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var seedUsers = args.Contains("--seed-recommendation-users", StringComparer.Ordinal);
var builder = Host.CreateApplicationBuilder(args.Where(arg => arg != "--seed-recommendation-users").ToArray());

if (seedUsers && !builder.Environment.IsDevelopment())
    throw new InvalidOperationException("Recommendation test users can only be seeded in Development.");
if (seedUsers && !builder.Configuration.GetValue<bool>("DevelopmentSeed:Enabled"))
    throw new InvalidOperationException("DevelopmentSeed:Enabled must be explicitly enabled.");
if (seedUsers && string.IsNullOrWhiteSpace(builder.Configuration["DevelopmentSeed:Password"]))
    throw new InvalidOperationException("DevelopmentSeed:Password is required.");

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("Connection string 'DefaultConnection' is required.");

var adminEmail = builder.Configuration["BootstrapAdmin:Email"];
var adminPassword = builder.Configuration["BootstrapAdmin:Password"];
if (!seedUsers && string.IsNullOrWhiteSpace(adminEmail))
    throw new InvalidOperationException("Bootstrap administrator email is required in BootstrapAdmin:Email.");
if (!seedUsers && string.IsNullOrWhiteSpace(adminPassword))
    throw new InvalidOperationException("Bootstrap administrator password is required in BootstrapAdmin:Password.");

builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddMeetCampusIdentityCore();
builder.Services.AddScoped<InitialAdministratorProvisioner>();
builder.Services.AddScoped<AccountEligibilityService>();
builder.Services.Configure<ContactOptions>(builder.Configuration.GetSection("Contact"));
builder.Services.Configure<DevelopmentSeedOptions>(builder.Configuration.GetSection("DevelopmentSeed"));
builder.Services.Configure<S3Options>(builder.Configuration.GetSection("S3"));
builder.Services.AddSingleton<S3ProfileImageStorage>();
builder.Services.AddScoped<ProfileImageService>();
builder.Services.AddScoped<ISeedImageUploader, SeedImageUploader>();
builder.Services.AddScoped<DevelopmentUserSeeder>();

using var host = builder.Build();
using var scope = host.Services.CreateScope();

var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
var pendingMigrations = await dbContext.Database.GetPendingMigrationsAsync();
if (pendingMigrations.Any() || (seedUsers && dbContext.Database.HasPendingModelChanges()))
    throw new InvalidOperationException("Apply all database migrations before running the bootstrap command.");

if (seedUsers)
{
    await scope.ServiceProvider.GetRequiredService<DevelopmentUserSeeder>().SeedAsync();
    Console.WriteLine("Development recommendation user seeding completed.");
}
else
{
    var provisioner = scope.ServiceProvider.GetRequiredService<InitialAdministratorProvisioner>();
    await provisioner.ProvisionAsync(adminEmail!, adminPassword!);
    Console.WriteLine("Initial administrator provisioning completed.");
}
