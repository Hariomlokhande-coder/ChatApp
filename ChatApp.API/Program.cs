using ChatApp.Infrastructure.Data;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Options;
//using ChatApp.API.Data;
using ChatApp.Application.Services;
using ChatApp.API.Hubs;
using ChatApp.API.Middleware;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
//  DATABASE
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        sqlOptions =>
        {
            sqlOptions.EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null);
        }));

//  CONNECTION MANAGER
builder.Services.AddSingleton<IConnectionManager, ConnectionManager>();

// INPUT SANITIZER SERVICE
builder.Services.AddScoped<IInputSanitizer, InputSanitizer>();

//  SIGNALR
builder.Services.AddSignalR(options =>
{
    var signalRConfig = builder.Configuration.GetSection("SignalR");
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.MaximumReceiveMessageSize = signalRConfig.GetValue<long>("MaxMessageSizeKB", 64) * 1024;
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
});


// CORS
builder.Services.AddCors(options =>
{
    var allowedOrigins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

// JWT AUTHENTICATION
var jwtSettings = builder.Configuration.GetSection("Jwt");

// The signing key is never stored in appsettings.json (HS256 needs at least 32 bytes)
var jwtKey = jwtSettings["Key"];
if (string.IsNullOrWhiteSpace(jwtKey) || Encoding.UTF8.GetByteCount(jwtKey) < 32)
{
    throw new InvalidOperationException(
        "Jwt:Key is missing or shorter than 32 bytes. " +
        "Development: run 'dotnet user-secrets set \"Jwt:Key\" \"<random key>\" --project ChatApp.API'. " +
        "Production: set the Jwt__Key environment variable.");
}

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = false;
    options.SaveToken = true;

    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,

        ValidIssuer = jwtSettings["Issuer"],
        ValidAudience = jwtSettings["Audience"],
        
        IssuerSigningKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(jwtKey))
    };

    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            // The Authorization header wins; the JWT handler reads it itself
            if (!string.IsNullOrEmpty(context.Request.Headers.Authorization))
            {
                return Task.CompletedTask;
            }

            // Browsers cannot set headers on WebSockets, so SignalR sends the token in the URL
            var queryToken = context.Request.Query["access_token"].ToString();
            var isHubRequest = context.HttpContext.Request.Path.StartsWithSegments("/chatHub");

            // The cookie is shared by every tab, so it is only a last resort
            context.Token = isHubRequest && !string.IsNullOrEmpty(queryToken)
                ? queryToken
                : context.Request.Cookies["chat_token"];

            return Task.CompletedTask;
        }
    };
});

//CONTROLLERS & SWAGGER
builder.Services.AddControllersWithViews();
//add resources multilanguage
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");

builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    var cultures = new[] { "en", "ja" };

    options.SetDefaultCulture("en")
        .AddSupportedCultures(cultures)
        .AddSupportedUICultures(cultures);
});
//end of multilanguage

// SESSION & CACHE
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    var sessionConfig = builder.Configuration.GetSection("Session");
    var timeout = sessionConfig.GetValue<int>("TimeoutInMinutes", 60);
    
    options.IdleTimeout = TimeSpan.FromMinutes(timeout);
    options.Cookie.HttpOnly = true; 
    options.Cookie.IsEssential = true;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() 
        ? CookieSecurePolicy.SameAsRequest 
        : CookieSecurePolicy.Always; 
    options.Cookie.Name = sessionConfig["CookieName"] ?? ".ChatApp.Session";
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "ChatApp API",
        Version = "v1",
        Description = "Production-grade real-time chat system API"
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "Bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter your JWT token"
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            new string[] {}
        }
    });
});
//HEALTH CHECK (NEW)

builder.Services.AddHealthChecks();

var app = builder.Build();
// 🧹 CLEANUP: Reset all users to offline on startup
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var onlineUsers = db.Users.Where(u => u.IsOnline).ToList();
    foreach (var u in onlineUsers)
    {
        u.IsOnline = false;
        u.LastSeen = u.LastSeen ?? DateTime.UtcNow; // Keep existing LastSeen if present
    }
    db.SaveChanges();
}


// MIDDLEWARE

//  HTTPS ENFORCEMENT & HSTS
if (!app.Environment.IsDevelopment())
{
    app.UseHsts(); // Add Strict-Transport-Security header
    app.UseHttpsRedirection(); // Redirect HTTP to HTTPS in production
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

//  RATE LIMITING MIDDLEWARE
var rateLimitConfig = app.Configuration.GetSection("RateLimit");
int requestsPerMinute = rateLimitConfig.GetValue<int>("RequestsPerMinute", 60);
int windowSizeSeconds = rateLimitConfig.GetValue<int>("WindowSizeSeconds", 60);
app.UseRateLimiting(requestsPerMinute, windowSizeSeconds);

// 🔥 GLOBAL ERROR HANDLER (NEW)
app.UseExceptionHandler("/error");

app.Map("/error", () => Results.Problem("Something went wrong"));

// UseDefaultFiles removed — MVC route (Home/Chat) handles default page
app.UseStaticFiles(); // wwwroot assets (images, fonts etc) still served


//multilanguage start
var locOptions = app.Services.GetRequiredService<IOptions<RequestLocalizationOptions>>();
app.UseRequestLocalization(locOptions.Value);
app.UseCors("AllowFrontend");
//multilanguage end


app.UseAuthentication();
app.UseAuthorization();
app.UseSession(); // Authentication aur Authorization ke baad, Controllers se pehle

// Controllers (API + MVC Views)
app.MapControllers();

//  MVC Default Route → Home/Chat
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Chat}/{id?}");

//  SignalR Hub
app.MapHub<ChatHub>("/chatHub");

// HEALTH CHECK ENDPOINT
app.MapHealthChecks("/health");

app.Run();