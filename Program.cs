using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using System.Diagnostics;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Clinic booking: the rules (appsettings "Clinic" section), the clock (TimeProvider, so tests can fix "now") and the stores
var clinicOptions = builder.Configuration.GetSection("Clinic").Get<Backend.Domain.ClinicOptions>() ?? new Backend.Domain.ClinicOptions();
clinicOptions.TimeZone(); // fail at startup, not on the first booking, if the time zone id is wrong
builder.Services.AddSingleton(clinicOptions);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Backend.Services.Database>();
builder.Services.AddSingleton<Backend.Services.CatalogStore>();
builder.Services.AddSingleton<Backend.Services.ScheduleStore>();
builder.Services.AddSingleton<Backend.Services.AppointmentStore>();
builder.Services.AddSingleton<Backend.Services.AvailabilityService>();
builder.Services.AddSingleton<Backend.Services.AppointmentView>();
builder.Services.AddSingleton<Backend.Services.TreatmentSearch>();
builder.Services.AddSingleton<Backend.Services.NearbyPharmacies>();
builder.Services.AddSingleton<Backend.Services.PracticeBookingQuestions>();
builder.Services.AddSingleton<Backend.Services.HelpPages>();
builder.Services.AddSingleton<Backend.Services.SupplierStock>();
builder.Services.AddSingleton<Backend.Services.ServiceMap>();
builder.Services.AddSingleton<Backend.Services.OrderQueue>();
builder.Services.AddSingleton<Backend.Services.ShopStock>();
builder.Services.AddHostedService<Backend.Services.ConfirmationWorker>();
builder.Services.AddHostedService<Backend.Services.OrderQueueWorker>();
builder.Services.AddSingleton<Backend.Services.SecurityAudit>();

// The settings for these come from the appsettings file (sections Booking and AllowedWebsites)
var allowedHosts = builder.Configuration.GetSection("AllowedWebsites:Hosts").Get<string[]>() ?? [];
var allowedHostSuffixes = builder.Configuration.GetSection("AllowedWebsites:HostSuffixes").Get<string[]>() ?? [];
var bookingLimit = builder.Configuration.GetValue("Booking:RequestLimit", 5);
var bookingWindowMinutes = builder.Configuration.GetValue("Booking:WindowMinutes", 10);

// CORS: browsers may call the API only from the app's own pages (the listed websites). Any other website is refused by the browser.
builder.Services.AddCors(options =>
{
    options.AddPolicy("OwnAppOnly", policy =>
    {
        policy.SetIsOriginAllowed(origin =>
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
            return allowedHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase)
                || allowedHostSuffixes.Any(suffix => uri.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        })
        .AllowAnyMethod()
        .AllowAnyHeader();
    });
});

// Rate limit on booking: a set number of requests per visitor per window (see the Booking section). The visitor's address comes from the forwarded header the
// platform adds (see UseForwardedHeaders below), not from the platform's own server address.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
    options.ForwardLimit = 1; // only the last address the platform added, which a visitor cannot fake
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("booking", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = bookingLimit, Window = TimeSpan.FromMinutes(bookingWindowMinutes), QueueLimit = 0 }));
    options.OnRejected = async (context, token) =>
    {
        var audit = context.HttpContext.RequestServices.GetRequiredService<Backend.Services.SecurityAudit>();
        await audit.RecordAsync(Backend.Services.SecurityAudit.BookingRateLimited, context.HttpContext.Connection.RemoteIpAddress?.ToString(), context.HttpContext.Request.Path);
        await context.HttpContext.Response.WriteAsJsonAsync(new Backend.Models.ApiError("too_many_requests",
            $"You have tried to book several times in a few minutes. Please wait {bookingWindowMinutes} minutes and try again."), token);
    };
});

