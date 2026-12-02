using System.Collections.Concurrent;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;

const int PasswordIterations = 310_000;
const int PasswordMinimumLength = 12;
const int PasswordMaximumLength = 128;
const int SessionLifetimeHours = 12;
const int MaximumTrackedSessions = 10_000;
const int MaximumWeeklyImageBytes = 5 * 1024 * 1024;
const int WeeklyBulletinLimit = 7;
const string SessionCookieName = "cat_session";
const string InitialAdminEmailVariable = "CAT_INITIAL_ADMIN_EMAIL";
const string BootstrapTokenVariable = "CAT_ADMIN_BOOTSTRAP_TOKEN";
const string SecureCookiesVariable = "CAT_SECURE_COOKIES";

var initialAdminEmail = Environment.GetEnvironmentVariable(InitialAdminEmailVariable)?.Trim().ToLowerInvariant();
var bootstrapToken = Environment.GetEnvironmentVariable(BootstrapTokenVariable);
var forceSecureCookies = string.Equals(
    Environment.GetEnvironmentVariable(SecureCookiesVariable),
    "true",
    StringComparison.OrdinalIgnoreCase);

if (string.IsNullOrWhiteSpace(initialAdminEmail) || string.IsNullOrWhiteSpace(bootstrapToken) || bootstrapToken.Length < 32)
{
    throw new InvalidOperationException(
        $"Set {InitialAdminEmailVariable} and a random {BootstrapTokenVariable} of at least 32 characters before starting the server.");
}

if (!IsValidEmail(initialAdminEmail))
{
    throw new InvalidOperationException($"{InitialAdminEmailVariable} must contain a valid email address.");
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("CAT_LISTEN_URL") ?? "http://127.0.0.1:8080");
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize = MaximumWeeklyImageBytes + 64 * 1024);
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("form-posts", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                AutoReplenishment = true,
                PermitLimit = 30,
                QueueLimit = 0,
                Window = TimeSpan.FromMinutes(5)
            }));
});
builder.Services.Configure<FormOptions>(options =>
{
    options.ValueCountLimit = 20;
    options.ValueLengthLimit = 1024;
    options.MultipartBodyLengthLimit = MaximumWeeklyImageBytes + 64 * 1024;
});

var app = builder.Build();
var contentRoot = app.Environment.ContentRootPath;
var dataDirectory = Path.Combine(contentRoot, "account-data");
var dataPath = Path.Combine(dataDirectory, "accounts.json");
var temporaryDataPath = Path.Combine(dataDirectory, "accounts.json.tmp");
var bulletinDirectory = Path.Combine(dataDirectory, "weekly-images");
var bulletinsPath = Path.Combine(dataDirectory, "weekly-bulletins.json");
var temporaryBulletinsPath = Path.Combine(dataDirectory, "weekly-bulletins.json.tmp");
var databaseLock = new SemaphoreSlim(1, 1);
var bulletinLock = new SemaphoreSlim(1, 1);
var sessionCreationLock = new object();
var sessions = new ConcurrentDictionary<string, UserSession>();
var jsonOptions = new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true,
    WriteIndented = true
};

Directory.CreateDirectory(dataDirectory);
Directory.CreateDirectory(bulletinDirectory);
var database = File.Exists(dataPath)
    ? JsonSerializer.Deserialize<AccountDatabase>(await File.ReadAllTextAsync(dataPath), jsonOptions)
        ?? throw new InvalidDataException("The account database is empty or invalid.")
    : new AccountDatabase();
var bulletins = File.Exists(bulletinsPath)
    ? JsonSerializer.Deserialize<List<WeeklyBulletin>>(await File.ReadAllTextAsync(bulletinsPath), jsonOptions)
        ?? throw new InvalidDataException("The weekly bulletin database is empty or invalid.")
    : new List<WeeklyBulletin>();
if (bulletins.Count > WeeklyBulletinLimit || bulletins.Any(bulletin => !IsValidBulletin(bulletin)))
{
    throw new InvalidDataException("The weekly bulletin database contains invalid records.");
}

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "same-origin";
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    if (context.Request.IsHttps)
    {
        context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000";
    }

    await next();
});
app.UseRateLimiter();

