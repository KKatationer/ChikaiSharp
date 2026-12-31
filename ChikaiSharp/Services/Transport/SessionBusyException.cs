namespace ChikaiSharp.Services;

internal sealed class SessionBusyException()
    : InvalidOperationException("主机的远程游玩正在使用中。");