// Database connection string from Railway environment variable
// Handle PostgreSQL URLs (e.g., from Neon) by converting to Npgsql connection string format
var rawConnectionString = Environment.GetEnvironmentVariable("DATABASE_URL");
if (!string.IsNullOrEmpty(rawConnectionString))
{
    var connectionString = rawConnectionString;
    
    // If it's a PostgreSQL URL (postgresql://), parse and convert it
    if (connectionString.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase) ||
        connectionString.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase))
    {
        try
        {
            var uri = new Uri(connectionString);
            var connStringBuilder = new System.Text.StringBuilder();
            
            // Extract components from URL
            var dbHost = uri.Host;
            var dbPort = uri.Port > 0 ? uri.Port : 5432;
            var database = uri.AbsolutePath.TrimStart('/');
            var username = Uri.UnescapeDataString(uri.UserInfo.Split(':')[0]);
            var password = uri.UserInfo.Contains(':') 
                ? Uri.UnescapeDataString(uri.UserInfo.Substring(uri.UserInfo.IndexOf(':') + 1))
                : "";
            
            // Build Npgsql connection string
            connStringBuilder.Append($"Host={dbHost};Port={dbPort};Database={database};Username={username}");
            if (!string.IsNullOrEmpty(password))
            {
                connStringBuilder.Append($";Password={password}");
            }
            
            // Parse query string for additional parameters (e.g., sslmode)
            var sslMode = "Require";
            if (!string.IsNullOrEmpty(uri.Query) && uri.Query.Length > 1)
            {
                var queryString = uri.Query.Substring(1); // Remove '?'
                var queryParams = queryString.Split('&');
                foreach (var param in queryParams)
                {
                    var parts = param.Split('=');
                    if (parts.Length == 2 && parts[0].Equals("sslmode", StringComparison.OrdinalIgnoreCase))
                    {
                        sslMode = Uri.UnescapeDataString(parts[1]);
                        break;
                    }
                }
            }
            connStringBuilder.Append($";SSL Mode={sslMode}");
            
            connectionString = connStringBuilder.ToString();
        }
        catch (Exception ex)
        {
            // If parsing fails, log and use original connection string (Npgsql might handle it)
            Console.WriteLine($"Warning: Failed to parse PostgreSQL URL: {{ex.Message}}");
        }
    }
    
    builder.Configuration["ConnectionStrings:DefaultConnection"] = connectionString;
}

// Configure URL for Railway deployment
var port = Environment.GetEnvironmentVariable("PORT");
var url = string.IsNullOrEmpty(port) ? "http://0.0.0.0:8080" : $"http://0.0.0.0:{port}";
builder.WebHost.UseUrls(url);

var app = builder.Build();

// Add global exception handler middleware FIRST (before other middleware)
// This ensures it catches all exceptions in the pipeline
app.UseMiddleware<Backend.Middleware.GlobalExceptionHandlerMiddleware>();
app.UseMiddleware<Backend.Middleware.ReadOnlyDatabaseMiddleware>();

// Enable Swagger in all environments (including production)
app.UseSwagger();
app.UseSwaggerUI();

// CORS must be early in the pipeline, before Authorization
app.UseForwardedHeaders();
app.UseCors("OwnAppOnly");
app.UseRateLimiter();
app.UseMiddleware<Backend.Middleware.DatabaseRestingMiddleware>();

app.UseAuthorization();
app.MapControllers();

// Add a simple root route to verify the service is running
app.MapGet("/", () => new { 
    message = "Clinic booking API is running",
    status = "ok",
    swagger = "/swagger",
    api = "/api/test",
    googleApi = "/api/google/status"
});