var staticFiles = new Dictionary<string, (string FileName, string ContentType)>(StringComparer.OrdinalIgnoreCase)
{
    ["/index.html"] = ("index.html", "text/html; charset=utf-8"),
    ["/download.html"] = ("download.html", "text/html; charset=utf-8"),
    ["/weekly.js"] = ("weekly.js", "text/javascript; charset=utf-8"),
    ["/style.css"] = ("style.css", "text/css; charset=utf-8"),
    ["/cat-logo.png"] = ("cat-logo.png", "image/png")
};

app.MapGet("/", () => Results.Redirect("/index.html"));
foreach (var entry in staticFiles)
{
    var filePath = Path.Combine(contentRoot, entry.Value.FileName);
    var contentType = entry.Value.ContentType;
    app.MapGet(entry.Key, () => Results.File(filePath, contentType));
}

app.MapGet("/weekly.html", async (HttpContext context) =>
{
    var pageBulletins = await GetBulletinsAsync();
    var html = await ReadPageAsync("weekly.html");
    html = html.Replace("__BULLETIN_SLIDES__", RenderBulletinSlides(pageBulletins), StringComparison.Ordinal)
        .Replace("__BULLETIN_COUNT__", pageBulletins.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace(
            "__BULLETIN_POSITION__",
            pageBulletins.Count == 0 ? "0 / 0" : "1 / " + pageBulletins.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    context.Response.Headers["Cache-Control"] = "no-store";
    await WriteHtmlAsync(context, html);
}).RequireRateLimiting("form-posts");

app.MapGet("/weekly-image/{id}", async (string id) =>
{
    if (!Guid.TryParseExact(id, "N", out _))
    {
        return Results.NotFound();
    }

    var bulletin = await FindBulletinAsync(id);
    if (bulletin is null)
    {
        return Results.NotFound();
    }

    var filePath = Path.Combine(bulletinDirectory, bulletin.Id + "." + bulletin.Extension);
    if (!File.Exists(filePath))
    {
        return Results.NotFound();
    }

    return Results.File(filePath, ContentTypeForExtension(bulletin.Extension));
});

app.MapGet("/account.html", async (HttpContext context) =>
{
    var session = GetOrCreateSession(context);
    if (session is null)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsync("账户服务暂时繁忙，请稍后重试。", context.RequestAborted);
        return;
    }

    var currentUser = await FindAccountAsync(session.Email);
    var status = context.Request.Query["status"].ToString();
    var message = StatusMessage(status);
    var guestContent = currentUser is null
        ? GuestAccountForms(session.CsrfToken)
        : string.Empty;
    var memberContent = currentUser is null
        ? string.Empty
        : MemberAccountPanel(currentUser, session.CsrfToken);

    var html = await ReadPageAsync("account.html");
    html = html.Replace("__MESSAGE__", HtmlEncoder.Default.Encode(message), StringComparison.Ordinal)
        .Replace("__GUEST_CONTENT__", guestContent, StringComparison.Ordinal)
        .Replace("__MEMBER_CONTENT__", memberContent, StringComparison.Ordinal);
    context.Response.Headers["Cache-Control"] = "no-store";
    await WriteHtmlAsync(context, html);
}).RequireRateLimiting("form-posts");

app.MapGet("/admin.html", async (HttpContext context) =>
{
    var session = GetExistingSession(context);
    var currentUser = session is null ? null : await FindAccountAsync(session.Email);
    if (currentUser is null || !currentUser.IsAdmin)
    {
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = "/account.html?status=admin-required";
        return;
    }

    TouchSession(context, session!);
    var html = await ReadPageAsync("admin.html");
    html = html.Replace("__CSRF__", HtmlEncoder.Default.Encode(session!.CsrfToken), StringComparison.Ordinal)
        .Replace("__MESSAGE__", HtmlEncoder.Default.Encode(AdminBulletinMessage(context.Request.Query["status"].ToString())), StringComparison.Ordinal)
        .Replace("__ADMIN_EMAIL__", HtmlEncoder.Default.Encode(currentUser.Email), StringComparison.Ordinal);
    context.Response.Headers["Cache-Control"] = "no-store";
    await WriteHtmlAsync(context, html);
});

app.MapPost("/register", async (HttpContext context) =>
{
    var session = GetSessionForPost(context);
    if (session is null || !await HasValidCsrfAsync(context, session))
    {
        return SeeOther("/account.html?status=session-expired");
    }

    var form = await context.Request.ReadFormAsync(context.RequestAborted);
    var username = form["username"].ToString().Trim();
    var email = NormalizeEmail(form["email"].ToString());
    var password = form["password"].ToString();
    var confirmation = form["confirmPassword"].ToString();
    var suppliedBootstrapToken = form["setupToken"].ToString();

    if (!IsValidUsername(username) || !IsValidEmail(email) ||
        password.Length < PasswordMinimumLength || password.Length > PasswordMaximumLength ||
        Encoding.UTF8.GetByteCount(password) > 512 || password != confirmation)
    {
        return SeeOther("/account.html?status=register-invalid");
    }

    var isInitialAdmin = string.Equals(email, initialAdminEmail, StringComparison.Ordinal);
    var salt = RandomNumberGenerator.GetBytes(16);
    var passwordHash = HashPassword(password, salt);
    string status;

    await databaseLock.WaitAsync(context.RequestAborted);
    try
    {
        if (database.Users.Any(user => string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase)))
        {
            status = "register-email-exists";
        }
        else if (database.Users.Any(user => string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase)))
        {
            status = "register-username-exists";
        }
        else if (isInitialAdmin &&
            (database.BootstrapUsed || !FixedTimeEquals(bootstrapToken, suppliedBootstrapToken)))
        {
            status = "register-admin-setup";
        }
        else
        {
            var updatedDatabase = CloneDatabase();
            updatedDatabase.Users.Add(new Account
            {
                Email = email,
                Username = username,
                PasswordSalt = Convert.ToBase64String(salt),
                PasswordHash = Convert.ToBase64String(passwordHash),
                IsAdmin = isInitialAdmin
            });
            if (isInitialAdmin)
            {
                updatedDatabase.BootstrapUsed = true;
            }

            await CommitDatabaseAsync(updatedDatabase, context.RequestAborted);
            status = "register-ok";
        }
    }
    finally
    {
        databaseLock.Release();
    }

    if (status == "register-ok")
    {
        ReplaceSession(context, email);
        return SeeOther("/account.html?status=register-ok");
    }

    return SeeOther($"/account.html?status={status}");
}).RequireRateLimiting("form-posts");

