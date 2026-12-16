namespace ChikaiSharp.Models;

internal enum HostPower
{
    Unknown,
    Ready,
    Standby,
}

internal record FoundHost(
    string Address,
    string Name,
    string Mac,
    bool Ps5,
    HostPower Power,
    string Game
)
{
    internal string TitleId { get; init; } = "";
}
