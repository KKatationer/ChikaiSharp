using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChikaiSharp.Models;

internal sealed class ProfileData
{
    [JsonRequired]
    public Dictionary<string, JsonElement> Settings { get; init; } = [];

    public Dictionary<string, string>? RenderOptions { get; set; }

    public byte[] AutoConnectMac { get; set; } = [];

    public List<PairedHost> RegisteredHosts { get; init; } = [];

    public List<ManualHost> ManualHosts { get; init; } = [];

    // Retain the legacy field for strict profile deserialization and round trips only.
    public List<HiddenHost> HiddenHosts { get; init; } = [];

    internal void Validate()
    {
        if (AutoConnectMac.Length is not (0 or 6)
            || RegisteredHosts.Any(h => h == null || h.Mac.Length != 6 || h.RegKey.Length != 16 || h.Key.Length != 16)
            || HiddenHosts.Any(h => h == null || h.Mac.Length != 6)
            || ManualHosts.Any(h => h == null || h.Id <= 0 || h.Mac.Length is not (0 or 6))
            || ManualHosts.DistinctBy(h => h.Id).Count() != ManualHosts.Count
            || Settings.Values.Any(v => v.ValueKind is JsonValueKind.Array or JsonValueKind.Object or JsonValueKind.Null))
            throw new JsonException("配置中的设置或主机数据无效。");
    }
}