app.MapPost("/login", async (HttpContext context) =>
{
    var session = GetSessionForPost(context);
    if (session is null || !await HasValidCsrfAsync(context, session))
    {
        return SeeOther("/account.html?status=session-expired");
    }

    var form = await context.Request.ReadFormAsync(context.RequestAborted);
    var email = NormalizeEmail(form["email"].ToString());
    var password = form["password"].ToString();
    if (password.Length > PasswordMaximumLength || Encoding.UTF8.GetByteCount(password) > 512)
    {
        return SeeOther("/account.html?status=login-failed");
    }

    var account = await FindAccountAsync(email);
    var validPassword = VerifyPassword(account, password);
    if (account is null || !validPassword)
    {
        return SeeOther("/account.html?status=login-failed");
    }

    ReplaceSession(context, account.Email);
    return SeeOther("/account.html?status=login-ok");
}).RequireRateLimiting("form-posts");

app.MapPost("/logout", async (HttpContext context) =>
{
    var session = GetSessionForPost(context);
    if (session is null || !await HasValidCsrfAsync(context, session))
    {
        return SeeOther("/account.html?status=session-expired");
    }

    RemoveSession(context);
    return SeeOther("/account.html?status=logout-ok");
}).RequireRateLimiting("form-posts");

app.MapPost("/delete-account", async (HttpContext context) =>
{
    var session = GetSessionForPost(context);
    if (session is null || !await HasValidCsrfAsync(context, session) || string.IsNullOrWhiteSpace(session.Email))
    {
        return SeeOther("/account.html?status=session-expired");
    }

    var form = await context.Request.ReadFormAsync(context.RequestAborted);
    var account = await FindAccountAsync(session.Email);
    var password = form["password"].ToString();
    if (account is null || !VerifyPassword(account, password))
    {
        return SeeOther("/account.html?status=delete-wrong-password");
    }

    var deleted = false;
    var lastAdmin = false;
    await databaseLock.WaitAsync(context.RequestAborted);
    try
    {
        var storedAccount = database.Users.FirstOrDefault(user =>
            string.Equals(user.Email, account.Email, StringComparison.OrdinalIgnoreCase));
        if (storedAccount is not null)
        {
            lastAdmin = storedAccount.IsAdmin && database.Users.Count(user => user.IsAdmin) == 1;
            if (!lastAdmin)
            {
                var updatedDatabase = CloneDatabase();
                var accountToRemove = updatedDatabase.Users.First(user =>
                    string.Equals(user.Email, storedAccount.Email, StringComparison.OrdinalIgnoreCase));
                updatedDatabase.Users.Remove(accountToRemove);
                await CommitDatabaseAsync(updatedDatabase, context.RequestAborted);
                deleted = true;
            }
        }
    }
    finally
    {
        databaseLock.Release();
    }

    if (deleted)
    {
        foreach (var activeSession in sessions)
        {
            if (string.Equals(activeSession.Value.Email, account.Email, StringComparison.OrdinalIgnoreCase))
            {
                sessions.TryRemove(activeSession.Key, out _);
            }
        }

        RemoveSession(context);
        return SeeOther("/account.html?status=deleted-ok");
    }

    var result = lastAdmin ? "delete-last-admin" : "session-expired";
    return SeeOther($"/account.html?status={result}");
}).RequireRateLimiting("form-posts");

