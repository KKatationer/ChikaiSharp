using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using ChikaiSharp.Models;
using ChikaiSharp.ViewModels;
using ChikaiSharp.Views.Dialogs;

namespace ChikaiSharp.Views.Settings;

internal static class DisplayOptions
{
    internal static void Edit(Window owner, Profile profile)
    {
        var options = new DisplayOptionsViewModel(profile);
        var form = new Form(owner, "串流窗口与统计", "保存", tiled: true);

        void Bind(Control control, DependencyProperty property, string name)
        {
            control.SetBinding(property, new Binding(name) { Source = options, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged, });
        }

        void Toggle(string label, string name)
        {
            var box = new CheckBox { Content = label, Margin = new Thickness(0, 8, 0, 0) };
            Bind(box, CheckBox.IsCheckedProperty, name);
            form.Add(box);
        }

        form.Section("窗口与指针");
        var mode = form.Choice("启动窗口模式", options.Modes, options.Modes[options.Mode], fullWidth: true);
        Bind(mode, ComboBox.SelectedIndexProperty, nameof(options.Mode));
        Toggle("双击画面切换全屏", nameof(options.FullscreenDoubleClick));
        Toggle("在串流画面隐藏鼠标指针", nameof(options.HideCursor));

        form.Section("画面呈现");
        Toggle("按显示器合成节奏呈现（垂直同步）", nameof(options.Vsync));

        form.Section("统计与提醒");
        Toggle("显示详细串流统计", nameof(options.ShowStats));
        var loss = form.Text("弱网络提醒的丢包率（%，0 表示关闭）");
        Bind(loss, TextBox.TextProperty, nameof(options.LossThreshold));
        if (form.Accept(options.Validate))
            options.Save(profile);
    }
}
