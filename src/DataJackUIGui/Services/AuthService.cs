using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Web;
using DataJackUIGui.Models;

namespace DataJackUIGui.Services;

public class AuthService
{
    internal static string AuthFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DataJackUIGui", "auth.dat");

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _expiresAt;

    public string? DisplayName { get; private set; }
    public string? Username { get; private set; }
    public string? UserId { get; private set; }
    public string? Email { get; private set; }
    public string? AvatarUrl { get; private set; }
    public string? DiscordId { get; private set; }
    public string? Provider { get; private set; }

    public UserEntitlement CurrentEntitlement { get; private set; } = new();

    /// <summary>True when logged in as the software creator/owner (enforced and returned by server API).</summary>
    public bool IsOwner => CurrentEntitlement.EffectiveIsOwner ||
                           AppConfig.IsOwnerDiscordId(DiscordId) ||
                           AppConfig.IsOwnerDiscordId(UserId);

    public bool IsBanned => CurrentEntitlement.IsBanned;
    public bool IsAppAllowed(long appid) => IsOwner || CurrentEntitlement.IsAppAllowed(appid);

    /// <summary>True when a real (Discord) account is signed in. Guests have no session.</summary>
    public bool IsSignedIn => !string.IsNullOrEmpty(_refreshToken) || !string.IsNullOrEmpty(_accessToken);

    /// <summary>True when browsing as a guest (no account signed in).</summary>
    public bool IsGuest => !IsSignedIn;

    /// <summary>True when the signed-in session is a Discord bot placeholder account
    /// (email @bot.lua.tools) rather than a full linked lua.tools account.</summary>
    public bool IsBotProvisioned =>
        IsSignedIn && Email?.EndsWith(AppConfig.BotAccountEmailDomain, StringComparison.OrdinalIgnoreCase) == true;

    public event Action? AuthStateChanged;

    // ── Session restore ─────────────────────────────────────────────

    /// <summary>
    /// Restore a persisted session if one exists. Guests have no session and simply
    /// browse with the public endpoints. Returns true when an account is signed in.
    /// </summary>
    public async Task<bool> InitializeAsync()
    {
        StoredAuth? stored = LoadStored();
        if (stored is null || (string.IsNullOrEmpty(stored.RefreshToken) && string.IsNullOrEmpty(stored.AccessToken))) return false;

        _accessToken = stored.AccessToken;
        _refreshToken = stored.RefreshToken;
        _expiresAt = stored.ExpiresAt;
        Username = stored.Username;
        DisplayName = stored.Username;
        UserId = stored.UserId;
        AvatarUrl = stored.AvatarUrl;
        Email = null;
        DiscordId = stored.DiscordId;
        Provider = stored.Provider;

        // Immediately sync UI with restored cached credentials
        NotifyAuthStateChanged();

        bool isOtp = string.Equals(Provider, "otp", StringComparison.OrdinalIgnoreCase);

        // Token still comfortably valid → verify (with auto-refresh fallback if expired early)
        if (_expiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
        {
            try
            {
                bool inServer = await VerifyServerMembershipAsync();
                if (!inServer) return false;
                if (string.IsNullOrEmpty(DiscordId))
                    await RefreshEntitlementsAsync();
            }
            catch
            {
                // Network glitch during membership verification: preserve session
            }
            NotifyAuthStateChanged();
            return true;
        }
        if (string.IsNullOrEmpty(_refreshToken))
        {
            ClearSession();
            NotifyAuthStateChanged();
            return false;
        }
        try
        {
            if (!isOtp)
            {
                await RefreshAsync();
            }
            try
            {
                bool inServer = await VerifyServerMembershipAsync();
                if (!inServer) return false;
            }
            catch
            {
                // Network glitch during membership verification: preserve session
            }
            NotifyAuthStateChanged();
            return true;
        }
        catch (HttpRequestException)
        {
            // Network connection failure or transient 5xx during app startup: preserve session
            NotifyAuthStateChanged();
            return true;
        }
        catch (TaskCanceledException)
        {
            // Network timeout during app startup: preserve session
            NotifyAuthStateChanged();
            return true;
        }
        catch (Exception ex)
        {
            // Only clear session on definitive auth revocation/expiration
            Debug.WriteLine($"[AuthService] Auth refresh failed: {ex.Message}");
            ClearSession(); // revoked/expired. Fall back to guest
            NotifyAuthStateChanged();
            return false;
        }
    }

    private bool IsGoogleSession()
    {
        if (string.Equals(Provider, "google", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(Provider, "discord", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Provider, "otp", StringComparison.OrdinalIgnoreCase)) return false;
        return string.IsNullOrEmpty(DiscordId) &&
               ((_accessToken?.StartsWith("ya29.", StringComparison.Ordinal) ?? false) ||
                (_refreshToken?.StartsWith("1//", StringComparison.Ordinal) ?? false) ||
                !(_accessToken?.StartsWith("eyJ", StringComparison.Ordinal) ?? false));
    }

    /// <summary>
    /// Check if the numeric Discord User ID matches the expected user, and if they are a member of the required server.
    private string? _cachedClientId;

    public async Task<string> GetDiscordClientIdAsync(CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(_cachedClientId)) return _cachedClientId;
        try
        {
            var res = await _http.GetAsync($"{AppConfig.DiscordAuthWorkerUrl.Replace("/api/login", "")}/api/config", ct);
            if (res.IsSuccessStatusCode)
            {
                string json = await res.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("client_id", out var idProp))
                {
                    _cachedClientId = idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : idProp.ToString();
                    if (!string.IsNullOrEmpty(_cachedClientId)) return _cachedClientId;
                }
            }
        }
        catch { /* best effort fallback */ }
        return AppConfig.DiscordClientId;
    }