app.MapPost("/admin/promote", async (HttpContext context) =>
{
    var session = GetSessionForPost(context);
    if (session is null || !await HasValidCsrfAsync(context, session) || string.IsNullOrWhiteSpace(session.Email))
    {
        return SeeOther("/account.html?status=session-expired");
    }

    var currentAdmin = await FindAccountAsync(session.Email);
    if (currentAdmin is null || !currentAdmin.IsAdmin)
    {
        return SeeOther("/account.html?status=admin-required");
    }

    var form = await context.Request.ReadFormAsync(context.RequestAborted);
    var username = form["username"].ToString().Trim();
    var result = "promote-missing";

    await databaseLock.WaitAsync(context.RequestAborted);
    try
    {
        var account = database.Users.FirstOrDefault(user =>
            string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase));
        if (account is not null)
        {
            if (account.IsAdmin)
            {
                result = "promote-already";
            }
            else
            {
                var updatedDatabase = CloneDatabase();
                var promotedAccount = updatedDatabase.Users.First(user =>
                    string.Equals(user.Email, account.Email, StringComparison.OrdinalIgnoreCase));
                promotedAccount.IsAdmin = true;
                await CommitDatabaseAsync(updatedDatabase, context.RequestAborted);
                result = "promote-ok";
            }
        }
    }
    finally
    {
        databaseLock.Release();
    }

    return SeeOther($"/admin.html?status={result}");
}).RequireRateLimiting("form-posts");

app.MapPost("/admin/weekly/add", async (HttpContext context) =>
{
    var session = GetSessionForPost(context);
    if (session is null || string.IsNullOrWhiteSpace(session.Email))
    {
        return SeeOther("/account.html?status=session-expired");
    }

    var currentAdmin = await FindAccountAsync(session.Email);
    if (currentAdmin is null || !currentAdmin.IsAdmin)
    {
        return SeeOther("/account.html?status=admin-required");
    }

    if (!context.Request.HasFormContentType ||
        !context.Request.ContentType!.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
        !await HasValidCsrfAsync(context, session))
    {
        return SeeOther("/admin.html?status=weekly-invalid");
    }

    var form = await context.Request.ReadFormAsync(context.RequestAborted);
    var description = form["description"].ToString().Trim();
    var file = form.Files.GetFile("image");
    if (description.Length is < 1 or > 2000 ||
        file is null ||
        file.Length is < 1 or > MaximumWeeklyImageBytes)
    {
        return SeeOther("/admin.html?status=weekly-invalid");
    }

    await using var memoryStream = new MemoryStream((int)file.Length);
    await file.CopyToAsync(memoryStream, context.RequestAborted);
    var imageBytes = memoryStream.ToArray();
    var extension = DetectImageExtension(imageBytes);
    if (extension is null)
    {
        return SeeOther("/admin.html?status=weekly-invalid");
    }

    var bulletin = new WeeklyBulletin(
        Guid.NewGuid().ToString("N"),
        extension,
        description,
        DateTimeOffset.UtcNow);
    var newImagePath = Path.Combine(bulletinDirectory, bulletin.Id + "." + bulletin.Extension);
    await File.WriteAllBytesAsync(newImagePath, imageBytes, context.RequestAborted);

    List<WeeklyBulletin> removedBulletins;
    var imageCommitted = false;
    try
    {
        await bulletinLock.WaitAsync(context.RequestAborted);
        try
        {
            var updatedBulletins = bulletins
                .Append(bulletin)
                .OrderByDescending(item => item.CreatedAt)
                .Take(WeeklyBulletinLimit)
                .ToList();
            removedBulletins = bulletins
                .Where(item => !updatedBulletins.Any(updated => updated.Id == item.Id))
                .ToList();

            await SaveBulletinsAsync(updatedBulletins, context.RequestAborted);
            imageCommitted = true;
        }
        finally
        {
            bulletinLock.Release();
        }
    }
    finally
    {
        if (!imageCommitted)
        {
            File.Delete(newImagePath);
        }
    }

    foreach (var removedBulletin in removedBulletins)
    {
        var removedImagePath = Path.Combine(
            bulletinDirectory,
            removedBulletin.Id + "." + removedBulletin.Extension);
        if (File.Exists(removedImagePath))
        {
            try
            {
                File.Delete(removedImagePath);
            }
            catch (IOException exception)
            {
                app.Logger.LogWarning(exception, "Could not remove expired weekly bulletin image {ImagePath}.", removedImagePath);
            }
            catch (UnauthorizedAccessException exception)
            {
                app.Logger.LogWarning(exception, "Could not remove expired weekly bulletin image {ImagePath}.", removedImagePath);
            }
        }
    }

    return SeeOther("/admin.html?status=weekly-added");
}).RequireRateLimiting("form-posts");

