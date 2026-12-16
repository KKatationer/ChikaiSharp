using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Windows;
using ChikaiSharp.Models;
using ChikaiSharp.Views.Dialogs;

namespace ChikaiSharp.Services;

internal static class PsnLogin
{
    private const string ClientId = "ba495a24-818c-472b-b12d-ff231c1b5745";
    private const string ClientSecret = "mvaiZkRsAsI1IBkY";
    private const string TokenUrl = "https://auth.api.sonyentertainmentnetwork.com/2.0/oauth/token";
    private const string Redirect = "https://remoteplay.dl.playstation.net/remoteplay/redirect";
    private const string Scope =
        "psn:clientapp referenceDataService:countryConfig.read pushNotification:webSocket.desktop.connect sessionManager:remotePlaySession.system.update";
    private static readonly HttpClient Http = new(
        new HttpClientHandler { AllowAutoRedirect = false }
    )
    {
        Timeout = TimeSpan.FromSeconds(25),
    };

    internal static async Task<string> PublicAccount(string username)
    {
        using var response = await Http.GetAsync(
            "https://psn.flipscreen.games/search.php?username=" + Uri.EscapeDataString(username)
        );
        response.EnsureSuccessStatusCode();
        using var body = await response.Content.ReadAsStreamAsync();
        using var json = await JsonDocument.ParseAsync(body);
        if (
            json.RootElement.TryGetProperty("encoded_id", out var field)
            && field.GetString() is { } id
            && Convert.TryFromBase64String(id, new byte[8], out int n)
            && n == 8
        )
            return id;
        throw new InvalidOperationException("查询服务未返回有效的 Account ID。");
    }