    /// <summary>
    /// Check server membership and user identity via Cloudflare Auth Worker Edge.
    /// If the numeric ID changed or the user left the required server, logs them out automatically.
    /// </summary>
    public Task<bool> VerifyServerMembershipAsync(CancellationToken ct = default) =>
        VerifyServerMembershipAsync(allowRefreshRetry: true, ct);

    private async Task<bool> VerifyServerMembershipAsync(bool allowRefreshRetry, CancellationToken ct)
    {
        if (!IsSignedIn || string.IsNullOrEmpty(_accessToken))
            return false;

        bool isGoogle = IsGoogleSession();

        try
        {
            var verifyPayload = isGoogle
                ? JsonSerializer.Serialize(new { access_token = _accessToken, user_id = UserId, provider = "google" })
                : JsonSerializer.Serialize(new { access_token = _accessToken, discord_id = DiscordId, provider = "discord" });

            var verifyReq = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.DiscordAuthWorkerUrl.Replace("/api/login", "")}/api/verify")
            {
                Content = new StringContent(verifyPayload, Encoding.UTF8, "application/json")
            };

            var res = await _http.SendAsync(verifyReq, ct);
            if (!res.IsSuccessStatusCode)
            {
                int code = (int)res.StatusCode;
                if (code >= 500 || code == 429)
                {
                    return true;
                }
                if (allowRefreshRetry && !string.IsNullOrEmpty(_refreshToken) && !string.Equals(Provider, "otp", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await RefreshAsync();
                        return await VerifyServerMembershipAsync(allowRefreshRetry: false, ct);
                    }
                    catch (HttpRequestException) { return true; }
                    catch (TaskCanceledException) { return true; }
                    catch { /* definitive refresh failure -> fall through to SignOut */ }
                }
                SignOut();
                return false;
            }

            string json = await res.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            bool valid = root.TryGetProperty("valid", out var validProp) && validProp.GetBoolean();
            if (!valid)
            {
                string? reason = root.TryGetProperty("reason", out var rProp) && rProp.ValueKind == JsonValueKind.String ? rProp.GetString() : null;
                bool hardRejection = reason is "not_in_server" or "user_mismatch";
                if (!hardRejection && allowRefreshRetry && !string.IsNullOrEmpty(_refreshToken) && !string.Equals(Provider, "otp", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await RefreshAsync();
                        return await VerifyServerMembershipAsync(allowRefreshRetry: false, ct);
                    }
                    catch (HttpRequestException) { return true; }
                    catch (TaskCanceledException) { return true; }
                    catch { /* definitive refresh failure -> fall through to SignOut */ }
                }
                SignOut();
                return false;
            }

            if (!isGoogle && root.TryGetProperty("user_id", out var userIdProp))
            {
                string? newDiscordId = userIdProp.ValueKind == JsonValueKind.String ? userIdProp.GetString() : userIdProp.ToString();
                if (!string.IsNullOrEmpty(newDiscordId) && newDiscordId != DiscordId)
                {
                    DiscordId = newDiscordId;
                    SaveStored(new StoredAuth
                    {
                        RefreshToken = _refreshToken ?? "",
                        AccessToken = _accessToken ?? "",
                        ExpiresAt = _expiresAt,
                        Username = Username,
                        UserId = UserId,
                        AvatarUrl = AvatarUrl,
                        DiscordId = DiscordId,
                        Provider = Provider ?? "discord",
                    });
                }
            }

            if (root.TryGetProperty("is_owner", out var isOwnerProp) && (isOwnerProp.ValueKind == JsonValueKind.True || isOwnerProp.ValueKind == JsonValueKind.False))
            {
                bool isOwner = isOwnerProp.GetBoolean();
                string tier = root.TryGetProperty("tier", out var tierProp) && tierProp.ValueKind == JsonValueKind.String ? tierProp.GetString() ?? "single" : "single";
                bool isBanned = root.TryGetProperty("is_banned", out var bannedProp) && bannedProp.ValueKind == JsonValueKind.True;
                CurrentEntitlement = new UserEntitlement
                {
                    DiscordId = DiscordId ?? "",
                    IsOwner = isOwner,
                    IsBanned = isBanned,
                    Tier = isOwner ? "premium" : tier
                };
            }

            await RefreshEntitlementsAsync(ct);

            return true;
        }
        catch
        {
            // Network glitch: preserve session
            return true;
        }
    }

    /// <summary>
    /// Refresh user entitlement profile from server API.
    /// </summary>
    public async Task RefreshEntitlementsAsync(CancellationToken ct = default)
    {
        if (!IsSignedIn || string.IsNullOrEmpty(_accessToken))
            return;

        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{AppConfig.ApiBaseUrl}/api/entitlements");
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _accessToken);
            var res = await _http.SendAsync(req, ct);
            if (res.IsSuccessStatusCode)
            {
                string json = await res.Content.ReadAsStringAsync(ct);
                var ent = JsonSerializer.Deserialize<UserEntitlement>(json);
                if (ent is not null)
                {
                    CurrentEntitlement = ent;
                    NotifyAuthStateChanged();
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AuthService] RefreshEntitlementsAsync error: {ex.Message}");
        }
    }

    public const string GoogleClientId = "719548187884-ps8i4gss2gon2u6bfndjh8uc3iqn0i7k.apps.googleusercontent.com";

    // ── Interactive sign-in ─────────────────────────────────────────

    /// <summary>
    /// Sign in using 6-digit OTP generated via Netrunner Web Auth node (auth.netrunnergames.workers.dev).
    /// </summary>
    public async Task SignInWithOtpAsync(string otpCode, CancellationToken ct = default)
    {
        string cleanOtp = (otpCode ?? "").Trim();
        if (cleanOtp.Length != 6)
            throw new AuthException("Please enter all 6 digits of the OTP code.");

        string machineId = GetMachineId();

        var req = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.AuthWorkerUrl}/api/auth/otp/verify")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { otp = cleanOtp, machine_id = machineId }),
                Encoding.UTF8, "application/json")
        };

        var res = await _http.SendAsync(req, ct);
        string body = await res.Content.ReadAsStringAsync(ct);

        if (!res.IsSuccessStatusCode)
        {
            try
            {
                using var errDoc = JsonDocument.Parse(body);
                if (errDoc.RootElement.TryGetProperty("error", out var errProp))
                    throw new AuthException(errProp.GetString() ?? "Invalid OTP code.");
            }
            catch (AuthException) { throw; }
            catch { }
            throw new AuthException($"Verification failed: {body}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string accessToken = root.TryGetProperty("access_token", out var atProp) ? atProp.GetString() ?? "" : "";
        string refreshToken = root.TryGetProperty("refresh_token", out var rtProp) ? rtProp.GetString() ?? "" : accessToken;

        if (string.IsNullOrEmpty(accessToken))
            throw new AuthException("Invalid token response from Netrunner auth node.");

        string? uName = null;
        string? uId = null;
        string tier = "single";
        bool isBanned = false;

        if (root.TryGetProperty("user", out var uObj) && uObj.ValueKind == JsonValueKind.Object)
        {
            if (uObj.TryGetProperty("username", out var unProp)) uName = unProp.GetString();
            if (uObj.TryGetProperty("id", out var idProp)) uId = idProp.GetString();
            if (uObj.TryGetProperty("tier", out var tierProp)) tier = tierProp.GetString() ?? "single";
            if (uObj.TryGetProperty("is_banned", out var banProp)) isBanned = banProp.GetBoolean();
        }

        _accessToken = accessToken;
        _refreshToken = refreshToken;
        _expiresAt = DateTimeOffset.UtcNow.AddDays(30);
        DisplayName = uName ?? "Netrunner Operator";
        Username = uName ?? "Netrunner Operator";
        UserId = uId ?? Guid.NewGuid().ToString("N");
        DiscordId = null;
        Provider = "otp";

        CurrentEntitlement = new UserEntitlement
        {
            DiscordId = "",
            Tier = tier,
            IsOwner = false,
            IsBanned = isBanned
        };

        SaveStored(new StoredAuth
        {
            RefreshToken = _refreshToken,
            AccessToken = _accessToken,
            ExpiresAt = _expiresAt,
            Username = Username,
            UserId = UserId,
            AvatarUrl = null,
            DiscordId = null,
            Provider = "otp",
        });

        await RefreshEntitlementsAsync(ct);
        NotifyAuthStateChanged();
    }

    /// <summary>
    /// Native Discord Desktop IPC sign-in with automatic browser OAuth fallback.
    /// </summary>
    public async Task SignInAsync(CancellationToken ct = default)
    {
        try
        {
            // 1. Try local Discord Desktop Client via IPC
            string code = await GetDiscordIpcCodeAsync(ct);

            // 2. Exchange code with Worker for session
            await ExchangeCodeForSessionAsync(code, null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AuthException)
        {
            // Fall back to browser-based Discord OAuth if IPC fails or Discord desktop isn't running
            await SignInWithDiscordBrowserAsync(ct);
        }
    }

    /// <summary>
    /// Browser-based Discord OAuth sign-in using local callback listener (http://localhost:53789/callback).
    /// </summary>
    public async Task SignInWithDiscordBrowserAsync(CancellationToken ct = default)
    {
        string clientId = await GetDiscordClientIdAsync(ct);
        if (string.IsNullOrEmpty(clientId)) clientId = AppConfig.DiscordClientId;

        using var listener = new HttpListener();
        listener.Prefixes.Add(AppConfig.OAuthCallbackUrl.TrimEnd('/') + "/");
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            throw new AuthException($"Could not start local listener for Discord browser auth: {ex.Message}");
        }

        string authUrl = "https://discord.com/oauth2/authorize?" +
            $"client_id={Uri.EscapeDataString(clientId)}&" +
            $"redirect_uri={Uri.EscapeDataString(AppConfig.OAuthCallbackUrl)}&" +
            "response_type=code&" +
            "scope=identify%20email%20guilds";

        Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });

        string code = await WaitForCallbackAsync(listener, ct);
        await ExchangeCodeForSessionAsync(code, AppConfig.OAuthCallbackUrl, ct);
    }

    /// <summary>
    /// Interactive sign-in with Google OAuth 2.0 PKCE flow in default browser.
    /// </summary>
    public async Task SignInWithGoogleAsync(CancellationToken ct = default)
    {
        int port = GetRandomPort();
        string redirectUri = $"http://127.0.0.1:{port}/oauth2callback/";
        string verifier = CreateCodeVerifier();
        string challenge = CreateCodeChallenge(verifier);

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            throw new AuthException($"Could not start local listener for Google auth: {ex.Message}");
        }

        string authUrl = "https://accounts.google.com/o/oauth2/v2/auth?" +
            $"client_id={Uri.EscapeDataString(GoogleClientId)}&" +
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}&" +
            "response_type=code&" +
            "scope=https%3A%2F%2Fwww.googleapis.com%2Fauth%2Fuserinfo.email%20https%3A%2F%2Fwww.googleapis.com%2Fauth%2Fuserinfo.profile%20openid&" +
            $"code_challenge={challenge}&code_challenge_method=S256&" +
            "access_type=offline&prompt=consent";

        SteamService.OpenUrl(authUrl);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

        string authCode;
        try
        {
            while (true)
            {
                var context = await listener.GetContextAsync().WaitAsync(timeoutCts.Token);
                string? code = HttpUtility.ParseQueryString(context.Request.Url?.Query ?? "").Get("code");
                string? error = HttpUtility.ParseQueryString(context.Request.Url?.Query ?? "").Get("error");

                if (code is null && error is null)
                {
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    continue;
                }

                bool ok = code is not null;
                byte[] page = Encoding.UTF8.GetBytes(ResultPage(ok, error));
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.ContentLength64 = page.Length;
                await context.Response.OutputStream.WriteAsync(page, timeoutCts.Token);
                context.Response.Close();

                if (!ok) throw new AuthException(error ?? "Google authorization was cancelled.");
                authCode = code!;
                break;
            }
        }
        catch (OperationCanceledException)
        {
            throw new AuthException("Google authorization timed out.");
        }
        finally
        {
            try { listener.Stop(); } catch { }
        }

        // Exchange code for tokens via backend proxy (keeps Google Client Secret secure)
        var exchangePayload = new
        {
            client_id = GoogleClientId,
            code = authCode,
            code_verifier = verifier,
            redirect_uri = redirectUri
        };
        var tokenReq = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.AuthWorkerUrl}/api/auth/google/exchange")
        {
            Content = new StringContent(JsonSerializer.Serialize(exchangePayload), Encoding.UTF8, "application/json")
        };

        var tokenRes = await _http.SendAsync(tokenReq, ct);
        string tokenJson = await tokenRes.Content.ReadAsStringAsync(ct);
        if (!tokenRes.IsSuccessStatusCode)
            throw new AuthException($"Google token exchange failed: {tokenJson}");

        using var doc = JsonDocument.Parse(tokenJson);
        var root = doc.RootElement;
        string accessToken = root.TryGetProperty("access_token", out var atProp) ? atProp.GetString() ?? "" : "";
        string refreshToken = root.TryGetProperty("refresh_token", out var rtProp) ? rtProp.GetString() ?? "" : accessToken;
        int expiresIn = root.TryGetProperty("expires_in", out var expProp) && expProp.TryGetInt32(out int exp) ? exp : 3600;

        if (string.IsNullOrEmpty(accessToken))
            throw new AuthException("Invalid token response from Google.");

        // Fetch user profile from response or fallback to userinfo endpoint
        string? userEmail = null;
        string? userName = null;
        string? userPicture = null;
        string? userId = null;

        if (root.TryGetProperty("user", out var uObj))
        {
            if (uObj.TryGetProperty("id", out var uid)) userId = uid.GetString();
            if (uObj.TryGetProperty("email", out var uem)) userEmail = uem.GetString();
            if (uObj.TryGetProperty("name", out var unm)) userName = unm.GetString();
            if (uObj.TryGetProperty("picture", out var upic)) userPicture = upic.GetString();
        }

        if (string.IsNullOrEmpty(userId))
        {
            try
            {
                var userReq = new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/oauth2/v2/userinfo");
                userReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
                var userRes = await _http.SendAsync(userReq, ct);
                if (userRes.IsSuccessStatusCode)
                {
                    string userBody = await userRes.Content.ReadAsStringAsync(ct);
                    using var userDoc = JsonDocument.Parse(userBody);
                    var uRoot = userDoc.RootElement;
                    if (uRoot.TryGetProperty("id", out var idProp)) userId = idProp.GetString();
                    if (uRoot.TryGetProperty("email", out var emailProp)) userEmail = emailProp.GetString();
                    if (uRoot.TryGetProperty("name", out var nameProp)) userName = nameProp.GetString();
                    if (uRoot.TryGetProperty("picture", out var picProp)) userPicture = picProp.GetString();
                }
            }
            catch { }
        }

        _accessToken = accessToken;
        _refreshToken = !string.IsNullOrEmpty(refreshToken) ? refreshToken : accessToken;
        _expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
        DisplayName = userName ?? userEmail ?? "Google User";
        Username = userName ?? (userEmail?.Contains('@') == true ? userEmail.Split('@')[0] : userEmail) ?? "Google User";
        UserId = userId ?? userEmail ?? Guid.NewGuid().ToString("N");
        Email = userEmail;
        AvatarUrl = userPicture;
        DiscordId = null;
        Provider = "google";

        CurrentEntitlement = new UserEntitlement
        {
            DiscordId = "",
            Tier = "single",
            IsOwner = false,
            IsBanned = false
        };

        SaveStored(new StoredAuth
        {
            RefreshToken = _refreshToken,
            AccessToken = _accessToken,
            ExpiresAt = _expiresAt,
            Username = Username,
            UserId = UserId,
            AvatarUrl = AvatarUrl,
            DiscordId = DiscordId,
            Provider = "google",
        });

        NotifyAuthStateChanged();
    }

    /// <summary>
    /// Exchange an OAuth authorization code (from Discord IPC or datajackui:// protocol URL) for a session via Cloudflare Auth Worker.
    /// </summary>
    public async Task ExchangeCodeForSessionAsync(string code, string? redirectUri = null, CancellationToken ct = default)
    {
        object payload = string.IsNullOrEmpty(redirectUri)
            ? new { code }
            : new { code, redirect_uri = redirectUri };

        var req = new HttpRequestMessage(HttpMethod.Post, AppConfig.DiscordAuthWorkerUrl)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8, "application/json"),
        };

        var res = await _http.SendAsync(req, ct);
        string body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new AuthException($"Auth exchange failed: {body}");

        var session = JsonSerializer.Deserialize<AuthSession>(body)
               ?? throw new AuthException("Invalid session returned from auth worker.");

        ApplySession(session);
        await RefreshEntitlementsAsync(ct);
        NotifyAuthStateChanged();
    }

    private async Task<string> GetDiscordIpcCodeAsync(CancellationToken ct)
    {
        string clientId = await GetDiscordClientIdAsync(ct);
        if (string.IsNullOrEmpty(clientId)) clientId = "1553794813411721216";

        NamedPipeClientStream? pipe = null;
        for (int i = 0; i < 10; i++)
        {
            var p = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await p.ConnectAsync(1000, ct);
                pipe = p;
                break;
            }
            catch
            {
                p.Dispose();
            }
        }

        if (pipe is null)
            throw new AuthException("Could not connect to Discord. Is the Discord desktop app running?");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(3));

        using (pipe)
        {
            try
            {
                // 1. Send Handshake (Opcode 0)
                await SendIpcMessageAsync(pipe, 0, JsonSerializer.Serialize(new { v = 1, client_id = clientId }), cts.Token);

                // Read Handshake response (READY)
                await ReadIpcMessageAsync(pipe, cts.Token);

                // 2. Send Authorize (Opcode 1)
                var authorizePayload = JsonSerializer.Serialize(new
                {
                    cmd = "AUTHORIZE",
                    args = new
                    {
                        client_id = clientId,
                        scopes = new[] { "identify", "email", "guilds" },
                    },
                    nonce = Guid.NewGuid().ToString("N")
                });

                await SendIpcMessageAsync(pipe, 1, authorizePayload, cts.Token);

                // 3. Read Authorize response
                while (!cts.Token.IsCancellationRequested)
                {
                    var response = await ReadIpcMessageAsync(pipe, cts.Token);
                    PluginLog.Log($"[Discord IPC] Received Opcode {response.Opcode}: {response.Payload}");

                    using var doc = JsonDocument.Parse(response.Payload);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("evt", out var evt) && evt.ValueKind == JsonValueKind.String && evt.GetString() == "ERROR")
                    {
                        string errMsg = "Unknown error";
                        int errCode = 0;
                        if (root.TryGetProperty("data", out var errData) && errData.ValueKind == JsonValueKind.Object)
                        {
                            if (errData.TryGetProperty("message", out var errMsgProp) && errMsgProp.ValueKind == JsonValueKind.String)
                                errMsg = errMsgProp.GetString() ?? errMsg;
                            if (errData.TryGetProperty("code", out var errCodeProp) && errCodeProp.TryGetInt32(out var ec))
                                errCode = ec;
                        }
                        throw new AuthException(errCode != 0 ? $"Discord Auth Error ({errCode}): {errMsg}" : $"Discord Auth Error: {errMsg}");
                    }

                    if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                        data.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String)
                    {
                        var authCode = codeElement.GetString();
                        if (!string.IsNullOrEmpty(authCode))
                            return authCode;
                    }

                    if (root.TryGetProperty("code", out var rootCode) && rootCode.ValueKind == JsonValueKind.String)
                    {
                        var authCode = rootCode.GetString();
                        if (!string.IsNullOrEmpty(authCode))
                            return authCode;
                    }
                }

                throw new AuthException("Timed out waiting for Discord authorization.");
            }
            catch (OperationCanceledException)
            {
                throw new AuthException("Timed out waiting for Discord authorization.");
            }
            catch (EndOfStreamException)
            {
                throw new AuthException("Discord closed the authorization pipe. Please ensure Discord is running and try again.");
            }
            catch (IOException ex)
            {
                throw new AuthException($"Discord pipe communication error: {ex.Message}");
            }
        }
    }

    private static async Task SendIpcMessageAsync(NamedPipeClientStream pipe, int opcode, string payload, CancellationToken ct)
    {
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);
        byte[] buffer = new byte[8 + payloadBytes.Length];

        BitConverter.GetBytes(opcode).CopyTo(buffer, 0);
        BitConverter.GetBytes(payloadBytes.Length).CopyTo(buffer, 4);
        payloadBytes.CopyTo(buffer, 8);

        await pipe.WriteAsync(buffer, ct);
        await pipe.FlushAsync(ct);
    }

    private static async Task<(int Opcode, string Payload)> ReadIpcMessageAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        byte[] header = new byte[8];
        int read = await pipe.ReadAtLeastAsync(header, 8, false, ct);
        if (read < 8) throw new EndOfStreamException();

        int opcode = BitConverter.ToInt32(header, 0);
        int length = BitConverter.ToInt32(header, 4);

        byte[] payloadBytes = new byte[length];
        read = await pipe.ReadAtLeastAsync(payloadBytes, length, false, ct);
        if (read < length) throw new EndOfStreamException();

        return (opcode, Encoding.UTF8.GetString(payloadBytes));
    }

    private static async Task<string> WaitForCallbackAsync(HttpListener listener, CancellationToken ct)
    {
        // 5 minute window for the user to complete the browser flow
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        while (true)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new AuthException(Resources.Strings.Auth_Err_Timeout);
            }

            string? code = HttpUtility.ParseQueryString(ctx.Request.Url?.Query ?? "").Get("code");
            string? error = HttpUtility.ParseQueryString(ctx.Request.Url?.Query ?? "").Get("error_description");

            if (code is null && error is null)
            {
                // Favicon or stray request: ignore and keep waiting
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            bool ok = code is not null;
            byte[] page = Encoding.UTF8.GetBytes(ResultPage(ok, error));
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = page.Length;
            await ctx.Response.OutputStream.WriteAsync(page, timeout.Token);
            ctx.Response.Close();

            if (!ok) throw new AuthException(error ?? "Sign-in was denied.");
            return code!;
        }
    }

    private async Task<AuthSession> ExchangeCodeAsync(string code, string verifier, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.AuthWorkerUrl}/auth/v1/token?grant_type=pkce")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { auth_code = code, code_verifier = verifier }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("apikey", AppConfig.AuthAnonKey);

        var res = await _http.SendAsync(req, ct);
        string body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new AuthException(string.Format(Resources.Strings.Auth_Err_TokenExchangeFailed, (int)res.StatusCode, body));

        return JsonSerializer.Deserialize<AuthSession>(body)
               ?? throw new AuthException(Resources.Strings.Auth_Err_TokenExchangeEmpty);
    }

    // ── Token access / refresh ──────────────────────────────────────

    /// <summary>Returns a valid access token, refreshing first when close to expiry. Throws for guests.</summary>
    public async Task<string> GetValidAccessTokenAsync()
    {
        if (string.IsNullOrEmpty(_refreshToken) && string.IsNullOrEmpty(_accessToken))
            throw new AuthException(Resources.Strings.Auth_Err_NotSignedIn);

        if (_expiresAt <= DateTimeOffset.UtcNow.AddMinutes(2) && !string.IsNullOrEmpty(_refreshToken))
        {
            await _refreshLock.WaitAsync();
            try
            {
                if (_expiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
                    await RefreshAsync();
            }
            finally
            {
                _refreshLock.Release();
            }
        }
        return _accessToken!;
    }

    private async Task RefreshAsync()
    {
        if (string.Equals(Provider, "otp", StringComparison.OrdinalIgnoreCase))
            return;

        if (IsGoogleSession() && !string.IsNullOrEmpty(_refreshToken))
        {
            var googleRefreshReq = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.AuthWorkerUrl}/api/auth/google/refresh")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { client_id = GoogleClientId, refresh_token = _refreshToken }),
                    Encoding.UTF8, "application/json")
            };
            var googleRefreshRes = await _http.SendAsync(googleRefreshReq);
            if (!googleRefreshRes.IsSuccessStatusCode)
            {
                int code = (int)googleRefreshRes.StatusCode;
                if (code >= 500 || code == 429)
                    throw new HttpRequestException($"Transient Google refresh error: HTTP {code}");
                throw new AuthException($"Google token refresh failed ({code}).");
            }

            string gBody = await googleRefreshRes.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(gBody);
            var root = doc.RootElement;
            if (!root.TryGetProperty("access_token", out var atProp) || string.IsNullOrEmpty(atProp.GetString()))
                throw new AuthException("Google token refresh returned no access token.");

            _accessToken = atProp.GetString();
            int exp = root.TryGetProperty("expires_in", out var expProp) && expProp.TryGetInt32(out int e) ? e : 3600;
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(exp);
            if (root.TryGetProperty("refresh_token", out var rtProp) && !string.IsNullOrEmpty(rtProp.GetString()))
                _refreshToken = rtProp.GetString();
            Provider = "google";

            SaveStored(new StoredAuth
            {
                RefreshToken = _refreshToken!,
                AccessToken = _accessToken!,
                ExpiresAt = _expiresAt,
                Username = Username,
                UserId = UserId,
                AvatarUrl = AvatarUrl,
                DiscordId = null,
                Provider = "google",
            });
            return;
        }

        var req = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.AuthWorkerUrl}/auth/v1/token?grant_type=refresh_token")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { refresh_token = _refreshToken }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("apikey", AppConfig.AuthAnonKey);

        var res = await _http.SendAsync(req);
        string body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
        {
            int code = (int)res.StatusCode;
            if (code >= 500 || code == 429)
                throw new HttpRequestException($"Transient Discord refresh error: HTTP {code}");
            throw new AuthException(string.Format(Resources.Strings.Auth_Err_RefreshFailed, code));
        }

        var session = JsonSerializer.Deserialize<AuthSession>(body)
                      ?? throw new AuthException(Resources.Strings.Auth_Err_RefreshEmpty);
        ApplySession(session);
    }

    /// <summary>Sign out of the account and return to guest browsing (app stays usable).</summary>
    public void SignOut()
    {
        ClearSession();
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\DataJackUI");
            key?.SetValue("OnboardingComplete", 0, Microsoft.Win32.RegistryValueKind.DWord);
        }
        catch { }
        NotifyAuthStateChanged();
    }

    public void NotifyAuthStateChanged()
    {
        if (AuthStateChanged is null) return;
        foreach (var handler in AuthStateChanged.GetInvocationList())
        {
            try
            {
                if (System.Windows.Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
                {
                    dispatcher.Invoke(() => handler.DynamicInvoke());
                }
                else
                {
                    handler.DynamicInvoke();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AuthService] AuthStateChanged error: {ex}");
            }
        }
    }

    // ── Internals ───────────────────────────────────────────────────

    private void ApplySession(AuthSession session)
    {
        _accessToken = session.AccessToken;
        _refreshToken = session.RefreshToken;
        _expiresAt = DateTimeOffset.UtcNow.AddSeconds(session.ExpiresIn);

        if (session.User is not null)
        {
            var meta = session.User.Metadata;
            DisplayName = meta?.CustomClaims?.GlobalName ?? meta?.FullName ?? meta?.Name ?? session.User.Email;
            Username = meta?.UserName ?? meta?.CustomClaims?.PreferredUsername ?? meta?.Name ?? (session.User.Email?.Contains('@') == true ? session.User.Email.Split('@')[0] : session.User.Email);
            UserId = session.User.Id ?? DiscordId ?? "";
            Email = session.User.Email;
            AvatarUrl = meta?.AvatarUrl;
            DiscordId = meta?.ProviderId ?? meta?.Sub ?? (!string.IsNullOrEmpty(session.User.Id) ? session.User.Id : DiscordId);
        }
        Provider = "discord";

        SaveStored(new StoredAuth
        {
            RefreshToken = _refreshToken,
            AccessToken = _accessToken,
            ExpiresAt = _expiresAt,
            Username = Username,
            UserId = UserId,
            AvatarUrl = AvatarUrl,
            DiscordId = DiscordId,
            Provider = "discord",
        });
    }

    private void ClearSession()
    {
        _accessToken = null;
        _refreshToken = null;
        _expiresAt = default;
        DisplayName = Username = UserId = Email = AvatarUrl = DiscordId = Provider = null;
        try { File.Delete(AuthFile); } catch { /* best effort */ }
    }

    private const byte PayloadVersion = 0x01;
    private static readonly byte[] AppSalt = "DataJackUI.SecureVault.v1"u8.ToArray();
    private static readonly byte[] DpapiInfo = "DataJackUI.DpapiEntropy.v1"u8.ToArray();

    public static string GetMachineId()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            string? guid = key?.GetValue("MachineGuid")?.ToString();
            if (!string.IsNullOrWhiteSpace(guid)) return guid;
        }
        catch { }
        return Environment.MachineName;
    }

    private static byte[] GetMachineKey()
    {
        var sb = new StringBuilder();
        sb.Append(Environment.MachineName).Append('|');
        sb.Append(Environment.UserName).Append('|');
        sb.Append(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Append('|');
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            sb.Append(key?.GetValue("MachineGuid")?.ToString()).Append('|');
        }
        catch { }
        try
        {
            sb.Append(System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value).Append('|');
        }
        catch { }

        byte[] ikm = Encoding.UTF8.GetBytes(sb.ToString());
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, AppSalt, "DataJackUI.MachineKey"u8.ToArray());
    }

    private static byte[] GetDpapiEntropy()
    {
        byte[] key = GetMachineKey();
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, AppSalt, DpapiInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    internal static StoredAuth? LoadStored()
    {
        try
        {
            if (!File.Exists(AuthFile)) return null;
            byte[] fileBytes = File.ReadAllBytes(AuthFile);
            if (fileBytes.Length == 0) return null;

            byte[]? payload = null;
            byte[] entropy = GetDpapiEntropy();
            bool isLegacy = false;

            try
            {
                payload = ProtectedData.Unprotect(fileBytes, entropy, DataProtectionScope.CurrentUser);
            }
            catch
            {
                // Fall back to legacy plain DPAPI (unprotect with null entropy)
                try
                {
                    payload = ProtectedData.Unprotect(fileBytes, null, DataProtectionScope.CurrentUser);
                    isLegacy = true;
                }
                catch
                {
                    return null;
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(entropy);
            }

            if (payload is null || payload.Length == 0) return null;

            if (isLegacy || payload[0] != PayloadVersion)
            {
                // Legacy plain JSON payload from prior versions
                var legacyAuth = JsonSerializer.Deserialize<StoredAuth>(payload);
                if (legacyAuth is not null)
                {
                    // Migrate immediately to machine-bound AES-GCM + DPAPI
                    SaveStored(legacyAuth);
                }
                return legacyAuth;
            }

            // Modern format: [Version (1B)] + [Nonce (12B)] + [Tag (16B)] + [Ciphertext]
            if (payload.Length < 1 + 12 + 16) return null;

            byte[] nonce = payload[1..13];
            byte[] tag = payload[13..29];
            byte[] cipherBytes = payload[29..];
            byte[] plainBytes = new byte[cipherBytes.Length];
            byte[] key = GetMachineKey();

            try
            {
                using (var aesGcm = new AesGcm(key, 16))
                {
                    aesGcm.Decrypt(nonce, cipherBytes, tag, plainBytes);
                }

                return JsonSerializer.Deserialize<StoredAuth>(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
                CryptographicOperations.ZeroMemory(key);
            }
        }
        catch
        {
            return null;
        }
    }

    internal static void SaveStored(StoredAuth auth)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthFile)!);

        byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(auth);
        byte[] key = GetMachineKey();
        byte[] entropy = GetDpapiEntropy();

        try
        {
            // 1. Encrypt with AES-256-GCM using machine-derived key
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] tag = new byte[16];
            byte[] cipherBytes = new byte[plainBytes.Length];

            using (var aesGcm = new AesGcm(key, 16))
            {
                aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag);
            }

            // Payload structure: [Version (1 byte)] + [Nonce (12 bytes)] + [Tag (16 bytes)] + [Ciphertext]
            byte[] payload = new byte[1 + 12 + 16 + cipherBytes.Length];
            payload[0] = PayloadVersion;
            Buffer.BlockCopy(nonce, 0, payload, 1, 12);
            Buffer.BlockCopy(tag, 0, payload, 1 + 12, 16);
            Buffer.BlockCopy(cipherBytes, 0, payload, 1 + 12 + 16, cipherBytes.Length);

            // 2. Wrap payload with DPAPI using machine entropy
            byte[] enc = ProtectedData.Protect(payload, entropy, DataProtectionScope.CurrentUser);

            // The token file can be momentarily locked (another instance, AV, indexer). A failed
            // write must never break sign-in: the session is already live in memory. Persisting is
            // a convenience for next launch. Retry briefly, then give up silently.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.WriteAllBytes(AuthFile, enc);
                    return;
                }
                catch (IOException) when (attempt < 3)
                {
                    Thread.Sleep(150);
                }
                catch
                {
                    return; // locked/denied. Stay signed in for this session, just don't persist
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(entropy);
        }
    }

    private static string CreateCodeVerifier()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(48);
        return Base64Url(bytes);
    }

    private static string CreateCodeChallenge(string verifier)
    {
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64Url(hash);
    }

    private static int GetRandomPort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string ResultPage(bool ok, string? error) => $$"""
        <!doctype html>
        <html><head><meta charset="utf-8"><title>DataJackUI</title>
        <style>
          body { background:#0b0b12; color:#e5e7eb; font-family:'Segoe UI',sans-serif;
                 display:flex; align-items:center; justify-content:center; height:100vh; margin:0; }
          .card { text-align:center; padding:2.5rem 3rem; background:#14141c;
                  border:1px solid rgba(255,255,255,.08); border-radius:14px; }
          h1 { font-size:1.3rem; margin:0 0 .5rem; color:{{(ok ? "#a78bfa" : "#f87171")}}; }
          p { color:#9ca3af; font-size:.95rem; margin:0; }
        </style></head>
        <body><div class="card">
          <h1>{{(ok ? "Signed in!" : "Sign-in failed")}}</h1>
          <p>{{(ok ? "You can close this tab and return to DataJackUI." : WebUtility.HtmlEncode(error ?? "Please try again from the app."))}}</p>
        </div>
        <script>try { history.replaceState(null, '', window.location.pathname); } catch {}</script>
        </body></html>
        """;
}

public class AuthException(string message) : Exception(message);