app.Run();

IResult SeeOther(string location)
{
    return new SeeOtherResult(location);
}

async Task<Account?> FindAccountAsync(string? email)
{
    if (string.IsNullOrWhiteSpace(email))
    {
        return null;
    }

    await databaseLock.WaitAsync();
    try
    {
        return database.Users.FirstOrDefault(user =>
            string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase));
    }
    finally
    {
        databaseLock.Release();
    }
}

async Task<List<WeeklyBulletin>> GetBulletinsAsync()
{
    await bulletinLock.WaitAsync();
    try
    {
        return bulletins.ToList();
    }
    finally
    {
        bulletinLock.Release();
    }
}

async Task<WeeklyBulletin?> FindBulletinAsync(string id)
{
    await bulletinLock.WaitAsync();
    try
    {
        return bulletins.FirstOrDefault(bulletin => bulletin.Id == id);
    }
    finally
    {
        bulletinLock.Release();
    }
}

async Task SaveBulletinsAsync(
    List<WeeklyBulletin> updatedBulletins,
    CancellationToken cancellationToken)
{
    var json = JsonSerializer.Serialize(updatedBulletins, jsonOptions);
    await File.WriteAllTextAsync(temporaryBulletinsPath, json, Encoding.UTF8, cancellationToken);
    File.Move(temporaryBulletinsPath, bulletinsPath, true);
    bulletins = updatedBulletins;
}

string RenderBulletinSlides(IReadOnlyList<WeeklyBulletin> pageBulletins)
{
    if (pageBulletins.Count == 0)
    {
        return "<p class=\"bulletin-empty\">本周报刊暂未发布。</p>";
    }

    var slides = new StringBuilder();
    for (var index = 0; index < pageBulletins.Count; index++)
    {
        var bulletin = pageBulletins[index];
        slides.Append("<div id=\"bulletin-slide-")
            .Append(index)
            .Append(index == 0 ? "\" class=\"bulletin-slide bulletin-slide-active\">" : "\" class=\"bulletin-slide\">")
            .Append("<button type=\"button\" class=\"bulletin-image-button\" id=\"bulletin-open-")
            .Append(index)
            .Append("\" title=\"点击放大并查看报刊描述\">")
            .Append("<img src=\"/weekly-image/")
            .Append(bulletin.Id)
            .Append("\" alt=\"第 ")
            .Append(index + 1)
            .Append(" 期每周报刊\">")
            .Append("</button>")
            .Append("<div class=\"bulletin-hidden-description\" id=\"bulletin-description-")
            .Append(index)
            .Append("\">")
            .Append(HtmlEncoder.Default.Encode(bulletin.Description))
            .Append("</div></div>");
    }

    return slides.ToString();
}

