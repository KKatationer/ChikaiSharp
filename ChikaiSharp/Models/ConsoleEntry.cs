namespace ChikaiSharp.Models;

internal record ConsoleEntry(string Name, string Address, string Mac, string State, bool Ps5, bool Registered, int ManualIndex = 0, string Game = "")
{
    internal bool Discovered
    {
        get; init;
    }
    internal string TitleId { get; init; } = "";
    public string Details
    {
        get
        {
            string source = (Discovered, ManualIndex > 0) switch
            {
                (true, true) => "局域网发现及手动地址",
                (true, false) => "局域网发现",
                (false, true) => "手动地址",
                _ => Remote != null ? "PSN 远程" : "配对记录",
            };
            return TitleId.Length == 0 ? source : $"{source} · Title ID {TitleId}";
        }
    }
    public bool CanHide =>
        !Registered && ManualIndex == 0 && Mac.Length == 12 && Mac.All(char.IsAsciiHexDigit);
    internal RemoteConsole? Remote
    {
        get; init;
    }
    public HostPower Power
    {
        get; init;
    }
    public bool StreamerMode
    {
        get; init;
    }
    public string DisplayAddress => StreamerMode && Address.Length > 0 ? "已隐藏" : Address;
    public string DisplayName => StreamerMode && Name == Address ? "手动主机" : Name;
    public string Model => Registered || Mac.Length > 0 ? (Ps5 ? "PS5" : "PS4") : "—";
    public string Pairing => Registered ? "已注册" : "未注册";
}
