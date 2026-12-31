using ChikaiSharp.Models;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ChikaiSharp.Services;

internal sealed class PsnPunch(string token, int bindings) : IAsyncDisposable
{
    private const string Sessions = "https://web.np.playstation.com/api/sessionManager/v1/remotePlaySessions";

    private const string Discovery = "https://mobile-pushcl.np.communication.playstation.net/np/serveraddr?version=2.1&fields=keepAliveStatus&keepAliveStatusType=3";

    private const string Profile = "https://asm.np.community.playstation.net/asm/v1/apps/me/baseUrls/userProfile";

    private const string Commands = "https://web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/commands";

    private readonly HttpClient http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        MaxResponseContentBufferSize = 256 * 1024,
        Timeout = TimeSpan.FromSeconds(30),
    };

    private readonly ClientWebSocket ws = new ClientWebSocket();
    private readonly CancellationTokenSource stop = new CancellationTokenSource();
    private readonly SemaphoreSlim gate = new SemaphoreSlim(1);
    private readonly Channel<JsonElement> pushes = Channel.CreateBounded<JsonElement>(64);
    private Task pump = Task.CompletedTask;

    private Socket? ctrl;
    private Socket? media;

    private bool started;
    private bool disposed;

    private string sessionId = "";
    private string account = "";
    private string device = "";
    private string platform = "";
    private string onlineId = "";

    private readonly ushort sid = (ushort)RandomNumberGenerator.GetInt32(1, 65536);
    private readonly byte[] hash = RandomNumberGenerator.GetBytes(20);
    private int nextId = 1;

    private readonly List<(string Type, JsonElement Value, JsonElement Sender)> pending = [];
    private readonly HashSet<int> acknowledgedOffers = [];
    private const uint Cookie = 0x2112a442;

    internal const string Prefix = "ver=1.0, type=text, body=";

    private int BindingCount { get; } = bindings is >= 1 and <= 4 ? bindings : throw new ArgumentOutOfRangeException(nameof(bindings));

    internal ChannelWriter<JsonElement> Notifications => pushes.Writer;

    internal byte[] Data1 { get; } = RandomNumberGenerator.GetBytes(16);

    internal byte[] Data2 { get; } = RandomNumberGenerator.GetBytes(16);

    internal byte[] CustomData1 { get; private set; } = [];

    internal string RegistLocalIp { get; private set; } = "";

    private async Task<JsonElement> RequestAsync(HttpMethod method, string url, object? body, CancellationToken ct, bool json = false)
    {
        var uri = new Uri(url);
        if (uri.Scheme != "https" || !Sony(uri))
            throw new InvalidDataException("Unexpected PSN endpoint");
        using var req = new HttpRequestMessage(method, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.UserAgent.ParseAdd("RpNetHttpUtilImpl");
        if (body != null)
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(req, ct);
        response.EnsureSuccessStatusCode();
        return json
            ? JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(ct))
            : default;
    }

    private static string Text(JsonElement obj, string key) =>
        obj.GetProperty(key).GetString() ?? throw new InvalidDataException(key);

    private async Task CreateAsync(CancellationToken ct)
    {
        var server = await RequestAsync(HttpMethod.Get, Discovery, null, ct, true);
        var address = new Uri($"wss://{Text(server, "fqdn")}/np/pushNotification");
        if (
            !Sony(address)
            || address.PathAndQuery != "/np/pushNotification"
            || address.Fragment.Length != 0
        )
            throw new InvalidDataException("Unexpected PSN push endpoint");
        var options = ws.Options;
        options.AddSubProtocol("np-pushpacket");
        options.SetRequestHeader("Authorization", new AuthenticationHeaderValue("Bearer", token).ToString());
        options.SetRequestHeader("User-Agent", "WebSocket++/0.8.2");
        options.SetRequestHeader("X-PSN-APP-TYPE", "REMOTE_PLAY");
        options.SetRequestHeader("X-PSN-APP-VER", "RemotePlay/1.0");
        options.SetRequestHeader("X-PSN-KEEP-ALIVE-STATUS-TYPE", "3");
        options.SetRequestHeader("X-PSN-OS-VER", "Windows/10.0");
        options.SetRequestHeader("X-PSN-PROTOCOL-VERSION", "2.1");
        options.SetRequestHeader("X-PSN-RECONNECTION", "false");
        options.KeepAliveInterval = TimeSpan.FromSeconds(5);
        options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        using var handshake = new HttpMessageInvoker(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        await ws.ConnectAsync(address, handshake, ct);
        pump = ReceiveAsync(stop.Token);

        var pushContexts = new[] { new { pushContextId = Guid.NewGuid().ToString() } };
        var members = new[]
        {
            new
            {
                accountId = "me",
                deviceUniqueId = "me",
                platform = "me",
                pushContexts,
            },
        };
        var created = await RequestAsync(HttpMethod.Post, Sessions, new
        {
            remotePlaySessions = new[] { new { members } }
        }, ct, true);
        var session = created.GetProperty("remotePlaySessions")[0];
        sessionId = Guid.ParseExact(Text(session, "sessionId"), "D").ToString();
        account = ulong.Parse(session.GetProperty("members")[0].GetProperty("accountId").ToString(), CultureInfo.InvariantCulture)
            .ToString(CultureInfo.InvariantCulture);
        var notification = await WaitAsync("remotePlaySession:created", ct);
        onlineId = Text(notification.GetProperty("to"), "onlineId");
        await WaitAsync("rps:members:created", ct);
    }

    private async Task StartAsync(bool ps5, CancellationToken ct)
    {
        if (ps5)
        {
            var initialParams = JsonSerializer.Serialize(new
            {
                accountId = ulong.Parse(account, CultureInfo.InvariantCulture),
                roomId = 0,
                sessionId,
                clientType = "Windows",
                data1 = Data1,
                data2 = Data2,
            });
            var commandDetail = new
            {
                commandType = "remotePlay",
                duid = device,
                messageDestination = "SQS",
                parameters = new
                {
                    initialParams
                },
                platform,
            };
            await RequestAsync(HttpMethod.Post, Commands, new
            {
                commandDetail
            }, ct);
        }
        else
        {
            var profile = await RequestAsync(HttpMethod.Get, Profile, null, ct, true);
            var url =
                Text(profile, "url").TrimEnd('/')
                + $"/v1/users/{Uri.EscapeDataString(onlineId)}/remoteConsole/wakeUp?platform=PS4";
            var data = new
            {
                clientType = "Windows",
                data1 = Data1,
                data2 = Data2,
                roomId = 0,
                protocolVer = "10.0",
                sessionId,
            };
            await RequestAsync(HttpMethod.Post, url, new
            {
                data,
                dataTypeSuffix = "remotePlay"
            }, ct);
        }

        var member = Data(await WaitAsync("rps:members:created", ct)).GetProperty("members")[0];
        var duid = Text(member, "deviceUniqueId").ToLowerInvariant();
        if (
            duid.Length != 64
            || !duid.All(char.IsAsciiHexDigit)
            || (ps5 && device != duid)
            || !Matches(member)
        )
            throw new InvalidDataException("Unexpected PSN console");
        device = duid;
        CustomData1 = DecodeCustom(Text(Data(await WaitAsync("rps:customData1:updated", ct)), "customData1"));
    }

    private async Task ReceiveAsync(CancellationToken ct)
    {
        try
        {
            byte[] buf = new byte[65536];
            while (true)
            {
                int size = 0;
                ValueWebSocketReceiveResult frame;
                do
                {
                    if (size == buf.Length)
                        throw new InvalidDataException("Oversized PSN push");
                    frame = await ws.ReceiveAsync(buf.AsMemory(size), ct).ConfigureAwait(false);
                    if (frame.MessageType == WebSocketMessageType.Close)
                        throw new EndOfStreamException("PSN push closed");
                    size += frame.Count;
                } while (!frame.EndOfMessage);
                var item = JsonSerializer.Deserialize<JsonElement>(buf.AsSpan(0, size));
                if (
                    item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("dataType", out _)
                    && !pushes.Writer.TryWrite(item)
                )
                    throw new InvalidDataException("PSN notification overflow");
            }
        }
        catch (Exception ex)
            when (ex
                    is WebSocketException
                        or IOException
                        or InvalidDataException
                        or JsonException
                        or OperationCanceledException
                        or InvalidOperationException
            )
        {
            pushes.Writer.TryComplete(ex);
        }
    }

    private bool Matches(JsonElement member) =>
        (!member.TryGetProperty("accountId", out var id) || id.ToString() == account)
        && (Model(member) == "absent" || Model(member) == platform)
        && (
            device.Length == 0
            || !member.TryGetProperty("deviceUniqueId", out var d)
            || string.Equals(device, d.GetString(), StringComparison.OrdinalIgnoreCase)
        );

    private static JsonElement Data(JsonElement push) =>
        push.GetProperty("body").GetProperty("data");

    private async Task CleanupAsync()
    {
        if (disposed)
            return;
        disposed = true;
        media?.Dispose();
        ctrl?.Dispose();
        stop.Cancel();
        try
        {
            if (sessionId.Length != 0)
            {
                using var timeout = new CancellationTokenSource(3000);
                await RequestAsync(HttpMethod.Delete, $"{Sessions}/{sessionId}/members/me", null, timeout.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            System.Diagnostics.Trace.WriteLine($"PSN 注销会话失败：{e.GetType().Name}");
        }
        finally
        {
            ws.Dispose();
            await pump.ConfigureAwait(false);
            http.Dispose();
            pending.Clear();
            CryptographicOperations.ZeroMemory(Data1);
            CryptographicOperations.ZeroMemory(Data2);
            CryptographicOperations.ZeroMemory(CustomData1);
        }
    }

    private object Connection(ushort peerSid, object[] candidate, bool accept) =>
        new
        {
            sid,
            peerSid,
            skey = new byte[16],
            natType = accept ? 0 : 2,
            candidate,
            defaultRouteMacAddr = "",
            localPeerAddr = new
            {
                accountId = account,
                platform = "REMOTE_PLAY"
            },
            localHashedId = accept ? "" : Convert.ToBase64String(hash),
        };

    private Task SendAsync(string action, int reqId, object connRequest, CancellationToken ct)
    {
        string payload =
            Prefix
            + JsonSerializer.Serialize(new
            {
                action,
                reqId,
                error = 0,
                connRequest,
            });
        var to = new[]
        {
            new
            {
                accountId = account,
                deviceUniqueId = device,
                platform,
            },
        };
        return RequestAsync(HttpMethod.Post, $"{Sessions}/{sessionId}/sessionMessage", new
        {
            channel = "remote_play:1",
            payload,
            to,
        }, ct);
    }

    private static bool Unicast(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = ip.GetAddressBytes();
        return b[0] is > 0 and < 224 and not 127 && !(b[0] == 169 && b[1] == 254) && b[3] != 255;
    }

    private async Task<Socket> NegotiateAsync(CancellationToken ct)
    {
        var offer = await WaitAsync("OFFER", ct);
        var req = offer.GetProperty("connRequest");
        var peer = new PsnIdentity(req.GetProperty("sid").GetUInt16(), req.GetProperty("localHashedId").GetBytesFromBase64());
        var peerSid = req.GetProperty("peerSid").GetUInt16();
        if (
            peer.Hash.Length != 20
            || (peerSid != 0 && peerSid != sid)
            || req.GetProperty("skey").GetBytesFromBase64().Length != 16
        )
            throw new InvalidDataException("Invalid PSN offer identity");
        var targets = Candidates(req.GetProperty("candidate"));
        int incomingId = offer.GetProperty("reqId").GetInt32();
        acknowledgedOffers.Add(incomingId);
        await SendAsync("RESULT", incomingId, new
        {
        }, ct);

        var bindings = new List<PsnBinding>();
        Socket? retained = null;
        try
        {
            // UDP connect selects a route without sending a packet. STUN and the game share the actual bound socket.
            using var route = Udp();
            route.Connect(targets.FirstOrDefault(c => c.Type != "LOCAL")?.Address ?? targets[0].Address);
            var ip = ((IPEndPoint)route.LocalEndPoint!).Address;
            var advertised = new List<object>();
            for (int i = 0; i < BindingCount; i++)
            {
                var socket = Udp();
                try
                {
                    socket.Bind(new IPEndPoint(ip, 0));
                    var local = (IPEndPoint)socket.LocalEndPoint!;
                    var external = await DiscoverAsync(socket, ct);
                    if (external != null)
                        advertised.Add(new PsnEndpoint("STUN", external).Wire());
                    bindings.Add(new PsnBinding(socket, local, external));
                    if (external == null)
                        break;
                }
                finally
                {
                    if (!bindings.Any(binding => binding.Socket == socket))
                        socket.Dispose();
                }
            }
            var primary = bindings[0];
            if (primary.External != null)
                advertised.Add(new PsnEndpoint("STATIC", new IPEndPoint(primary.External.Address, primary.Local.Port)).Wire());
            advertised.Add(new PsnEndpoint("LOCAL", primary.Local).Wire());
            int offerId = nextId++;
            await SendAsync("OFFER", offerId, Connection(peer.Sid, advertised.ToArray(), false), ct);
            await WaitAsync("RESULT", ct, offerId);

            var (binding, selected) = await SelectAsync(bindings, targets, peer, ct);
            System.Diagnostics.Trace.WriteLine($"PSN selected {selected.Type}");
            var mapped =
                selected.Type == "LOCAL" ? binding.Local : binding.External ?? binding.Local;
            await SendAsync("ACCEPT", nextId++, Connection(peer.Sid, [selected.Wire(mapped)], true), ct);
            var accept = await WaitAsync("ACCEPT", ct);
            var response = accept.GetProperty("connRequest");
            if (
                (response.TryGetProperty("sid", out var remote) && remote.GetUInt16() != peer.Sid)
                || (
                    response.TryGetProperty("peerSid", out var localSid)
                    && localSid.GetUInt16() != sid
                )
            )
                throw new InvalidDataException("Mismatched PSN ACCEPT");
            await SendAsync("RESULT", accept.GetProperty("reqId").GetInt32(), new
            {
            }, ct);
            if (ctrl == null)
                RegistLocalIp = binding.Local.Address.ToString();
            return retained = binding.Socket;
        }
        finally
        {
            foreach (var binding in bindings)
                if (binding.Socket != retained)
                    binding.Socket.Dispose();
        }
    }

    private static Socket Udp() =>
        new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

    private async Task<(PsnBinding, PsnEndpoint)> SelectAsync(List<PsnBinding> bindings, PsnEndpoint[] targets, PsnIdentity peer, CancellationToken ct)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var self = new PsnIdentity(sid, hash);
        var tasks = bindings.Select(b => PairAsync(b, targets, self, peer, race.Token)).ToList();
        try
        {
            while (tasks.Count != 0)
            {
                var task = await Task.WhenAny(tasks);
                tasks.Remove(task);
                try
                {
                    return await task;
                }
                catch (Exception ex)
                    when (tasks.Count > 0 && ex is SocketException or TimeoutException)
                {
                }
            }
            throw new TimeoutException();
        }
        finally
        {
            race.Cancel();
            foreach (var other in tasks)
            {
                try
                {
                    await other;
                }
                catch (Exception ex)
                    when (ex is OperationCanceledException or SocketException or TimeoutException)
                {
                }
            }
        }
    }

    private static bool Transient(SocketException e) =>
        e.SocketErrorCode
            is SocketError.ConnectionReset
                or SocketError.ConnectionRefused
                or SocketError.NetworkUnreachable
                or SocketError.HostUnreachable
                or SocketError.MessageSize;

    private static async Task<IPEndPoint?> DiscoverAsync(Socket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[2048];
        foreach (
            var (host, port) in new[]
            {
                ("stun.moonlight-stream.org", 3478),
                ("stun.l.google.com", 19302),
            }
        )
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(2000);
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, timeout.Token);
                if (addresses.FirstOrDefault(Unicast) is not { } ip)
                    continue;
                var server = new IPEndPoint(ip, port);
                var request = StunRequest();
                await socket.SendToAsync(request, SocketFlags.None, server, timeout.Token);
                while (true)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
                    if (
                        result.RemoteEndPoint.Equals(server)
                        && StunResponse(buffer.AsSpan(0, result.ReceivedBytes), request)
                            is { } mapped
                    )
                        return mapped;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SocketException ex)
            {
                System.Diagnostics.Trace.WriteLine($"STUN: {ex.SocketErrorCode}");
            }
        }
        ct.ThrowIfCancellationRequested();
        return null;
    }

    internal async Task<Socket> ConnectAsync(byte[] uid, bool ps5, ulong expectedAccount, Action<int> stage, CancellationToken cancel)
    {
        if (uid.Length != 32)
            throw new ArgumentException("Expected 32-byte DUID", nameof(uid));
        string target = Convert.ToHexStringLower(uid);
        await gate.WaitAsync(cancel);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (started)
                throw new InvalidOperationException("PSN session already started");
            started = true;
            platform = ps5 ? "PS5" : "PS4";
            device = ps5 ? target : "";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel, stop.Token);
            var ct = deadline.Token;
            int phase = 0;
            try
            {
                stage(0);
                ArgumentException.ThrowIfNullOrWhiteSpace(token);
                stage(phase = 1);
                deadline.CancelAfter(30000);
                await CreateAsync(ct);
                if (account != expectedAccount.ToString(CultureInfo.InvariantCulture))
                    throw new InvalidDataException("PSN 会话账号与当前配置不一致。");
                stage(phase = 2);
                // PS5 can take more than 30 seconds to join the session from rest mode.
                deadline.CancelAfter(TimeSpan.FromSeconds(ps5 ? 60 : 30));
                await StartAsync(ps5, ct);
                stage(phase = 3);
                deadline.CancelAfter(90000);
                return ctrl = await NegotiateAsync(ct);
            }
            catch (OperationCanceledException ex)
                when (!cancel.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                if (phase == 2)
                    stage(4);
                if (phase == 3)
                    stage(5);
                throw new TimeoutException($"PSN phase {phase} timed out", ex);
            }
            catch (TimeoutException) when (phase == 3)
            {
                stage(5);
                throw;
            }
            finally
            {
                if (ctrl is null)
                    await CleanupAsync();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<Socket> DataAsync(CancellationToken cancel)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await gate.WaitAsync(cancel);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (ctrl is null || media is not null)
                throw new InvalidOperationException("Expected CTRL only");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel, stop.Token);
            deadline.CancelAfter(90000);
            try
            {
                return media = await NegotiateAsync(deadline.Token);
            }
            catch (OperationCanceledException ex)
                when (!cancel.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                throw new TimeoutException("PSN media negotiation timed out", ex);
            }
            finally
            {
                if (media is null)
                    await CleanupAsync();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    internal static bool Sony(Uri uri) =>
        uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && (
            uri.IdnHost.EndsWith(".playstation.net", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".playstation.com", StringComparison.OrdinalIgnoreCase)
        );

    internal static byte[] DecodeCustom(string encoded)
    {
        if (encoded.Length != 32)
            throw new InvalidDataException("Invalid customData1 envelope");
        var value = Convert.FromBase64String(Encoding.ASCII.GetString(Convert.FromBase64String(encoded)));
        if (value.Length is < 16 or > 20)
            throw new InvalidDataException("Invalid customData1 length");
        return value[..16];
    }

    internal static string Model(JsonElement member) =>
        !member.TryGetProperty("platform", out var p)
            ? "absent"
            : p.GetString() switch
            {
                "PROSPERO" or "PS5" => "PS5",
                "ORBIS" or "PS4" => "PS4",
                _ => "unknown",
            };

    internal async Task<JsonElement> WaitAsync(string type, CancellationToken ct, int? request = null)
    {
        const string prefix = "psn:sessionManager:sys:";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int index = pending.FindIndex(x => x.Type == type && (request == null || x.Value.GetProperty("reqId").GetInt32() == request));
            if (index >= 0)
            {
                var (_, result, source) = pending[index];
                pending.RemoveAt(index);
                if (source.ValueKind != JsonValueKind.Undefined && !Matches(source))
                    throw new InvalidDataException("Unexpected PSN sender");
                return result;
            }
            JsonElement item;
            try
            {
                item = await pushes.Reader.ReadAsync(ct);
            }
            catch (ChannelClosedException ex)
            {
                throw new IOException("PSN 推送通道已结束。", ex);
            }
            var name = Text(item, "dataType");
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            name = name[prefix.Length..];
            if (
                name
                is not (
                    "remotePlaySession:created"
                    or "rps:members:created"
                    or "rps:customData1:updated"
                    or "rps:sessionMessage:created"
                    or "rps:members:deleted"
                    or "remotePlaySession:deleted"
                )
            )
                continue;
            var data = Data(item);
            if (
                !data.TryGetProperty("sessionId", out var id)
                || !string.Equals(id.GetString(), sessionId, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            if (name is "remotePlaySession:deleted" or "rps:members:deleted")
                throw new IOException("Remote Play session ended");
            JsonElement sender = default;
            if (name == "rps:sessionMessage:created")
            {
                var msg = data.GetProperty("sessionMessage");
                if (msg.TryGetProperty("channel", out var ch) && ch.GetString() != "remote_play:1")
                    continue;
                if (!msg.TryGetProperty("from", out sender))
                    data.TryGetProperty("from", out sender);
                if (sender.ValueKind != JsonValueKind.Undefined && !Matches(sender))
                    continue;
                item = ParsePayload(Text(msg, "payload"));
                name = Text(item, "action");
                if (name == "TERMINATE" || item.GetProperty("error").GetInt32() != 0)
                    throw new IOException("Remote Play negotiation rejected");
                if (name is not ("RESULT" or "ACCEPT" or "OFFER"))
                    continue;
                if (
                    name == "OFFER"
                    && acknowledgedOffers.Contains(item.GetProperty("reqId").GetInt32())
                )
                {
                    await SendAsync("RESULT", item.GetProperty("reqId").GetInt32(), new
                    {
                    }, ct);
                    continue;
                }
            }
            if (pending.Count >= 32)
                throw new InvalidDataException("Too many pending PSN messages");
            pending.Add((name, item, sender));
        }
    }

    internal static JsonElement ParsePayload(string payload)
    {
        if (!payload.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid PSN payload");
        string json = payload[Prefix.Length..]
            .Replace("\"localPeerAddr\":,", "\"localPeerAddr\":{},", StringComparison.Ordinal);
        return JsonSerializer.Deserialize<JsonElement>(json);
    }

    internal static PsnEndpoint[] Candidates(JsonElement array)
    {
        if (array.GetArrayLength() > 128)
            throw new InvalidDataException("Excess PSN candidates");
        var list = new List<PsnEndpoint>();
        foreach (var item in array.EnumerateArray())
        {
            var type = Text(item, "type");
            var address = Text(item, "addr");
            if (
                type is not ("LOCAL" or "STATIC" or "STUN" or "DERIVED")
                || !IPAddress.TryParse(address, out var ip)
                || !Unicast(ip)
                || address != ip.ToString()
                || !item.GetProperty("port").TryGetUInt16(out ushort port)
                || port == 0
            )
                continue;
            var ep = new IPEndPoint(ip, port);
            if (!list.Any(c => c.Address.Equals(ep)))
                list.Add(new PsnEndpoint(type, ep));
        }
        if (list.Count == 0)
            throw new InvalidDataException("No usable console candidate");
        return list.ToArray();
    }

    internal static byte[] Packet(PsnIdentity source, PsnIdentity destination, ReadOnlySpan<byte> nonce, IPEndPoint? observed = null)
    {
        byte[] packet = new byte[88];
        packet[0] = observed == null ? (byte)6 : (byte)7;
        source.Hash.CopyTo(packet, 4);
        destination.Hash.CopyTo(packet, 0x24);
        WriteUInt16BigEndian(packet.AsSpan(0x44), source.Sid);
        WriteUInt16BigEndian(packet.AsSpan(0x46), destination.Sid);
        nonce.CopyTo(packet.AsSpan(0x4b, 5));
        if (observed != null)
        {
            var ip = observed.Address.GetAddressBytes();
            for (int i = 0; i < 4; i++)
                packet[0x50 + i] = (byte)(ip[i] ^ packet[0x44 + i]);
            WriteUInt16BigEndian(packet.AsSpan(0x54), (ushort)(observed.Port ^ source.Sid));
        }
        return packet;
    }

    internal static bool Valid(ReadOnlySpan<byte> packet, PsnIdentity peer, PsnIdentity self, ReadOnlySpan<byte> nonce) =>
        packet.Length == 88
        && ReadUInt32BigEndian(packet) is 0x06000000 or 0x07000000
        && ReadUInt16BigEndian(packet[0x44..]) == peer.Sid
        && ReadUInt16BigEndian(packet[0x46..]) == self.Sid
        && packet.Slice(4, 20).SequenceEqual(peer.Hash)
        && packet.Slice(0x24, 20).SequenceEqual(self.Hash)
        && (packet[0] == 6 || packet.Slice(0x4b, 5).SequenceEqual(nonce));

    internal static async Task<(PsnBinding, PsnEndpoint)> PairAsync(PsnBinding binding, PsnEndpoint[] targets, PsnIdentity self, PsnIdentity peer, CancellationToken ct)
    {
        var socket = binding.Socket;
        var requests = targets.ToDictionary(c => c.Address, c => Packet(self, peer, RandomNumberGenerator.GetBytes(5)));
        var replied = new HashSet<IPEndPoint>();
        var confirmed = new HashSet<IPEndPoint>();
        int sent = 0,
            received = 0,
            recognized = 0;
        byte[] buf = new byte[2048];
        for (int attempt = 0; attempt < 20; attempt++)
        {
            foreach (var (ep, request) in requests)
            {
                try
                {
                    await socket.SendToAsync(request, SocketFlags.None, ep, ct);
                    sent++;
                }
                catch (SocketException ex) when (Transient(ex)) { }
            }
            using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
            window.CancelAfter(500);
            while (!window.IsCancellationRequested)
            {
                try
                {
                    var result = await socket.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), window.Token);
                    var ep = (IPEndPoint)result.RemoteEndPoint;
                    received++;
                    if (requests.ContainsKey(ep))
                        recognized++;
                    if (
                        !requests.TryGetValue(ep, out var request)
                        || !Valid(buf.AsSpan(0, result.ReceivedBytes), peer, self, request.AsSpan(0x4b, 5))
                    )
                        continue;
                    if (buf[0] == 6)
                    {
                        var reply = Packet(self, peer, buf.AsSpan(0x4b, 5), ep);
                        await socket.SendToAsync(reply, SocketFlags.None, ep, ct);
                        replied.Add(ep);
                    }
                    else
                        confirmed.Add(ep);
                    if (!replied.Contains(ep) || !confirmed.Contains(ep))
                        continue;
                    socket.Connect(ep);
                    return (binding, targets.First(c => c.Address.Equals(ep)));
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (Transient(ex)) { }
            }
            ct.ThrowIfCancellationRequested();
        }
        throw new TimeoutException($"PSN UDP: stun={binding.External != null} targets={targets.Length} sent={sent} received={received} recognized={recognized} requests={replied.Count} responses={confirmed.Count}");
    }

    internal static byte[] StunRequest()
    {
        var message = new byte[20];
        message[1] = 1;
        WriteUInt32BigEndian(message.AsSpan(4), Cookie);
        RandomNumberGenerator.Fill(message.AsSpan(8));
        return message;
    }

    internal static IPEndPoint? StunResponse(ReadOnlySpan<byte> message, ReadOnlySpan<byte> request)
    {
        if (
            message.Length < 20
            || ReadUInt16BigEndian(message) != 0x101
            || ReadUInt16BigEndian(message[2..]) != message.Length - 20
            || ReadUInt32BigEndian(message[4..]) != Cookie
            || !message[4..20].SequenceEqual(request[4..20])
        )
            return null;
        IPEndPoint? mapped = null;
        message = message[20..];
        while (!message.IsEmpty)
        {
            if (message.Length < 4)
                return null;
            int type = ReadUInt16BigEndian(message),
                length = ReadUInt16BigEndian(message[2..]);
            int next = 4 + ((length + 3) & ~3);
            if (next > message.Length)
                return null;
            if (
                type is 1 or 0x20
                && length == 8
                && message[5] == 1
                && (mapped == null || type == 0x20)
            )
            {
                uint mask = type == 0x20 ? Cookie : 0;
                var port = (ushort)(ReadUInt16BigEndian(message[6..]) ^ (mask >> 16));
                var bytes = new byte[4];
                WriteUInt32BigEndian(bytes, ReadUInt32BigEndian(message[8..]) ^ mask);
                var ip = new IPAddress(bytes);
                if (port != 0 && Unicast(ip))
                    mapped = new IPEndPoint(ip, port);
            }
            message = message[next..];
        }
        return mapped;
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CleanupAsync().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}