string? DetectImageExtension(byte[] imageBytes)
{
    if (imageBytes.Length >= 8 &&
        imageBytes[0] == 0x89 &&
        imageBytes[1] == 0x50 &&
        imageBytes[2] == 0x4E &&
        imageBytes[3] == 0x47 &&
        imageBytes[4] == 0x0D &&
        imageBytes[5] == 0x0A &&
        imageBytes[6] == 0x1A &&
        imageBytes[7] == 0x0A)
    {
        return "png";
    }

    if (imageBytes.Length >= 3 &&
        imageBytes[0] == 0xFF &&
        imageBytes[1] == 0xD8 &&
        imageBytes[2] == 0xFF)
    {
        return "jpg";
    }

    if (imageBytes.Length >= 6 &&
        imageBytes[0] == (byte)'G' &&
        imageBytes[1] == (byte)'I' &&
        imageBytes[2] == (byte)'F' &&
        imageBytes[3] == (byte)'8' &&
        (imageBytes[4] == (byte)'7' || imageBytes[4] == (byte)'9') &&
        imageBytes[5] == (byte)'a')
    {
        return "gif";
    }

    return null;
}

string ContentTypeForExtension(string extension)
{
    return extension switch
    {
        "png" => "image/png",
        "jpg" => "image/jpeg",
        "gif" => "image/gif",
        _ => throw new InvalidDataException("The weekly bulletin image format is invalid.")
    };
}

bool IsValidBulletin(WeeklyBulletin bulletin)
{
    return Guid.TryParseExact(bulletin.Id, "N", out _) &&
        bulletin.Extension is "png" or "jpg" or "gif" &&
        bulletin.Description is { Length: >= 1 and <= 2000 };
}

string AdminBulletinMessage(string status)
{
    return status switch
    {
        "weekly-added" => "板报已发布。",
        "weekly-invalid" => "上传失败：请填写不超过2000字的描述，并上传不超过5MB的 JPG、PNG 或 GIF 图片。",
        _ => StatusMessage(status)
    };
}

AccountDatabase CloneDatabase()
{
    return new AccountDatabase
    {
        BootstrapUsed = database.BootstrapUsed,
        Users = database.Users.Select(user => new Account
        {
            Email = user.Email,
            Username = user.Username,
            PasswordSalt = user.PasswordSalt,
            PasswordHash = user.PasswordHash,
            IsAdmin = user.IsAdmin
        }).ToList()
    };
}

async Task CommitDatabaseAsync(AccountDatabase updatedDatabase, CancellationToken cancellationToken)
{
    var json = JsonSerializer.Serialize(updatedDatabase, jsonOptions);
    await File.WriteAllTextAsync(temporaryDataPath, json, Encoding.UTF8, cancellationToken);
    File.Move(temporaryDataPath, dataPath, true);
    database = updatedDatabase;
}

async Task<string> ReadPageAsync(string fileName)
{
    return await File.ReadAllTextAsync(Path.Combine(contentRoot, fileName), Encoding.UTF8);
}

UserSession? GetOrCreateSession(HttpContext context)
{
    var existing = GetExistingSession(context);
    if (existing is not null)
    {
        TouchSession(context, existing);
        return existing;
    }

    lock (sessionCreationLock)
    {
        existing = GetExistingSession(context);
        if (existing is not null)
        {
            TouchSession(context, existing);
            return existing;
        }

        if (sessions.Count >= MaximumTrackedSessions)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var activeSession in sessions)
            {
                if (activeSession.Value.ExpiresAt <= now)
                {
                    sessions.TryRemove(activeSession.Key, out _);
                }
            }

            if (sessions.Count >= MaximumTrackedSessions)
            {
                return null;
            }
        }

        var session = new UserSession(CreateToken(), CreateToken(), null, DateTimeOffset.UtcNow.AddHours(SessionLifetimeHours));
        sessions[session.Id] = session;
        SetSessionCookie(context, session.Id, session.ExpiresAt);
        return session;
    }
}

UserSession? GetExistingSession(HttpContext context)
{
    if (!context.Request.Cookies.TryGetValue(SessionCookieName, out var sessionId) ||
        sessionId.Length != 43 ||
        !sessions.TryGetValue(sessionId, out var session))
    {
        return null;
    }

    if (session.ExpiresAt <= DateTimeOffset.UtcNow)
    {
        sessions.TryRemove(sessionId, out _);
        return null;
    }

    return session;
}

UserSession? GetSessionForPost(HttpContext context)
{
    var session = GetExistingSession(context);
    if (session is not null)
    {
        TouchSession(context, session);
    }

    return session;
}

