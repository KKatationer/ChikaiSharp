using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Runtime.InteropServices;
using ChikaiSharp.Models;

namespace ChikaiSharp.Services;

internal static class Psn
{
    private static readonly HttpClient DevicesClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    [DllImport(Native.Library)]
    internal static extern nint wpf_remote_new(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string token,
        int force,
        int ports,
        int sockets
    );

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ConnectionStage(int stage);

    [DllImport(Native.Library)]
    internal static extern int wpf_remote_connect(
        nint handle,
        byte[] uid,
        int ps5,
        ConnectionStage stage
    );

    [DllImport(Native.Library)]
    internal static extern int wpf_remote_register(
        nint handle,
        int ps5,
        byte[] account,
        out Native.Registration result
    );

    [DllImport(Native.Library)]
    internal static extern void wpf_remote_free(nint handle);

    [DllImport(Native.Library)]
    internal static extern void wpf_remote_cancel(nint handle);

    [DllImport(Native.Library)]
    internal static extern int wpf_psn_duid([Out] byte[] output, nuint size);

    internal static RemoteConsole PrimaryPs4() =>
        new("主要 PS4", Enumerable.Repeat((byte)'A', 32).ToArray(), false);

    internal static ConsoleEntry? AutomaticRoute(
        ConsoleEntry target,
        IReadOnlyList<RemoteConsole> devices,
        IReadOnlyList<ConsoleEntry> entries
    )
    {
        var matches = devices
            .Where(d => d.Ps5 == target.Ps5 && (!d.Ps5 || d.Name == target.Name))
            .Take(2)
            .ToArray();
        bool ambiguous =
            target.Ps5
            && entries.Any(h =>
                h.Registered && h.Ps5 && h.Name == target.Name && h.Mac != target.Mac
            );
        if (matches.Length == 1 && !ambiguous)
            return target with { Remote = matches[0] };
        return target.Address.Length > 0 ? target : null;
    }

    internal static RemoteConsole? RegistrationDevice(
        ConsoleEntry host,
        IReadOnlyList<ConsoleEntry> hosts,
        IReadOnlyList<RemoteConsole> devices
    )
    {
        if (
            !host.Discovered
            || host.Registered
            || !host.Ps5
            || host.Mac.Length == 0
            || hosts.Any(h =>
                h.Ps5 && h.Name == host.Name && h.Mac.Length != 0 && h.Mac != host.Mac
            )
        )
            return null;
        var matches = devices.Where(d => d.Ps5 && d.Name == host.Name).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal static void AddRemoteEntries(
        List<ConsoleEntry> entries,
        IReadOnlyList<RemoteConsole> devices,
        ICollection<string>? changingPower = null
    )
    {
        foreach (
            var device in devices.Where(d => d.Ps5).DistinctBy(d => Convert.ToHexString(d.Uid))
        )
        {
            var matches = entries
                .Where(h => h.Registered && h.Ps5 && h.Name == device.Name && h.Remote == null)
                .ToList();
            if (
                matches.Count == 0
                || matches.Any(h => h.Discovered || changingPower?.Contains(h.Mac) == true)
            )
                continue;
            if (
                matches.Select(h => h.Mac).Distinct().Count() != 1
                || devices.Count(d => d.Ps5 && d.Name == device.Name) != 1
            )
                continue;
            var remote = matches[0] with
            {
                Remote = device,
                State = "PSN 远程",
                Address = "",
                ManualIndex = 0,
                Game = "",
                TitleId = "",
            };
            entries.RemoveAll(h => h.Mac == remote.Mac && h.Address.Length == 0);
            entries.Add(remote);
        }
    }

    internal static async Task<List<RemoteConsole>> DevicesAsync(
        string token,
        bool includePs4,
        CancellationToken cancel = default
    )
    {
        const string url = "https://web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/clients"
            + "?platform=PS5&includeFields=device&limit=10&offset=0";
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.AcceptLanguage.ParseAdd("jp");
            try
            {
                using var response = await DevicesClient.SendAsync(request, cancel).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new PsnLogin.AuthorizationExpired();
                response.EnsureSuccessStatusCode();
                using var body = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancel)
                    .ConfigureAwait(false);
                return ReadDevices(json.RootElement, includePs4);
            }
            catch (HttpRequestException) when (attempt == 0 && !cancel.IsCancellationRequested) { }
            catch (OperationCanceledException) when (attempt == 0 && !cancel.IsCancellationRequested) { }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new TimeoutException("读取 PSN 主机列表超时。");
            }
        }
    }

    private static List<RemoteConsole> ReadDevices(JsonElement root, bool includePs4)
    {
        var consoles = new List<RemoteConsole>();
        foreach (var client in root.GetProperty("clients").EnumerateArray())
        {
            var device = client.GetProperty("device");
            var features = device.GetProperty("enabledFeatures").EnumerateArray();
            if (!features.Any(feature => feature.ValueKind == JsonValueKind.String
                && feature.GetString() == "remotePlay"))
                continue;
            string? uid = client.GetProperty("duid").GetString();
            if (uid?.Length != 64 || !uid.All(char.IsAsciiHexDigit))
                throw new FormatException("PSN 返回了无效的主机标识。");
            string name = device.GetProperty("name").GetString() ?? "PS5";
            consoles.Add(new RemoteConsole(name, Convert.FromHexString(uid), true));
        }
        if (includePs4)
            consoles.Add(PrimaryPs4());
        return consoles;
    }
}