// Health: the app is running. Ready: the app can reach the database (a tiny query must answer within 2 seconds)
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/ready", async (Backend.Services.Database database) =>
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    var started = Stopwatch.GetTimestamp();
    try
    {
        await database.PingAsync(timeout.Token);
        return Results.Ok(new { status = "ready", databaseMs = ElapsedMs(started), checkedAt = DateTimeOffset.UtcNow });
    }
    catch (Exception ex) when (!Backend.Middleware.DatabaseRestingMiddleware.IsOverLimit(ex))
    {
        app.Logger.LogWarning(ex, "Readiness check failed");
        return Results.Json(new { status = "not_ready", databaseMs = ElapsedMs(started), checkedAt = DateTimeOffset.UtcNow }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

static double ElapsedMs(long started) => Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1);

// Create the clinic tables and the sample clinic (skipped when they already exist)
try
{
    await Backend.Services.ClinicSchema.EnsureAsync(app.Services.GetRequiredService<Backend.Services.Database>());
}
catch (Exception schemaEx)
{
    app.Logger.LogError(schemaEx, "Could not set up the clinic tables: {Message}", schemaEx.Message);
}

// The treatment search table, after the clinic tables it refers to (its own try, so a problem here cannot stop bookings)
try
{
    await app.Services.GetRequiredService<Backend.Services.TreatmentSearch>().EnsureSchemaAsync();
}
catch (Exception searchEx)
{
    app.Logger.LogError(searchEx, "Could not set up the treatment search: {Message}", searchEx.Message);
}

// The pharmacy list table (its own try, so a problem here cannot stop bookings)
try
{
    await app.Services.GetRequiredService<Backend.Services.NearbyPharmacies>().EnsureSchemaAsync();
}
catch (Exception pharmacyEx)
{
    app.Logger.LogError(pharmacyEx, "Could not set up the pharmacy list: {Message}", pharmacyEx.Message);
}

// The practice visit table for the Ask about bookings box (its own try, so a problem here cannot stop bookings)
try
{
    await app.Services.GetRequiredService<Backend.Services.PracticeBookingQuestions>().EnsureSchemaAsync();
}
catch (Exception practiceEx)
{
    app.Logger.LogError(practiceEx, "Could not set up the practice visits: {Message}", practiceEx.Message);
}

// The help page tables for the chunking practice (its own try, so a problem here cannot stop bookings)
try
{
    await app.Services.GetRequiredService<Backend.Services.HelpPages>().EnsureSchemaAsync();
}
catch (Exception helpEx)
{
    app.Logger.LogError(helpEx, "Could not set up the help pages: {Message}", helpEx.Message);
}

// The supplier stock tables for the import practice (its own try, so a problem here cannot stop bookings)
try
{
    await app.Services.GetRequiredService<Backend.Services.SupplierStock>().EnsureSchemaAsync();
}
catch (Exception stockEx)
{
    app.Logger.LogError(stockEx, "Could not set up the supplier stock: {Message}", stockEx.Message);
}

// The service map tables for the microservices practice (its own try, so a problem here cannot stop bookings)
try
{
    await app.Services.GetRequiredService<Backend.Services.ServiceMap>().EnsureSchemaAsync();
}
catch (Exception mapEx)
{
    app.Logger.LogError(mapEx, "Could not set up the service map: {Message}", mapEx.Message);
}

// The stock upload tables for the data pipeline practice (its own try, so a problem here cannot stop bookings)
try
{
    await app.Services.GetRequiredService<Backend.Services.ShopStock>().EnsureSchemaAsync();
}
catch (Exception shopStockEx)
{
    app.Logger.LogError(shopStockEx, "Could not set up the shop stock: {Message}", shopStockEx.Message);
}

// The order checkout and queue tables for the message queue practice (its own try, so a problem here cannot stop bookings)
try
{
    await app.Services.GetRequiredService<Backend.Services.OrderQueue>().EnsureSchemaAsync();
}
catch (Exception queueEx)
{
    app.Logger.LogError(queueEx, "Could not set up the order queue: {Message}", queueEx.Message);
}

try
{
app.Run();
}
catch (Exception startupEx)
{
    var logger = app.Services.GetRequiredService<ILogger<Program>>();
    logger.LogError(startupEx, "[STARTUP ERROR] Application failed to start: {Message}", startupEx.Message);
    
    // Send startup error to endpoint (fire and forget)
    var apiBaseUrl = app.Configuration["ApiBaseUrl"];
    if (!string.IsNullOrWhiteSpace(apiBaseUrl))
    {
        var boardId = Environment.GetEnvironmentVariable("BOARD_ID");
        var endpointUrl = $"{apiBaseUrl.TrimEnd('/')}/api/Mentor/runtime-error";
        
        Task.Run(async () =>
        {
            try
            {
                using var httpClient = new HttpClient();
                httpClient.Timeout = TimeSpan.FromSeconds(5);
                
                // Get stack trace line number
                int? lineNumber = null;
                var stackTrace = new System.Diagnostics.StackTrace(startupEx, true);
                var frame = stackTrace.GetFrame(0);
                if (frame?.GetFileLineNumber() > 0)
                {
                    lineNumber = frame.GetFileLineNumber();
                }
                
                var payload = new
                {
                    boardId = boardId,
                    timestamp = DateTime.UtcNow,
                    file = startupEx.Source,
                    line = lineNumber,
                    stackTrace = startupEx.StackTrace,
                    message = startupEx.Message,
                    exceptionType = startupEx.GetType().Name,
                    requestPath = "STARTUP",
                    requestMethod = "STARTUP",
                    userAgent = "STARTUP_ERROR"
                };
                var json = System.Text.Json.JsonSerializer.Serialize(payload);
                var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
                await httpClient.PostAsync(endpointUrl, content);
            }
            catch { /* Ignore */ }
        });
    }
    
    throw; // Re-throw to exit with error code
}
