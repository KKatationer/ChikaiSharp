// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using ChikaiSharp.Models;

namespace ChikaiSharp.Services;

internal sealed class PsnSession(string token, int bindings) : IAsyncDisposable
{
    private readonly PsnPunch punch = new PsnPunch(token, bindings);
    private PsnRudp? rudp;
    private int disposed;
    private PsnRudp Control => rudp ?? throw new InvalidOperationException("PSN 控制通道未建立。");
    internal bool DataReady
    {
        get; private set;
    }

    internal async Task<RegistrationData> ConnectAsync(byte[] uid, bool ps5, byte[] account, string expectedMac, Action<int> progress, CancellationToken cancel)
    {
        if (uid.Length != 32 || account.Length != 8)
            throw new ArgumentException("PSN 设备或账号标识无效。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        ulong expectedAccount = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(account);
        var socket = await punch
            .ConnectAsync(uid, ps5, expectedAccount, progress, timeout.Token)
            .ConfigureAwait(false);
        try
        {
            rudp = new PsnRudp(socket, ps5, account, punch.Data1, punch.Data2, punch.CustomData1);
        }
        catch (Exception ex)
            when (ex is ArgumentException or InvalidOperationException or SocketException)
        {
            socket.Dispose();
            throw new IOException("PSN 控制通道初始化失败。", ex);
        }
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var result = await Control.RegisterAsync(timeout.Token).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        Validate(result, ps5, expectedMac);
        return result;
    }

    internal static void Validate(RegistrationData result, bool ps5, string expectedMac)
    {
        if (
            result.Mac is not { Length: 6 }
            || result.Mac.All(b => b == 0)
            || result.RegKey is not { Length: 16 }
            || result.Key is not { Length: 16 }
            || result.RegKey[0] == 0
            || result.Key.All(b => b == 0)
            || result.Target != (ps5 ? 1000100 : 1000)
        )
            throw new InvalidDataException("PSN 注册结果无效。");
        if (
            expectedMac.Length != 0
            && !expectedMac.Equals(Convert.ToHexString(result.Mac), StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidDataException("PSN 返回的主机与选中的主机不一致。");
    }

    internal Task<LocalSessionRequest> OpenAsync(byte[] registration, CancellationToken cancel) =>
        Control.OpenAsync(registration, cancel);

    internal void Attach(LocalControl control) => Control.Attach(control);

    internal void OpenData(LocalDatagrams udp, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            var socket = punch.DataAsync(timeout.Token).GetAwaiter().GetResult();
            timeout.Token.ThrowIfCancellationRequested();
            udp.Attach(socket);
            DataReady = true;
        }
        catch (Exception ex)
            when (ex
                    is HttpRequestException
                        or WebSocketException
                        or JsonException
                        or CryptographicException
                        or FormatException
                        or InvalidDataException
                        or KeyNotFoundException
                        or IndexOutOfRangeException
                        or OverflowException
            )
        {
            throw new IOException("PSN 数据通道协商失败。", ex);
        }
    }

    internal void Switch(CancellationToken cancel)
    {
        if (!DataReady)
            throw new InvalidOperationException("PSN 数据通道未就绪。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        Control.Switch(timeout.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        {
            rudp?.Dispose();
        }
        finally
        {
            try
            {
                await punch.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or HttpRequestException
                            or SocketException
                            or WebSocketException
                            or OperationCanceledException
                            or TimeoutException
                )
            {
                Trace.WriteLine($"PSN 会话清理失败：{ex.GetType().Name}");
            }
        }
    }
}