    internal static string? RedirectCode(string address)
    {
        if (
            !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri)
            || uri.GetLeftPart(UriPartial.Path) != Redirect
            || uri.UserInfo.Length != 0
        )
            return null;
        string? code = HttpUtility.ParseQueryString(uri.Query)["code"];
        return string.IsNullOrWhiteSpace(code) ? null : code;
    }

    internal static async Task<bool> SignIn(Window owner, Profile profile)
    {
        var duid = new byte[49];
        Native.Check(Psn.wpf_psn_duid(duid, (nuint)duid.Length));
        string url =
            "https://auth.api.sonyentertainmentnetwork.com/2.0/oauth/authorize?service_entity=urn:service-entity:psn&response_type=code&client_id=%1&redirect_uri=https://remoteplay.dl.playstation.net/remoteplay/redirect&scope=psn:clientapp referenceDataService:countryConfig.read pushNotification:webSocket.desktop.connect sessionManager:remotePlaySession.system.update&request_locale=en_US&ui=pr&service_logo=ps&layout_type=popup&smcid=remoteplay&prompt=always&PlatformPrivacyWs1=minimal&".Replace(
                "%1",
                ClientId
            )
            + "duid="
            + Native.CString(duid);
        var form = new Form(owner, "登录 PlayStation Network", "完成登录");
        var link = form.Text("登录网址（可复制到其他浏览器）", new Uri(url).AbsoluteUri);
        link.IsReadOnly = true;
        var open = new System.Windows.Controls.Button { Content = "重新打开登录网址" };
        form.Add(open);
        void OpenBrowser()
        {
            try
            {
                using var browser = Process.Start(
                    new ProcessStartInfo(link.Text) { UseShellExecute = true }
                );
            }
            catch (System.ComponentModel.Win32Exception)
            {
                link.SelectAll();
                link.Focus();
            }
        }
        open.Click += (_, _) => OpenBrowser();
        form.ContentRendered += (_, _) => OpenBrowser();
        var address = form.Text("在浏览器完成登录后，粘贴地址栏中的完整跳转网址");
        if (
            !form.Accept(() =>
                RedirectCode(address.Text) == null
                    ? "请输入包含授权码的 PlayStation Remote Play 跳转网址。"
                    : null
            )
        )
            return false;
        await Exchange(Http, profile, "authorization_code", RedirectCode(address.Text)!);
        return true;
    }

    internal sealed class AuthorizationExpired() : Exception("PSN 登录已过期。");

    internal static async Task<string> ConnectionToken(
        Window owner,
        Profile profile,
        bool resume,
        CancellationToken cancel = default
    )
    {
        try
        {
            string token = resume
                ? await ResumeToken(profile, cancel)
                : await AccessToken(profile, cancel);
            if (token.Length != 0)
                return token;
        }
        catch (AuthorizationExpired) { }
        cancel.ThrowIfCancellationRequested();
        if (!await SignIn(owner, profile))
            return "";
        cancel.ThrowIfCancellationRequested();
        return profile.Setting("psn_auth_token", "");
    }

    internal static async Task<string> ResumeToken(Profile profile, CancellationToken cancel)
    {
        string refresh = profile.Setting("psn_refresh_token", "");
        if (refresh.Length == 0)
            throw new AuthorizationExpired();
        for (int attempt = 0; ; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancel);
            try
            {
                return await Exchange(Http, profile, "refresh_token", refresh, cancel);
            }
            catch (HttpRequestException) when (attempt < 5) { }
            catch (TaskCanceledException) when (attempt < 5 && !cancel.IsCancellationRequested) { }
        }
    }

    internal static async Task<string> AccessToken(
        Profile profile,
        CancellationToken cancel = default
    )
    {
        string token = profile.Setting("psn_auth_token", "");
        string refresh = profile.Setting("psn_refresh_token", "");
        if (refresh.Length == 0)
            return token;
        string expiry = profile.Setting("psn_auth_token_expiry", "");
        // Qt's 't' accepts UTC. Localized zone abbreviations from Qt can be ambiguous, so refresh those once.
        if (expiry.EndsWith(" UTC", StringComparison.Ordinal))
            expiry = expiry[..^4] + " +00:00";
        if (
            token.Length != 0
            && DateTimeOffset.TryParse(
                expiry,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var until
            )
            && until > DateTimeOffset.UtcNow.AddMinutes(1)
        )
            return token;
        return await Exchange(Http, profile, "refresh_token", refresh, cancel);
    }

    private static async Task<string> Exchange(
        HttpClient client,
        Profile profile,
        string grant,
        string value,
        CancellationToken cancel = default
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl);
        request.Content = new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = grant,
                [grant == "refresh_token" ? grant : "code"] = value,
                ["scope"] = Scope,
                ["redirect_uri"] = Redirect,
            }
        );
        using var result = await Send(client, request, cancel, grant == "refresh_token");
        var fields = result.RootElement;
        string token = fields.GetProperty("access_token").GetString() ?? "";
        string refresh = fields.TryGetProperty("refresh_token", out var rotated)
            ? rotated.GetString() ?? ""
            : "";
        int seconds = fields.GetProperty("expires_in").GetInt32();
        if (refresh.Length == 0 && grant == "refresh_token")
            refresh = value;
        if (token.Length == 0 || refresh.Length == 0 || seconds <= 0)
            throw new InvalidOperationException("PSN 返回的令牌信息不完整。");
        string expiry = DateTime
            .UtcNow.AddSeconds(seconds)
            .ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        var credentials = new Dictionary<string, object>
        {
            ["settings/psn_auth_token"] = token,
            ["settings/psn_refresh_token"] = refresh,
            ["settings/psn_auth_token_expiry"] = expiry,
        };
        if (grant == "authorization_code")
        {
            using var lookup = new HttpRequestMessage(
                HttpMethod.Get,
                TokenUrl + "/" + Uri.EscapeDataString(token)
            );
            using var account = await Send(client, lookup, cancel);
            ulong id = ulong.Parse(
                account.RootElement.GetProperty("user_id").ToString(),
                CultureInfo.InvariantCulture
            );
            var bytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, id);
            credentials["settings/remote_play_ask"] = "false";
            credentials["settings/psn_account_id"] = Convert.ToBase64String(bytes);
        }
        cancel.ThrowIfCancellationRequested();
        profile.WriteSettings(credentials);
        return token;
    }

    private static async Task<JsonDocument> Send(
        HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancel,
        bool refreshing = false
    )
    {
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes(ClientId + ":" + ClientSecret))
        );
        using var response = await client.SendAsync(request, cancel);
        if (
            refreshing
            && response.StatusCode
                is System.Net.HttpStatusCode.BadRequest
                    or System.Net.HttpStatusCode.Unauthorized
        )
        {
            try
            {
                using var error = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync(cancel)
                );
                if (
                    error.RootElement.ValueKind == JsonValueKind.Object
                    && error.RootElement.TryGetProperty("error", out var reason)
                    && reason.ValueKind == JsonValueKind.String
                    && reason.GetString() == "invalid_grant"
                )
                    throw new AuthorizationExpired();
            }
            catch (JsonException) { }
        }
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"PSN 返回 HTTP {(int)response.StatusCode}。授权已过期时，请从“配置 → 登录 PSN”重新登录。"
            );
        using var body = await response.Content.ReadAsStreamAsync();
        return await JsonDocument.ParseAsync(body);
    }
}