void TouchSession(HttpContext context, UserSession session)
{
    var refreshed = session with { ExpiresAt = DateTimeOffset.UtcNow.AddHours(SessionLifetimeHours) };
    sessions[session.Id] = refreshed;
    SetSessionCookie(context, refreshed.Id, refreshed.ExpiresAt);
}

void ReplaceSession(HttpContext context, string? email)
{
    if (context.Request.Cookies.TryGetValue(SessionCookieName, out var oldSessionId))
    {
        sessions.TryRemove(oldSessionId, out _);
    }

    var session = new UserSession(CreateToken(), CreateToken(), email, DateTimeOffset.UtcNow.AddHours(SessionLifetimeHours));
    sessions[session.Id] = session;
    SetSessionCookie(context, session.Id, session.ExpiresAt);
}

void RemoveSession(HttpContext context)
{
    if (context.Request.Cookies.TryGetValue(SessionCookieName, out var sessionId))
    {
        sessions.TryRemove(sessionId, out _);
    }

    context.Response.Cookies.Delete(SessionCookieName, new CookieOptions
    {
        HttpOnly = true,
        IsEssential = true,
        SameSite = SameSiteMode.Lax,
        Secure = context.Request.IsHttps || forceSecureCookies,
        Path = "/"
    });
}

void SetSessionCookie(HttpContext context, string sessionId, DateTimeOffset expiresAt)
{
    context.Response.Cookies.Append(SessionCookieName, sessionId, new CookieOptions
    {
        HttpOnly = true,
        IsEssential = true,
        SameSite = SameSiteMode.Lax,
        Secure = context.Request.IsHttps || forceSecureCookies,
        Expires = expiresAt,
        Path = "/"
    });
}

string GuestAccountForms(string csrfToken)
{
    var encodedToken = HtmlEncoder.Default.Encode(csrfToken);
    return $"""
        <div class="account-card">
            <h2>登录</h2>
            <form action="/login" method="post">
                <input type="hidden" name="csrf" value="{encodedToken}">
                <label for="login-email">邮箱</label>
                <input id="login-email" name="email" type="text" maxlength="254" autocomplete="email">
                <label for="login-password">密码</label>
                <input id="login-password" name="password" type="password" maxlength="128" autocomplete="current-password">
                <input class="form-button" type="submit" value="登录">
            </form>
        </div>
        <div class="account-card">
            <h2>注册账户</h2>
            <p>使用邮箱和密码注册。密码至少12位；邮箱目前不会收到验证邮件。</p>
            <form action="/register" method="post">
                <input type="hidden" name="csrf" value="{encodedToken}">
                <label for="register-username">用户名</label>
                <input id="register-username" name="username" type="text" maxlength="32" autocomplete="nickname">
                <label for="register-email">邮箱</label>
                <input id="register-email" name="email" type="text" maxlength="254" autocomplete="email">
                <label for="register-password">密码（至少12位）</label>
                <input id="register-password" name="password" type="password" maxlength="128" autocomplete="new-password">
                <label for="confirm-password">确认密码</label>
                <input id="confirm-password" name="confirmPassword" type="password" maxlength="128" autocomplete="new-password">
                <label for="setup-token">首位管理员激活码（普通注册留空）</label>
                <input id="setup-token" name="setupToken" type="password" maxlength="256" autocomplete="off">
                <input class="form-button" type="submit" value="注册">
            </form>
        </div>
        """;
}

string MemberAccountPanel(Account account, string csrfToken)
{
    var adminLink = account.IsAdmin ? "<p><a href=\"/admin.html\">打开管理员文档</a></p>" : string.Empty;
    return $"""
        <div class="account-card member-card">
            <h2>账户信息</h2>
            <p><strong>用户名：</strong>{HtmlEncoder.Default.Encode(account.Username)}</p>
            <p><strong>绑定邮箱：</strong>{HtmlEncoder.Default.Encode(account.Email)}</p>
            <p><strong>账户身份：</strong>{(account.IsAdmin ? "管理员" : "普通成员")}</p>
            {adminLink}
            <form action="/logout" method="post">
                <input type="hidden" name="csrf" value="{HtmlEncoder.Default.Encode(csrfToken)}">
                <input class="form-button secondary-button" type="submit" value="退出登录">
            </form>
        </div>
        <div class="account-card member-card">
            <h2>注销账户</h2>
            <p>注销后，账户资料和密码哈希将从本地账户文件中删除，操作无法撤销。</p>
            <form action="/delete-account" method="post">
                <input type="hidden" name="csrf" value="{HtmlEncoder.Default.Encode(csrfToken)}">
                <label for="delete-password">输入当前密码确认注销</label>
                <input id="delete-password" name="password" type="password" maxlength="128" autocomplete="current-password">
                <input class="form-button danger-button" type="submit" value="永久注销账户">
            </form>
        </div>
        """;
}

