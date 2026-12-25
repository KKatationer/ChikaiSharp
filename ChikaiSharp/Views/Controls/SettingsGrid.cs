using System.Windows;
using System.Windows.Controls;

namespace ChikaiSharp.Views.Controls;

internal sealed class SettingsGrid : Grid
{
    private const double ColumnGap = 20;
    private const double MinimumColumnWidth = 300;

    public SettingsGrid()
    {
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ColumnGap) });
        ColumnDefinitions.Add(new ColumnDefinition());
    }

    protected override Size MeasureOverride(Size constraint)
    {
        int columns = constraint.Width >= 2 * MinimumColumnWidth + ColumnGap ? 2 : 1;
        int index = 0;

        foreach (UIElement field in InternalChildren)
        {
            if (field.Visibility == Visibility.Collapsed)
                continue;

            int row = index / columns;
            if (row == RowDefinitions.Count)
                RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            SetRow(field, row);
            SetColumn(field, index % columns == 0 ? 0 : 2);
            SetColumnSpan(field, columns == 1 ? 3 : 1);
            index++;
        }

        return base.MeasureOverride(constraint);
    }
}
