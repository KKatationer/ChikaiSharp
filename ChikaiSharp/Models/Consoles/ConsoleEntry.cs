namespace ChikaiSharp.Models;

internal record ConsoleEntry(string Name, string Address, string Mac, string State, bool Ps5, bool Registered, int ManualIndex = 0, string Game = "")
{
    internal bool Discovered { get; init; }
    internal string TitleId { get; init; } = "";
    internal RemoteConsole? Remote { get; init; }
    public HostPower Power { get; init; }
    public bool StreamerMode { get; init; }
    public bool IsManual => ManualIndex > 0;
    internal bool CanOpenHostMenu => Remote == null;
    public bool CanWake => Registered && Address.Length > 0;
    public bool NeedsAssociation => IsManual && !Registered;
    public string? AddressHint => NeedsAssociation ? "关联已注册主机后可定向刷新状态。" : null;
    public string DisplayAddress => Address.Length == 0 ? "—" : StreamerMode ? "已隐藏" : Address;
    public string DisplayName => StreamerMode && Name == Address ? "手动主机" : Name;
    public string Model => Registered || Mac.Length > 0 ? (Ps5 ? "PS5" : "PS4") : "—";
    public string Pairing => Registered ? "已注册" : "未注册";
}