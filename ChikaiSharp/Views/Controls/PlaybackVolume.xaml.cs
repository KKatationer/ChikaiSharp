using System.Windows.Controls;

namespace ChikaiSharp.Views.Controls;

public partial class PlaybackVolume : UserControl
{
    public PlaybackVolume()
    {
        InitializeComponent();
        Level.ValueChanged += (_, _) => UpdatePercentage();
        UpdatePercentage();
    }

    internal int Value
    {
        get => (int)Level.Value;
        set => Level.Value = value;
    }

    private void UpdatePercentage() =>
        Percentage.Text =
            $"{Math.Round(100.0 * Value / Level.Maximum, MidpointRounding.AwayFromZero)}%";
}