async Task WriteHtmlAsync(HttpContext context, string html)
{
    context.Response.ContentType = "text/html; charset=utf-8";
    await context.Response.WriteAsync(html, context.RequestAborted);
}

string StatusMessage(string status)
{
    return status switch
    {
        "register-ok" => "注册成功，已自动登录。",
        "register-invalid" => "请检查用户名、邮箱和密码；密码需为12至128个字符，且两次输入一致。",
        "register-email-exists" => "该邮箱已经注册。",
        "register-username-exists" => "该用户名已被使用。",
        "register-admin-setup" => "首位管理员邮箱需要使用有效的管理员激活码注册。",
        "login-ok" => "登录成功。",
        "login-failed" => "邮箱或密码不正确。",
        "session-expired" => "会话已过期，请刷新页面后重试。",
        "logout-ok" => "已退出登录。",
        "deleted-ok" => "账户已注销。",
        "delete-wrong-password" => "密码不正确，账户未注销。",
        "delete-last-admin" => "这是最后一位管理员，请先提升另一位管理员后再注销。",
        "admin-required" => "此页面仅供管理员访问。",
        "promote-ok" => "已将该用户设为管理员。",
        "promote-missing" => "找不到该用户名对应的账户。",
        "promote-already" => "该用户已经是管理员。",
        "weekly-added" => "板报已发布。",
        "weekly-invalid" => "板报上传失败，请检查图片格式、文件大小和事件描述。",
        _ => string.Empty
    };
}

async Task<bool> HasValidCsrfAsync(HttpContext context, UserSession session)
{
    var suppliedToken = context.Request.HasFormContentType
        ? (await context.Request.ReadFormAsync(context.RequestAborted))["csrf"].ToString()
        : string.Empty;
    return FixedTimeEquals(session.CsrfToken, suppliedToken);
}

bool VerifyPassword(Account? account, string password)
{
    var dummySalt = new byte[16];
    var salt = account is null ? dummySalt : Convert.FromBase64String(account.PasswordSalt);
    var expectedHash = account is null ? new byte[32] : Convert.FromBase64String(account.PasswordHash);
    var actualHash = HashPassword(password, salt);
    return CryptographicOperations.FixedTimeEquals(expectedHash, actualHash) && account is not null;
}

byte[] HashPassword(string password, byte[] salt)
{
    return Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations, HashAlgorithmName.SHA256, 32);
}

bool FixedTimeEquals(string expected, string supplied)
{
    var expectedBytes = Encoding.UTF8.GetBytes(expected);
    var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
    return expectedBytes.Length == suppliedBytes.Length &&
        CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes);
}

bool IsValidUsername(string username)
{
    return username.Length is >= 2 and <= 32 && !username.Any(char.IsControl);
}

bool IsValidEmail(string email)
{
    if (email.Length is < 3 or > 254 || email.Any(char.IsWhiteSpace))
    {
        return false;
    }

    try
    {
        return new MailAddress(email).Address.Equals(email, StringComparison.OrdinalIgnoreCase);
    }
    catch (FormatException)
    {
        return false;
    }
}

string NormalizeEmail(string email)
{
    return email.Trim().ToLowerInvariant();
}

string CreateToken()
{
    return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');
}

sealed class SeeOtherResult(string location) : IResult
{
    public Task ExecuteAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = location;
        return Task.CompletedTask;
    }
}

sealed class AccountDatabase
{
    public List<Account> Users { get; set; } = new();
    public bool BootstrapUsed { get; set; }
}

sealed class Account
{
    public string Email { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string PasswordSalt { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public bool IsAdmin { get; set; }
}

sealed record WeeklyBulletin(
    string Id,
    string Extension,
    string Description,
    DateTimeOffset CreatedAt);

sealed record UserSession(string Id, string CsrfToken, string? Email, DateTimeOffset ExpiresAt);
