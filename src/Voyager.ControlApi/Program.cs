using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Voyager.ControlApi.Data;
using Voyager.ControlApi.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<VoyagerOptions>(builder.Configuration.GetSection("Voyager"));
var voyagerOptions = builder.Configuration.GetSection("Voyager").Get<VoyagerOptions>() ?? new VoyagerOptions();

builder.Services.AddDbContext<VoyagerDbContext>((sp, opts) =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var pg = cfg.GetConnectionString("Postgres");
    var sqlite = cfg.GetConnectionString("Sqlite") ?? "Data Source=voyager_control.db";

    if (!string.IsNullOrWhiteSpace(pg))
    {
        opts.UseNpgsql(pg);
    }
    else
    {
        opts.UseSqlite(sqlite);
    }
});

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opts =>
    {
        opts.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = voyagerOptions.JwtIssuer,
            ValidAudience = voyagerOptions.JwtAudience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(voyagerOptions.JwtSigningKey)),
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(opts =>
{
    opts.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    opts.AddFixedWindowLimiter("auth", limiter =>
    {
        limiter.PermitLimit = builder.Configuration.GetValue("Voyager:AuthRateLimitPerMinute", 30);
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
        limiter.QueueLimit = 0;
    });
});

builder.Services.AddCors(opts =>
{
    opts.AddDefaultPolicy(policy =>
    {
        var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
                      ?? ["http://localhost:3000", "http://127.0.0.1:3000"];
        policy.WithOrigins(origins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

builder.Services.AddScoped<JwtTokenService>();
builder.Services.AddScoped<OverlayIpAllocator>();
builder.Services.AddScoped<LicenseService>();
builder.Services.AddScoped<AccessEvaluationService>();
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<SystemHealthService>();
builder.Services.AddScoped<AgentReleaseService>();
builder.Services.AddScoped<DemoSeedService>();
builder.Services.AddScoped<PlatformAdminService>();
builder.Services.AddScoped<UserCredentialService>();
builder.Services.AddScoped<RemoteAppLicenseService>();
builder.Services.AddScoped<SupportTicketService>();
builder.Services.AddScoped<VpnSessionService>();
builder.Services.AddSingleton<EmailService>();
builder.Services.AddScoped<PasswordResetService>();
builder.Services.AddScoped<SoftwareStoreService>();
builder.Services.AddSingleton<LicenseSigningService>();
builder.Services.AddHostedService<DeviceHealthMonitorService>();

builder.Services.AddHttpClient();
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<VoyagerDbContext>();
    await db.Database.EnsureCreatedAsync();
    await SchemaUpgrader.EnsureUpgradesAsync(db);
    var seeder = scope.ServiceProvider.GetRequiredService<DemoSeedService>();
    await seeder.SeedIfEmptyAsync();
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

var forwardedOpts = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};
forwardedOpts.KnownNetworks.Clear();
forwardedOpts.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedOpts);

app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.Run();

public partial class Program;
