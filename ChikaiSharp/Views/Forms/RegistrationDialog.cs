using ChikaiSharp.Models;
using ChikaiSharp.Services;
using System.Windows;
using System.Windows.Controls;

namespace ChikaiSharp.Views;

internal static class RegistrationDialog
{
    internal sealed record Input(string Address, int Target, byte[] Account, string? OnlineId, uint Code, string LoginPin);

    private static readonly (string Label, int Target)[] models =
    [
        ("PS5", 1000100),
        ("PS4 · 8.0 及以上", 1000),
        ("PS4 · 7.x", 900),
        ("PS4 · 7.0 以下", 800),
    ];

    internal static Input? Show(Window owner, ConsoleEntry? host, string accountId, Func<Window, Task<string?>> signIn)
    {
        var form = new Form(owner, "注册主机", "配对");
        var address = form.Text("主机地址", host?.Address ?? "");
        var labels = models.Select(m => m.Label).ToArray();
        var model = form.Choice("主机系统", labels, host?.Ps5 == false ? labels[1] : labels[0]);
        var id = form.Text("PSN Account ID（Base64）／旧版 PS4 的 Online ID", accountId);
        var login = new Button { Content = "登录 PSN 并填入 Account ID", HorizontalAlignment = HorizontalAlignment.Left };
        form.Add(login);
        login.Click += async (_, _) =>
        {
            if (await signIn(form) is { } value)
                id.Text = value;
        };
        var lookup = new Button { Content = "按 PSN 在线 ID 公开查询", HorizontalAlignment = HorizontalAlignment.Left };
        form.Add(lookup);
        lookup.Click += async (_, _) =>
        {
            var query = new Form(form, "公开查询 Account ID", "查询");
            var onlineId = query.Text("PSN 在线 ID（查询服务为 psn.flipscreen.games）");
            if (!query.Accept(() => string.IsNullOrWhiteSpace(onlineId.Text) ? "请输入在线 ID。" : null))
                return;
            lookup.IsEnabled = false;
            try
            {
                id.Text = await PsnLogin.PublicAccount(onlineId.Text.Trim());
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException
                or System.Text.Json.JsonException or System.IO.IOException or InvalidOperationException)
            {
                if (form.IsVisible)
                    Prompt.Show(form, ex.Message, "查询失败");
                else
                    System.Diagnostics.Trace.WriteLine(ex.Message);
            }
            finally
            {
                lookup.IsEnabled = true;
            }
        };
        var pin = form.Text("主机显示的 8 位配对码");
        var loginPin = form.Text("主机登录 PIN（选填，4 位）");
        Input? input = null;
        return form.Accept(() => Validate(address.Text, models[model.SelectedIndex].Target, id.Text,
            pin.Text, loginPin.Text, out input)) ? input : null;
    }

    internal static string? Validate(string address, int target, string id, string pin, string loginPin, out Input? input)
    {
        input = null;
        if (!Form.ValidAddress(address))
            return "请输入有效的主机地址。";
        if (pin.Length != 8 || !pin.All(char.IsAsciiDigit))
            return "配对码须为 8 位数字。";
        if (loginPin.Length != 0 && (loginPin.Length != 4 || !loginPin.All(char.IsAsciiDigit)))
            return "登录 PIN 须为 4 位数字。";
        var account = new byte[8];
        string? online = target == 800 ? id.Trim() : null;
        if (online != null)
        {
            if (online.Length == 0)
                return "请输入 Online ID。";
        }
        else if (!Convert.TryFromBase64String(id.Trim(), account, out int n) || n != account.Length)
            return "Account ID 解码后须为 8 字节。";
        input = new Input(address.Trim(), target, account, online, uint.Parse(pin), loginPin);
        return null;
    }
}